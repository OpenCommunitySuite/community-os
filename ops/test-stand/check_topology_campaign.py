"""Run the three topology scenarios against one disposable PostgreSQL 18.6."""

import argparse
from base64 import b64decode
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import hashlib
from http.client import HTTPSConnection
import json
import os
from pathlib import Path
import re
import shutil
import ssl
import stat
import subprocess
import sys
import threading
import time
from urllib.parse import quote, urlencode
import uuid

sys.dont_write_bytecode = True
import stand

SCENARIOS = ("forest-replacement", "installation-history", "water-street-balance")
LABEL = "org.communityos.stand.campaign"
PARTS = ("image", "network", "postgres-data", "web-state", "postgres", "template", *SCENARIOS)
VOLUMES = {"postgres-data", "web-state"}
LOGIN = "stand-administrator"
HEX_ID = re.compile(r"[0-9a-f]{64}")
RUN_ID = re.compile(r"[0-9a-f]{32}")


def plain_path(path):
    for part in (*reversed(path.parents), path):
        try:
            info = part.lstat()
        except FileNotFoundError:
            break
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise RuntimeError("Campaign paths cannot traverse links or reparse points")
    return path


def run_directory(root, run_id):
    if not RUN_ID.fullmatch(run_id):
        raise RuntimeError("Expected a complete campaign ID")
    if not root.is_absolute() or plain_path(root).resolve(strict=True) != root:
        raise RuntimeError("Expected the canonical stand worktree")
    return plain_path(root / f".stand-topology-{run_id}")


def artifact(directory, name):
    if not re.fullmatch(r"(?:campaign\.json(?:\.tmp)?|(?:forest-replacement|installation-history|water-street-balance)\.png)", name):
        raise RuntimeError("Unexpected campaign artifact")
    target = plain_path(directory / name)
    if target.exists():
        raise RuntimeError("Campaign artifact already exists")
    return target


def require_paused(dispatcher):
    mode = plain_path(dispatcher / "mode.txt").read_text(encoding="utf-8-sig").strip()
    if mode != "paused":
        raise RuntimeError("BLOCKED: the dispatcher must already be in its paused mode")


def require_owner_exited(pid):
    if type(pid) is not int or not 0 < pid <= 0xFFFFFFFF:
        raise RuntimeError("Invalid recorded campaign owner PID")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    kernel.WaitForSingleObject.restype = wintypes.DWORD
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = kernel.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if not handle:
        if ctypes.get_last_error() == 87:  # No process with this PID.
            return
        raise RuntimeError("BLOCKED: could not check the original campaign process")
    try:
        if kernel.WaitForSingleObject(handle, 0) != 0:
            raise RuntimeError("BLOCKED: the original campaign PID is still in use")
    finally:
        kernel.CloseHandle(handle)


@contextmanager
def dispatcher_lease():
    if sys.platform != "win32":
        raise RuntimeError("Run under the Windows dispatcher account")
    path = plain_path(Path.home() / ".codex/community-os-dispatch/dispatch.lock")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    open_file = kernel.CreateFileW
    open_file.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                          wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
    open_file.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = open_file(str(path), 0x40000000, 0, None, 3, 0x80, None)
    if handle == wintypes.HANDLE(-1).value:
        raise RuntimeError(f"Cannot acquire the existing dispatch.lock (Win32 {ctypes.get_last_error()})")
    try:
        require_paused(path.parent)
        dispatcher_id = hashlib.sha256(str(path.parent.resolve()).casefold().encode()).hexdigest()[:16]
        b2 = Path.home() / "community-os-linux-test-state" / dispatcher_id
        if any((b2 / name).exists() for name in ("request.json", "pending.json")):
            raise RuntimeError("A trusted B2 request or recovery is pending")
        yield
    finally:
        kernel.CloseHandle(handle)


def image_ref(value):
    return "/images/" + quote(value, safe="") + "/json"


def inventory(docker):
    return {
        "containers": sorted((row["Id"], row["State"]) for row in docker.call("GET", "/containers/json?all=true")),
        "networks": sorted(row["Id"] for row in docker.call("GET", "/networks")),
        "volumes": sorted(row["Name"] for row in (docker.call("GET", "/volumes").get("Volumes") or [])),
    }


def fresh_config(powershell, tag):
    result = subprocess.run([powershell, "-NoLogo", "-NoProfile", "-NonInteractive",
                             "-File", str(Path(__file__).with_name("init.ps1")), "-InMemory", "-Image", tag],
                            capture_output=True, check=True, timeout=30)
    result = json.loads(result.stdout)
    return result["config"], b64decode(result["pfx"], validate=True), result["pem"]


class Campaign:
    def __init__(self, docker, directory, run_id):
        self.docker = docker
        self.directory = directory
        self.run_id = run_id
        self.prefix = f"{stand.PREFIX}-278-{run_id}"
        self.tag = f"{stand.PREFIX}:probe-278-{run_id}"
        self.records = {}
        self.baseline = None
        self.phase = None
        self.owner_pid = os.getpid()

    def name(self, part):
        if part == "network":
            return self.prefix
        # The full run ID must fit into a single DNS label for the database host.
        return f"{self.prefix}-{'pg' if part == 'postgres' else part}"

    def labels(self, part):
        return {stand.LABEL: self.prefix, LABEL: f"{self.run_id}:{part}"}

    def write_record(self):
        temp = artifact(self.directory, "campaign.json.tmp")
        with temp.open("x", encoding="utf-8") as handle:
            json.dump(dict(run_id=self.run_id, baseline=self.baseline, records=self.records,
                           phase=self.phase, owner_pid=self.owner_pid), handle)
            handle.flush()
            os.fsync(handle.fileno())
        temp.replace(plain_path(self.directory / "campaign.json"))

    @contextmanager
    def operation(self, phase, *, terminal_rejection=False):
        previous = self.phase
        self.phase = phase
        self.write_record()
        try:
            yield
        except stand.DockerRejected:
            if terminal_rejection and self.phase == phase:
                self.phase = previous
                self.write_record()
            raise
        else:
            self.phase = previous
            self.write_record()

    def inspect_path(self, part, identity=None):
        name = identity or self.name(part)
        if part == "image":
            return image_ref(self.tag)
        if part == "network":
            return f"/networks/{name}"
        if part in VOLUMES:
            return f"/volumes/{name}"
        return f"/containers/{name}/json"

    def identify(self, part, data):
        if part == "image":
            ident = data["Id"]
            owned = (data["Config"].get("Labels") or {}).get(LABEL) == self.run_id
            valid = ident.startswith("sha256:") and HEX_ID.fullmatch(ident[7:])
        else:
            labels = (data.get("Config") or data).get("Labels") or {}
            owned = all(labels.get(key) == value for key, value in self.labels(part).items()) and data.get("Name", "").lstrip("/") == self.name(part)
            ident = data["Name"] if part in VOLUMES else data["Id"]
            valid = ident == self.name(part) if part in VOLUMES else HEX_ID.fullmatch(ident)
        recorded = self.records[part]
        if not owned or not valid or (recorded is not None and ident != recorded):
            raise RuntimeError(f"Campaign ownership could not be confirmed: {part}")
        return ident

    def owned(self, part):
        if part not in self.records:
            raise RuntimeError(f"Unregistered campaign resource: {part}")
        info = self.docker.call("GET", self.inspect_path(part), missing=True)
        if info is None:
            raise RuntimeError(f"Missing campaign resource: {part}")
        return self.identify(part, info), info

    def reserve(self, part):
        if part in self.records or self.docker.call("GET", self.inspect_path(part), missing=True) is not None:
            raise RuntimeError(f"Campaign name is already in use: {part}")
        self.records[part] = None
        self.write_record()

    def pin(self, part, expected=None):
        ident, info = self.owned(part)
        if expected is not None and expected != ident:
            raise RuntimeError(f"Docker creation and inspection disagree: {part}")
        self.records[part] = ident
        self.write_record()
        return ident, info

    def create(self, part, image=None, environment=(), volume=None, target=None):
        self.reserve(part)
        with self.operation(f"create:{part}", terminal_rejection=True):
            labels = self.labels(part)
            if part == "network":
                response = self.docker.call("POST", "/networks/create", {
                    "Name": self.name(part), "Driver": "bridge", "Internal": True, "Labels": labels})
            elif part in VOLUMES:
                response = self.docker.call("POST", "/volumes/create", {
                    "Name": self.name(part), "Driver": "local", "Labels": labels})
            else:
                response = self.docker.call("POST", "/containers/create?" + urlencode({"name": self.name(part)}), {
                    "Image": image, "Env": list(environment), "Labels": labels,
                    "HostConfig": {"NetworkMode": self.name("network"), "Mounts": [
                        {"Type": "volume", "Source": self.name(volume), "Target": target}],
                    },
                })
            return self.pin(part, response["Name" if part in VOLUMES else "Id"])[0]

    def remove_image(self):
        query = urlencode({"all": "true", "filters": json.dumps({"label": [f"{LABEL}={self.run_id}"]})})
        images = self.docker.call("GET", "/images/json?" + query)
        tagged = self.docker.call("GET", image_ref(self.tag), missing=True)
        if len(images) > 1 or (tagged is not None and (not images or tagged["Id"] != images[0]["Id"])):
            raise RuntimeError("Campaign image identity is ambiguous")
        if images:
            info = self.docker.call("GET", image_ref(images[0]["Id"]))
            ident = self.identify("image", info)
            refs = set(info.get("RepoTags") or [])
            digests = set(info.get("RepoDigests") or [])
            if refs - {self.tag} or digests - {f"{stand.PREFIX}@{ident}"}:
                raise RuntimeError("Campaign image has unexpected references")
            self.docker.call("DELETE", "/images/" + quote(ident, safe="") + "?noprune=true")
            if self.docker.call("GET", image_ref(ident), missing=True) is not None:
                raise RuntimeError("Campaign image ID still exists")
        elif self.records["image"] and self.docker.call("GET", image_ref(self.records["image"]), missing=True):
            raise RuntimeError("Recorded image still exists without its campaign label")

    def cleanup(self, *, confirmed_stopped=None):
        if self.phase is not None and confirmed_stopped != self.run_id:
            raise RuntimeError(f"BLOCKED: campaign {self.run_id} has unresolved work ({self.phase}); journal retained")
        issues = []
        for part in reversed(PARTS):
            if part not in self.records:
                continue
            try:
                if part == "image":
                    self.remove_image()
                    continue
                path = self.inspect_path(part)
                info = self.docker.call("GET", path, missing=True)
                if info is None:
                    recorded = self.records[part]
                    if recorded and part not in VOLUMES:
                        if self.docker.call("GET", self.inspect_path(part, recorded), missing=True) is not None:
                            raise RuntimeError("Recorded ID still exists under another name")
                    continue
                ident = self.identify(part, info)
                if part in VOLUMES or part == "network":
                    delete = self.inspect_path(part, ident)
                else:
                    delete = f"/containers/{ident}?force=true&v=false"
                self.docker.call("DELETE", delete, missing=True)
                if self.docker.call("GET", path, missing=True) is not None:
                    raise RuntimeError("Resource still exists")
            except (RuntimeError, OSError, KeyError, ValueError) as error:
                print(f"Cleanup check failed for {part}: {error}", file=sys.stderr)
                issues.append(part)
        if issues:
            raise RuntimeError(f"BLOCKED: cleanup unconfirmed for {', '.join(issues)}")
        if json.dumps(inventory(self.docker), sort_keys=True) != json.dumps(self.baseline, sort_keys=True):
            raise RuntimeError("BLOCKED: foreign container, volume or network inventory changed")

    def network(self):
        ident, info = self.owned("network")
        if not info["Internal"] or info["Driver"] != "bridge":
            raise RuntimeError("Expected the private campaign network")
        approved = {self.records.get(part) for part in ("postgres", "template", *SCENARIOS)}
        if set(info.get("Containers") or {}) - approved:
            raise RuntimeError("Unexpected container on the campaign network")
        return ident

    def container(self, part, image, volume, target, expected_env):
        ident, info = self.owned(part)
        self.owned(volume)
        network_id = self.network()
        host = info["HostConfig"]
        net = info["NetworkSettings"]
        name = self.name("network")
        env = info["Config"].get("Env") or []
        joins = net.get("Networks") or {}
        running = info["State"]["Running"]
        checks = {
            "image": info["Image"] == image and info["Config"].get("Image") == image,
            "network": host["NetworkMode"] == name and not set(joins) - {name}
                and all(item.get("NetworkID") in (None, "", network_id) for item in joins.values())
                and (not running or (name in joins and joins[name].get("NetworkID") == network_id)),
            "ports": not (host.get("PortBindings") or host.get("PublishAllPorts")
                          or any((net.get("Ports") or {}).values())),
            "isolation": not (host.get("Binds") or host.get("VolumesFrom") or host.get("Privileged") or host.get("Devices")),
            "environment": sorted(env) == sorted(expected_env),
        }
        invalid = [key for key, valid in checks.items() if not valid]
        if invalid:
            raise RuntimeError(f"Campaign container configuration changed: {part} ({', '.join(invalid)})")
        mounts = [(m["Type"], m.get("Name"), m["Destination"], m["RW"]) for m in info["Mounts"]]
        if mounts != [("volume", self.name(volume), target, True)]:
            raise RuntimeError(f"Unexpected campaign volume attachment: {part}")
        return ident

    def image(self, part):
        if part == "postgres":
            image = self.docker.call("GET", image_ref(stand.POSTGRES))
            if stand.POSTGRES.split("@")[1] not in {value.split("@")[-1] for value in image["RepoDigests"]}:
                raise RuntimeError("Expected the pinned PostgreSQL digest")
            return image
        return self.owned("image")[1]

    def initialize(self, config, pfx, pem):
        self.config, self.pfx, self.pem = config, pfx, pem
        self.pg_image = self.image("postgres")
        self.web_image = self.image("image")
        self.pg_env = [f"POSTGRES_USER={stand.MIGRATOR}", f"POSTGRES_DB={stand.PLATFORM}",
                       f"POSTGRES_PASSWORD={config['postgres_password']}"]
        self.web_env = [
            "ASPNETCORE_ENVIRONMENT=Production", "ASPNETCORE_URLS=https://127.0.0.1:8443",
            "ASPNETCORE_Kestrel__Certificates__Default__Path=/run/stand/https.pfx",
            f"ASPNETCORE_Kestrel__Certificates__Default__Password={config['pfx_password']}",
            f"Platform__Database={self.connection(stand.PLATFORM)}",
            f"CommunityRegister__Database={self.connection(stand.REGISTER)}",
            "CommunityRegister__SyntheticStandEnabled=true",
        ]

    def connection(self, database, migrator=False):
        return stand.web_connection(self.config, host=self.name("postgres"), database=database, migrator=migrator)

    def verify_container(self, part):
        if part == "postgres":
            image, items, volume, target = self.pg_image, self.pg_env, "postgres-data", "/var/lib/postgresql"
        else:
            image, items, volume, target = self.web_image, self.web_env, "web-state", "/state"
        values = {s.split("=", 1)[0]: s for s in (image["Config"].get("Env") or []) + items}
        ident = self.container(part, image["Id"], volume, target, values.values())
        actual = self.owned(part)[1]["Config"]
        expected = image["Config"]
        if ((actual.get("User") or "") != (expected.get("User") or "")
                or any(actual.get(key) != expected.get(key) for key in ("Entrypoint", "Cmd"))):
            raise RuntimeError(f"Unexpected campaign entry point or user: {part}")
        return ident

    def sql(self, database, command):
        if database not in (stand.PLATFORM, stand.REGISTER):
            raise RuntimeError("SQL database is outside the campaign")
        self.verify_container("template")
        return stand.psql(self.docker, self.verify_container("postgres"), database, command, private=True)

    def prepare_web(self, part):
        self.create(part, self.web_image["Id"], self.web_env, "web-state", "/state")
        ident = self.verify_container(part)
        self.docker.put_cert(ident, self.pfx)

    def web(self, part):
        if part != "template":
            self.prepare_web(part)
        ident = self.verify_container(part)
        self.start(part, ident)
        return self.verify_container(part)

    def start(self, part, ident):
        with self.operation(f"start:{part}", terminal_rejection=True):
            self.docker.call("POST", f"/containers/{ident}/start")

    @contextmanager
    def relay(self, part):
        campaign = self

        class Endpoint:
            def container(self, name):
                ident = campaign.verify_container(part)
                return ident, campaign.owned(part)[1]

            def exec_id(self, *args, **kwargs):
                return campaign.docker.exec_id(*args, **kwargs)

            def hijack(self, exec_id):
                return campaign.docker.hijack(exec_id)

        with stand.PrivateRelay(0, Endpoint()) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            origin = f"https://127.0.0.1:{server.server_address[1]}"
            try:
                tls = ssl.create_default_context(cadata=self.pem)
                for _ in range(30):
                    try:
                        connection = HTTPSConnection("127.0.0.1", server.server_address[1], context=tls, timeout=3)
                        try:
                            connection.request("GET", "/health/ready")
                            if connection.getresponse().status == 200:
                                break
                        finally:
                            connection.close()
                    except OSError:
                        pass
                    time.sleep(0.5)
                else:
                    raise RuntimeError("Campaign Web did not become ready over verified HTTPS")
                yield origin
            finally:
                server.shutdown()
                thread.join()

    def scenario(self, name):
        if name not in SCENARIOS:
            raise RuntimeError("Unsupported campaign scenario")
        screenshot = artifact(self.directory, name + ".png")
        self.verify_container("template")
        return screenshot, self.verify_container("postgres")

    def space(self):
        # Both mount and root must have space. Sample the campaign's own PostgreSQL.
        raw = self.docker.run(self.verify_container("postgres"), ["df", "-Pk", "/", "/var/lib/postgresql"])
        rows = [int(line.split()[3]) * 1024 for line in raw.splitlines()[1:]]
        if len(rows) != 2 or min(rows) < 2 * 1024**3:
            raise RuntimeError("Campaign needs at least 2 GiB free")
        return rows


@contextmanager
def measured(name):
    start = time.monotonic()
    try:
        yield
    finally:
        print(f"{name}: {time.monotonic() - start:.2f} s", flush=True)


def clear_artifacts(directory):
    for path in directory.rglob("*"):
        plain_path(path)
    shutil.rmtree(directory)


def operate(args):
    docker = stand.Docker(23750)
    run_id = args.recover or uuid.uuid4().hex
    directory = run_directory(stand.ROOT, run_id)
    campaign = Campaign(docker, directory, run_id)
    with dispatcher_lease():
        if args.recover:
            record = json.loads(plain_path(directory / "campaign.json").read_text(encoding="utf-8"))
            if record["run_id"] != run_id or set(record["records"]) - set(PARTS):
                raise RuntimeError("Invalid campaign recovery record")
            campaign.records, campaign.baseline = record["records"], record["baseline"]
            campaign.phase = record.get("phase", "legacy journal")
            if campaign.phase is not None and args.confirm_stopped == run_id and "owner_pid" in record:
                require_owner_exited(record["owner_pid"])
            campaign.cleanup(confirmed_stopped=args.confirm_stopped)
            clear_artifacts(directory)
            print(f"PASS: reconciled campaign {run_id}", flush=True)
            return

        from check_electricity_topology_publication import run_scenario

        campaign.baseline = inventory(docker)
        directory.mkdir()
        campaign.phase = "campaign"
        campaign.write_record()
        try:
            print(f"Campaign ID: {run_id}; build tag: {campaign.tag}", flush=True)
            with measured("Isolated build"):
                campaign.reserve("image")
                with campaign.operation("build:image", terminal_rejection=True):
                    docker.build(campaign.tag, manifest_path=args.manifest, isolated=True, campaign_id=run_id)
                    image, _ = campaign.pin("image")
                print(f"Campaign image ID: {image}", flush=True)
            campaign.initialize(*fresh_config(args.powershell, campaign.tag))
            with measured("PostgreSQL initialization"):
                campaign.create("network")
                campaign.create("postgres-data")
                campaign.create("web-state")
                postgres = campaign.create("postgres", campaign.pg_image["Id"], campaign.pg_env,
                                           "postgres-data", "/var/lib/postgresql")
                campaign.verify_container("postgres")
                campaign.start("postgres", postgres)
                docker.wait_postgres(campaign.verify_container("postgres"))
            print(f"Free bytes before migrations [root, data]: {campaign.space()}", flush=True)
            with measured("Web template preparation"):
                campaign.prepare_web("template")
            with measured("Migrations and Web role"):
                campaign.sql(stand.PLATFORM, f"CREATE DATABASE {stand.REGISTER};")
                for database, module in ((stand.PLATFORM, "Platform"), (stand.REGISTER, "Community")):
                    stand.migrate(docker, campaign.verify_container("postgres"), database, module)
                stand.configure_web_role(docker, campaign.verify_container("postgres"), campaign.config)
            with measured("Web template and HTTPS"):
                web = campaign.web("template")
                docker.run(web, ["dotnet", "/app/web/CommunityOS.Web.dll", "platform-account", "add", LOGIN, "user"],
                           data=(campaign.config["administrator_password"] + "\n").encode(),
                           environment=[f"Platform__Database={campaign.connection(stand.PLATFORM, migrator=True)}"])
                with campaign.relay("template"):
                    pass
            for name in SCENARIOS:
                with measured(name):
                    with campaign.operation(f"scenario:{name}"):
                        run_scenario(argparse.Namespace(scenario=name, login=LOGIN, node=args.node), campaign=campaign)
                    plain_path(directory / (name + ".png")).stat()
            print(f"Free bytes before cleanup [root, data]: {campaign.space()}", flush=True)
        except stand.DockerRejected:
            if campaign.phase == "campaign":
                campaign.phase = None
                campaign.write_record()
            raise
        except Exception as error:
            print(f"Campaign stopped: {error}", file=sys.stderr)
            raise
        else:
            campaign.phase = None
            campaign.write_record()
        finally:
            with measured("Cleanup"):
                campaign.cleanup()
                clear_artifacts(directory)
                print("PASS: campaign resources absent and foreign Docker inventory unchanged", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--node")
    parser.add_argument("--powershell")
    parser.add_argument("--manifest", type=Path)
    parser.add_argument("--recover", metavar="RUN_ID")
    parser.add_argument("--confirm-stopped", metavar="RUN_ID",
                        help="Attest confirmed termination of the original local and Docker work")
    args = parser.parse_args()
    if args.confirm_stopped and args.confirm_stopped != args.recover:
        parser.error("--confirm-stopped must match --recover")
    if not args.recover and not (args.node and args.powershell):
        parser.error("--node and --powershell are required for a new campaign")
    try:
        operate(args)
    except (RuntimeError, OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    sys.stdout.reconfigure(errors="backslashreplace")
    main()
