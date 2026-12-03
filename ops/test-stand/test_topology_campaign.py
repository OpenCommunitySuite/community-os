"""Fail closed before scenario SQL and clean up only proven campaign resources."""

from contextlib import nullcontext, redirect_stdout
from copy import deepcopy
from io import StringIO
import json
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

    def test_late_create_survives_absence_until_confirmed_recovery(self):
        directory = subject.run_directory(self.path, self.campaign.run_id)
        directory.mkdir()
        campaign = subject.Campaign(self.docker, directory, self.campaign.run_id)
        campaign.baseline = self.campaign.baseline
        campaign.phase = "campaign"
        path = campaign.inspect_path("postgres")
        postgres = self.inspect[path]
        self.inspect.clear()

        def reply(method, target, *args, **kwargs):
            if method == "POST":
                raise TimeoutError("lost create response")
            if method == "GET":
                return {"/containers/json?all=true": [], "/volumes": {}, "/networks": []}.get(
                    target, self.inspect.get(target))
            return self.call(method, target, *args, **kwargs)

        self.docker.call.side_effect = reply
        with self.assertRaises(TimeoutError):
            campaign.create("postgres", self.pg_image, volume="postgres-data", target="/var/lib/postgresql")
        journal = directory / "campaign.json"
        before = journal.read_bytes()
        record = json.loads(before)
        self.assertEqual(record["phase"], "create:postgres")
        self.assertIsNone(record["records"]["postgres"])
        self.assertIsNone(self.docker.call("GET", path, missing=True))
        with self.assertRaisesRegex(RuntimeError, "BLOCKED"):
            campaign.cleanup()
        self.assertEqual(journal.read_bytes(), before)

        self.inspect[path] = postgres
        args = SimpleNamespace(recover=campaign.run_id, confirm_stopped=None)
        output = StringIO()
        with patch.object(subject.stand, "ROOT", self.path), patch.object(subject.stand, "Docker", return_value=self.docker),                 patch.object(subject, "dispatcher_lease", return_value=nullcontext()),                 patch.object(subject, "require_owner_exited") as owner_exited, redirect_stdout(output):
            with self.assertRaisesRegex(RuntimeError, "BLOCKED"):
                subject.operate(args)
            self.assertFalse(any(call.args[0] == "DELETE" for call in self.docker.call.call_args_list))
            self.assertNotIn("PASS", output.getvalue())
            self.assertEqual(journal.read_bytes(), before)
            args.confirm_stopped = campaign.run_id
            owner_exited.side_effect = RuntimeError("BLOCKED: original owner still alive")
            with self.assertRaisesRegex(RuntimeError, "owner still alive"):
                subject.operate(args)
            self.assertEqual(journal.read_bytes(), before)
            owner_exited.side_effect = None
            subject.operate(args)
        owner_exited.assert_called_with(record["owner_pid"])
        self.docker.call.assert_any_call("DELETE", f"/containers/{self.pg_id}?force=true&v=false", missing=True)
        self.assertFalse(directory.exists())
        self.assertIn("PASS: reconciled campaign", output.getvalue())

    def test_lost_build_and_start_receipts_and_interrupted_browser_block_cleanup(self):
        for operation, failure in (("build:image", OSError), ("start:postgres", TimeoutError),
                                   ("scenario:forest-replacement", KeyboardInterrupt)):
            with self.subTest(operation=operation):
                self.campaign.phase = "campaign"
                self.docker.reset_mock()
                with self.assertRaises(failure), self.campaign.operation(operation):
                    raise failure()
                self.assertEqual(self.campaign.phase, operation)
                with self.assertRaisesRegex(RuntimeError, "BLOCKED"):
                    self.campaign.cleanup()
                self.docker.call.assert_not_called()

    def test_complete_docker_rejection_and_success_resolve_the_operation(self):
        self.campaign.phase = "campaign"
        with self.assertRaises(subject.stand.DockerRejected):
            with self.campaign.operation("create:network", terminal_rejection=True):
                raise subject.stand.DockerRejected("complete HTTP 409")
        self.assertEqual(self.campaign.phase, "campaign")
        with self.campaign.operation("start:postgres", terminal_rejection=True):
            self.assertEqual(self.campaign.phase, "start:postgres")
        self.assertEqual(self.campaign.phase, "campaign")

    def test_nested_unknown_start_is_not_masked_by_a_later_browser_error(self):
        self.campaign.phase = "campaign"
        with self.assertRaises(subject.stand.DockerRejected):
            with self.campaign.operation("scenario:forest-replacement"):
                try:
                    with self.campaign.operation("start:forest-replacement", terminal_rejection=True):
                        raise TimeoutError()
                finally:
                    raise subject.stand.DockerRejected("error while unwinding")
        self.assertEqual(self.campaign.phase, "start:forest-replacement")

    def test_build_requires_receipt_and_complete_stream(self):
        docker = subject.stand.Docker(23750)
        tag, campaign_id = self.campaign.tag, self.campaign.run_id

        def lines(events, *, disconnect=False):
            for event in events:
                yield json.dumps(event).encode() + b"\n"
            if disconnect:
                raise TimeoutError("build stream interrupted")

        receipt = {"stream": f"Successfully tagged {tag}\n"}
        manifest = {"base_head": "base", "context_sha256": "digest"}
        with patch.object(subject.stand, "ROOT", self.path),                 patch.object(subject.stand, "snapshot", return_value=manifest),                 patch.object(subject.stand.http.client, "HTTPConnection") as connect, redirect_stdout(StringIO()):
            response = connect.return_value.getresponse.return_value
            response.status = 200
            response.__iter__.side_effect = lambda: lines([receipt])
            docker.build(tag, isolated=True, campaign_id=campaign_id)
            response.__iter__.side_effect = lambda: lines([])
            with self.assertRaisesRegex(RuntimeError, "without its campaign tag"):
                docker.build(tag, isolated=True, campaign_id=campaign_id)
            response.__iter__.side_effect = lambda: lines([receipt], disconnect=True)
            with self.assertRaises(TimeoutError):
                docker.build(tag, isolated=True, campaign_id=campaign_id)
            response.__iter__.side_effect = lambda: lines([{"error": "rejected"}])
            with self.assertRaises(subject.stand.DockerRejected):
                docker.build(tag, isolated=True, campaign_id=campaign_id)
            response.__iter__.side_effect = lambda: lines([{"error": "rejected"}], disconnect=True)
            with self.assertRaises(TimeoutError):
                docker.build(tag, isolated=True, campaign_id=campaign_id)

    def test_barrier_requires_existing_paused_mode(self):
        mode = self.path / "mode.txt"
        mode.write_text("active", encoding="utf-8")
        with self.assertRaisesRegex(RuntimeError, "BLOCKED"):
            subject.require_paused(self.path)
        self.assertEqual(mode.read_text(), "active")
        mode.write_text("paused", encoding="utf-8")
        subject.require_paused(self.path)
        self.assertEqual(mode.read_text(), "paused")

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
