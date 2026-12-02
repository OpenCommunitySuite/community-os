"""Read and verify the source snapshot sent to the stand Docker builder."""

import hashlib
import io
import json
import os
import re
import stat
import subprocess
import tarfile
from pathlib import PurePosixPath


DOCKERFILE = "ops/test-stand/Dockerfile"
FIXED = {".dockerignore", "global.json", "Directory.Build.props", "Directory.Packages.props", DOCKERFILE}
DOTNET_PROJECTS = {"CommunityOS.Modules.Community", "CommunityOS.Modules.Platform",
                   "CommunityOS.Web", "CommunityOS.Worker"}
FRONTEND = "CommunityOS.PlatformApp"
REQUIRED = FIXED | {
    f"src/{project}/{name}"
    for project in DOTNET_PROJECTS
    for name in (f"{project}.csproj", "packages.lock.json")
} | {
    f"src/{FRONTEND}/{name}"
    for name in ("package.json", "pnpm-lock.yaml", "pnpm-workspace.yaml", "tsconfig.json",
                 "build.mjs", "index.html", "community.html")
} | {"src/CommunityOS.Web/BootstrapRehearsal.html"}
GENERATED_DIRS = ("bin", "obj", "node_modules", "dist")
ARTIFACT_DIRS = set(GENERATED_DIRS) | {"logs", "testresults", "coverage"}
RESERVED = re.compile(r"(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\..*)?", re.IGNORECASE)
PRIVATE_KEY = re.compile(rb"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")
# Keep Community migration names compatible with the stand/pr publisher.
MIGRATION_NAME = re.compile(r"[0-9]{3}_[a-z0-9]+(?:_[a-z0-9]+)*\.sql")


def git(root, *args):
    result = subprocess.run(["git", "--no-optional-locks", *args], cwd=root,
                            check=False, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    if result.returncode:
        raise RuntimeError(f"Cannot read build inputs with git {args[0]}: "
                           f"{result.stderr.decode(errors='replace').strip()}")
    return result.stdout.decode("utf-8")


def records(output):
    return output.removesuffix("\0").split("\0") if output else []


def tracked(source):
    paths = set()
    for record in records(source):
        metadata, path = record.split("\t", 1)
        mode, _, stage_or_object = metadata.split()
        if mode not in {"100644", "100755"} or stage_or_object in {"1", "2", "3"}:
            raise ValueError(f"Unsupported Git entry in build context: {path!r}")
        if path in paths:
            raise ValueError(f"Conflicting Git entries in build context: {path!r}")
        paths.add(path)
    return paths


def validate_path(path):
    if path in FIXED:
        return
    parts = path.split("/")
    if len(parts) < 3 or parts[0] != "src" or parts[1] not in DOTNET_PROJECTS | {FRONTEND}:
        raise ValueError(f"Unexpected build input: {path!r}")
    for part in parts:
        if (not re.fullmatch(r"[A-Za-z0-9_.-]+", part) or part in {".", ".."}
                or part.endswith(".") or RESERVED.fullmatch(part)
                or part.lower() in ARTIFACT_DIRS
                or (part.startswith(".") and path != f"src/{FRONTEND}/.gitignore")):
            raise ValueError(f"Unsafe build input path: {path!r}")
    if path not in REQUIRED and path != f"src/{FRONTEND}/.gitignore":
        if PurePosixPath(path).suffix not in {".cs", ".ts", ".tsx", ".sql", ".html", ".mjs"}:
            raise ValueError(f"Unsupported build input type: {path!r}")


def validate_addition(path):
    validate_path(path)
    if path in FIXED:
        raise ValueError(f"Fixed build input cannot be an addition: {path!r}")
    _, project, *parts = path.split("/")
    suffix = PurePosixPath(path).suffix
    if project in DOTNET_PROJECTS and suffix == ".cs":
        return
    if project == FRONTEND and len(parts) == 1 and suffix in {".ts", ".tsx"}:
        return
    if (project in {"CommunityOS.Modules.Community", "CommunityOS.Modules.Platform"}
            and parts[:-1] == ["Infrastructure", "Migrations"]
            and MIGRATION_NAME.fullmatch(parts[-1])):
        return
    raise ValueError(f"Unsupported new build input: {path!r}")


def validate_conflicts(paths):
    prefixes = {}
    for path in sorted(paths):
        parts = path.split("/")
        for length in range(1, len(parts) + 1):
            prefix = "/".join(parts[:length])
            existing = prefixes.setdefault(prefix.lower(), prefix)
            if existing != prefix or (prefix != path and prefix in paths):
                raise ValueError(f"Conflicting build input paths: {existing!r}, {path!r}")


def inventory(root, additions):
    head = git(root, "rev-parse", "--verify", "HEAD").strip()
    baseline = tracked(git(root, "ls-tree", "-rz", head, "--", "src"))
    indexed = tracked(git(root, "ls-files", "-z", "--stage", "--", "src"))
    untracked = set(records(git(root, "ls-files", "-z", "--others", "--exclude-standard",
                                *(f"--exclude={directory}/" for directory in GENERATED_DIRS), "--", "src")))
    ignored_indexed = set(records(git(root, "ls-files", "-z", "--cached", "--ignored",
                                      "--exclude-standard", "--", "src")))
    new = (indexed | untracked) - baseline
    for path in sorted(new | additions):
        validate_addition(path)
        if path in ignored_indexed:
            raise ValueError(f"Ignored new build input in Git index: {path!r}")
    if new != additions:
        raise ValueError(f"Build additions differ from the working tree "
                         f"(missing confirmation: {sorted(new - additions)!r}; "
                         f"unexpected confirmation: {sorted(additions - new)!r})")
    paths = baseline | additions | FIXED
    for path in paths:
        validate_path(path)
    validate_conflicts(paths)
    return head, paths


def file_state(root, name):
    """Inspect every component without following links, including Windows junctions."""
    current = root
    parts = name.split("/")
    states = []
    for index, part in enumerate(parts):
        current /= part
        try:
            info = current.lstat()
        except FileNotFoundError:
            return None
        is_file = index == len(parts) - 1
        reparse = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
        expected = stat.S_ISREG if is_file else stat.S_ISDIR
        if reparse or not expected(info.st_mode) or (is_file and info.st_nlink != 1):
            raise ValueError(f"Build input must use ordinary files and directories: {name!r}")
        states.append(signature(info) if is_file else (info.st_dev, info.st_ino))
    return states


def signature(info):
    return (info.st_dev, info.st_ino, info.st_mode, info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def read_input(root, name):
    before = file_state(root, name)
    if before is None:
        return None
    with (root / name).open("rb") as source:
        opened = signature(os.fstat(source.fileno()))
        # On Windows lstat and fstat can expose different ctime values.
        if opened[:-1] != before[-1][:-1]:
            raise ValueError(f"Build input changed while opening: {name!r}")
        payload = source.read()
        after_read = signature(os.fstat(source.fileno()))
    if after_read != opened or file_state(root, name) != before or len(payload) != before[-1][3]:
        raise ValueError(f"Build input changed while reading: {name!r}")
    if PRIVATE_KEY.search(payload):
        raise ValueError(f"Private key material in build input: {name!r}")
    return payload


def encode(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")


def describe(root, head, paths, additions, tar=None):
    files, deleted = [], []
    missing = REQUIRED - paths
    if missing:
        raise ValueError(f"Missing required build inputs: {sorted(missing)!r}")
    for name in sorted(paths):
        payload = read_input(root, name)
        if payload is None:
            if name in REQUIRED | additions:
                raise ValueError(f"Missing required build input: {name!r}")
            deleted.append(name)
            continue
        files.append({"path": name, "size": len(payload), "sha256": hashlib.sha256(payload).hexdigest()})
        if tar is not None:
            entry = tarfile.TarInfo(name)
            entry.size = len(payload)
            tar.addfile(entry, io.BytesIO(payload))
    return {"version": 1, "base_head": head, "additions": sorted(additions), "deleted": deleted,
            "files": files, "context_sha256": hashlib.sha256(encode(files)).hexdigest()}


def snapshot(root, additions, *, archive=None, expected=None):
    if (not isinstance(additions, list) or any(not isinstance(path, str) for path in additions)
            or len(set(additions)) != len(additions)):
        raise ValueError("Build additions must be a list of distinct paths")
    additions = set(additions)
    head, paths = inventory(root, additions)
    if archive is None:
        manifest = describe(root, head, paths, additions)
    else:
        with tarfile.open(fileobj=archive, mode="w") as tar:
            manifest = describe(root, head, paths, additions, tar)
    final_head, final_paths = inventory(root, additions)
    if manifest != describe(root, final_head, final_paths, additions):
        raise ValueError("Build context changed while preparing the snapshot")
    if expected is not None and encode(manifest) != encode(expected):
        raise ValueError("Build context does not match the approved manifest")
    return manifest
