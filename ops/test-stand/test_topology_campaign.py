"""Fail closed before scenario SQL and clean up only proven campaign resources."""

from copy import deepcopy
from pathlib import Path
import stat
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import check_topology_campaign as subject
from check_electricity_topology_publication import run_scenario


class CampaignTests(unittest.TestCase):
    def setUp(self):
        tmp = self.enterContext(tempfile.TemporaryDirectory())
        self.path = Path(tmp).resolve()
        self.docker = Mock()
        self.campaign = subject.Campaign(self.docker, self.path, "1" * 32)
        self.campaign.write_record = Mock()
        self.campaign.baseline = {"containers": [], "volumes": [], "networks": []}
        self.pg_id, self.web_id, self.net_id = "a" * 64, "b" * 64, "c" * 64
        self.pg_image, self.web_image = "sha256:" + "d" * 64, "sha256:" + "e" * 64
        self.campaign.records = {"postgres": self.pg_id, "template": self.web_id, "network": self.net_id,
                                 **{part: self.campaign.name(part) for part in subject.VOLUMES}}
        specs = {("postgres", self.pg_id, self.pg_image, "postgres-data", "/var/lib/postgresql"),
                 ("template", self.web_id, self.web_image, "web-state", "/state")}
        self.config = dict(postgres_password="a" * 64, web_password="b" * 64, pfx_password="c" * 64)
        self.campaign.image = lambda part: {"Id": self.pg_image if part == "postgres" else self.web_image,
                                            "Config": {"Env": []}}
        self.campaign.initialize(self.config, b"", "")
        self.inspect = {}
        self.docker.call.side_effect = self.call
        self.network = self.campaign.name("network")
        self.inspect[self.campaign.inspect_path("network")] = {
            "Name": self.network, "Id": self.net_id, "Labels": self.campaign.labels("network"),
            "Internal": True, "Driver": "bridge", "Containers": {self.pg_id: {}, self.web_id: {}}}
        for part in subject.VOLUMES:
            self.inspect[self.campaign.inspect_path(part)] = {
                "Name": self.campaign.name(part), "Labels": self.campaign.labels(part)}
        for part, ident, image, volume, target in specs:
            self.inspect[self.campaign.inspect_path(part)] = {
                "Id": ident, "Name": "/" + self.campaign.name(part), "Image": image,
                "Config": {"Image": image, "Labels": self.campaign.labels(part),
                           "Env": self.campaign.pg_env if part == "postgres" else self.campaign.web_env},
                "HostConfig": {"NetworkMode": self.network},
                "NetworkSettings": {"Networks": {self.network: {"NetworkID": self.net_id}}},
                "State": {"Running": True},
                "Mounts": [{"Type": "volume", "Name": self.campaign.name(volume), "Destination": target, "RW": True}],
            }

    def call(self, method, path, *args, **kwargs):
        if method == "GET":
            return self.inspect.get(path)
        if method == "DELETE":
            for key, data in list(self.inspect.items()):
                lookup = "/" + (data.get("Id") or data["Name"])
                if lookup in path or path == key:
                    del self.inspect[key]
                    return None
        raise AssertionError((method, path))

    def test_only_exact_databases_use_verified_postgres_id(self):
        self.assertLessEqual(len(self.campaign.name("postgres")), 63)
        self.inspect[self.campaign.inspect_path("postgres")]["Config"]["User"] = ""
        with patch.object(subject.stand, "psql") as sql:
            for db in (subject.stand.PLATFORM, subject.stand.REGISTER):
                self.campaign.sql(db, "SELECT 1")
                sql.assert_called_with(self.docker, self.pg_id, db, "SELECT 1", private=True)
            with self.assertRaises(RuntimeError):
                self.campaign.sql("postgres", "SELECT 1")
            self.assertEqual(sql.call_count, 2)

    def test_wrong_resources_stop_before_first_scenario_sql(self):
        pg = self.campaign.inspect_path("postgres")
        template = self.campaign.inspect_path("template")
        net = self.campaign.inspect_path("network")
        healthy = deepcopy(self.inspect)
        changes = (
            ("common PostgreSQL", pg, ("Name",), "/communityos-test-stand-postgres"),
            ("replaced ID", pg, ("Id",), "f" * 64),
            ("wrong label", pg, ("Config", "Labels", subject.LABEL), "other"),
            ("image", template, ("Image",), self.pg_image),
            ("public network", net, ("Internal",), False),
            ("different network", template, ("HostConfig", "NetworkMode"), "bridge"),
            ("foreign attached container", net, ("Containers",), {"f" * 64: {}}),
            ("published port", template, ("HostConfig", "PortBindings"), {"8443/tcp": [{}]}),
            ("foreign volume", pg, ("Mounts", 0, "Name"), "foreign"),
            ("foreign volume label", self.campaign.inspect_path("web-state"), ("Labels", subject.LABEL), "other"),
            ("wrong host", template, ("Config", "Env", 4), self.campaign.web_env[4].replace("Host=", "Host=foreign-")),
            ("wrong DB", template, ("Config", "Env", 5), self.campaign.web_env[5].replace("communityos_register", "other")),
            ("wrong role", template, ("Config", "Env", 4), self.campaign.web_env[4].replace("stand_web", "other")),
            ("not synthetic", template, ("Config", "Env", 6), "CommunityRegister__SyntheticStandEnabled=false"),
            ("command override", template, ("Config", "Cmd"), ["other"]),
        )
        args = SimpleNamespace(scenario=subject.SCENARIOS[0], login=subject.LOGIN)
        for description, path, fields, value in changes:
            with self.subTest(description=description):
                self.inspect = deepcopy(healthy)
                current = self.inspect[path]
                for field in fields[:-1]:
                    current = current[field]
                current[fields[-1]] = value
                self.docker.reset_mock()
                with patch.object(subject.stand, "psql") as sql, self.assertRaises(RuntimeError):
                    run_scenario(args, campaign=self.campaign)
                sql.assert_not_called()
                self.assertTrue(all(call.args[0] == "GET" for call in self.docker.call.call_args_list))

    def test_create_collision_is_not_adopted(self):
        foreign = self.inspect[self.campaign.inspect_path("network")]
        self.campaign.records.clear()
        with self.assertRaises(RuntimeError):
            self.campaign.create("network")
        self.assertFalse(self.campaign.records)
        self.assertIs(self.inspect[self.campaign.inspect_path("network")], foreign)

    def test_reconciles_partial_create_before_first_web(self):
        postgres = self.inspect[self.campaign.inspect_path("postgres")]
        self.inspect = {self.campaign.inspect_path("postgres"): postgres}
        def reply(method, path, *args, **kwargs):
            if method == "GET":
                return {"/containers/json?all=true": [], "/volumes": {}, "/networks": []}.get(
                    path, self.inspect.get(path))
            return self.call(method, path, *args, **kwargs)
        self.docker.call.side_effect = reply
        self.campaign.records = {"postgres": None, "postgres-data": None}
        self.campaign.cleanup()
        self.assertFalse(self.inspect)
        self.docker.call.assert_any_call("DELETE", f"/containers/{self.pg_id}?force=true&v=false", missing=True)

    def test_cleanup_leaves_replaced_or_unregistered_resources_alone(self):
        self.campaign.records = {"postgres": self.pg_id}
        self.inspect[self.campaign.inspect_path("postgres")]["Id"] = "f" * 64
        with self.assertRaisesRegex(RuntimeError, "BLOCKED"):
            self.campaign.cleanup()
        self.assertFalse(any(call.args[0] == "DELETE" for call in self.docker.call.call_args_list))

    def test_artifact_paths_are_new_and_local(self):
        with self.assertRaises(RuntimeError):
            subject.run_directory(self.path, "../outside")
        for path in ("..", "../outside.png", ".git", str(self.path / "forest-replacement.png")):
            with self.subTest(path=path), self.assertRaises(RuntimeError):
                subject.artifact(self.path, path)
        target = subject.artifact(self.path, "forest-replacement.png")
        target.touch()
        with self.assertRaises(RuntimeError):
            subject.artifact(self.path, target.name)

    def test_links_and_reparse_points_are_refused(self):
        target = self.path / "campaign.json"
        target.touch()
        lstat = Path.lstat
        for mode, attrs in ((stat.S_IFLNK, 0), (stat.S_IFDIR, 0x400)):
            with self.subTest(mode=mode, attrs=attrs):
                def fake(path):
                    return SimpleNamespace(st_mode=mode, st_file_attributes=attrs) if path == target else lstat(path)
                with patch.object(Path, "lstat", fake), self.assertRaises(RuntimeError):
                    subject.artifact(self.path, target.name)


if __name__ == "__main__":
    unittest.main()
