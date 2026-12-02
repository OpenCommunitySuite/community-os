import hashlib
import io
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch

import build_context as context
import stand


class BuildContextTests(unittest.TestCase):
    changed = "src/CommunityOS.Web/Changed.cs"
    removed = "src/CommunityOS.Web/Removed.cs"
    additions = {
        "src/CommunityOS.Web/New.cs": b"record New;\r\n",
        "src/CommunityOS.PlatformApp/New.tsx": b"export const New = <div />;\n",
        "src/CommunityOS.PlatformApp/new-model.ts": b"export type NewModel = { id: string };\n",
        "src/CommunityOS.Modules.Community/Infrastructure/Migrations/999_new_v2.sql": b"BEGIN;\nCOMMIT;\n",
    }

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        repo = Path(temp.name) / "repo"
        repo.mkdir()
        self.root = repo
        self.git("init", "-q")
        self.git("config", "core.autocrlf", "false")
        self.git("config", "user.name", "Stand Test")
        self.git("config", "user.email", "stand@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.write(".gitignore", b"bin/\nobj/\n*.local.json\n")
        for name in context.REQUIRED | {self.changed, self.removed}:
            self.write(name, f"baseline: {name}\r\n".encode())
        self.git("add", "--", ".")
        self.git("commit", "-qm", "Fixture")
        self.root = Path(temp.name) / "worktree"
        self.git("-C", str(repo), "worktree", "add", "--detach", str(self.root), "HEAD", cwd=repo)
        self.index = Path(self.git("rev-parse", "--path-format=absolute", "--git-path", "index").strip())
        self.head = self.git("rev-parse", "HEAD").strip()
        self.index_before = self.index.read_bytes()
        self.addCleanup(self.assert_git_unchanged)

    def git(self, *args, cwd=None):
        return subprocess.check_output(["git", "--no-optional-locks", *args],
                                       cwd=cwd or self.root, encoding="utf-8")

    def write(self, name, data):
        file = self.root / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(data)

    def assert_git_unchanged(self):
        self.assertEqual(self.index.read_bytes(), self.index_before)
        self.assertEqual(self.git("rev-parse", "HEAD").strip(), self.head)

    def archive(self, additions=(), expected=None):
        payload = io.BytesIO()
        manifest = context.snapshot(self.root, list(additions), archive=payload, expected=expected)
        payload.seek(0)
        with tarfile.open(fileobj=payload) as tar:
            members = tar.getmembers()
            self.assertEqual([item.name for item in members], sorted({item.name for item in members}))
            self.assertTrue(all(item.isfile() for item in members))
            archived = {item.name: tar.extractfile(item).read() for item in members}
        files = [{"path": name, "size": len(data), "sha256": hashlib.sha256(data).hexdigest()}
                 for name, data in archived.items()]
        self.assertEqual(manifest["files"], files)
        self.assertEqual(manifest["context_sha256"], hashlib.sha256(context.encode(files)).hexdigest())
        self.assertEqual(manifest["base_head"], self.head)
        return manifest, archived

    def test_clean_checkout(self):
        manifest, archived = self.archive()
        self.assertEqual(manifest["deleted"], [])
        self.assertEqual(manifest["additions"], [])
        self.assertEqual(set(archived), context.REQUIRED | {self.changed, self.removed})
        self.assertEqual(archived[self.changed], f"baseline: {self.changed}\r\n".encode())

    def test_working_tree_bytes_with_additions_and_deletion(self):
        clean, _ = self.archive()
        self.write(self.changed, b"record Modified;\r\n")
        (self.root / self.removed).unlink()
        for name, data in self.additions.items():
            self.write(name, data)
        manifest = context.snapshot(self.root, list(self.additions))
        verified, archived = self.archive(self.additions, expected=manifest)
        self.assertEqual(verified["deleted"], [self.removed])
        self.assertEqual(verified["additions"], sorted(self.additions))
        self.assertNotEqual(verified["context_sha256"], clean["context_sha256"])
        self.assertEqual(archived[self.changed], b"record Modified;\r\n")
        self.assertNotIn(self.removed, archived)
        self.assertEqual({name: archived[name] for name in self.additions}, self.additions)

    def test_new_inputs_need_exact_confirmation(self):
        for name, data in self.additions.items():
            self.write(name, data)
        with self.assertRaisesRegex(ValueError, "missing confirmation"):
            self.archive(list(self.additions)[:-1])
        with self.assertRaisesRegex(ValueError, "unexpected confirmation"):
            self.archive([*self.additions, "src/CommunityOS.Web/Absent.cs"])
        with self.assertRaisesRegex(ValueError, "distinct paths"):
            self.archive([self.changed, self.changed])

    def test_ignored_and_generated_inputs_are_excluded(self):
        for directory in ("bin", "obj", "dist", "node_modules"):
            self.write(f"src/CommunityOS.Web/{directory}/Generated.cs", b"generated")
        self.write("src/CommunityOS.Web/settings.local.json", b"local")
        _, archived = self.archive()
        self.assertEqual(set(archived), context.REQUIRED | {self.changed, self.removed})
        with self.assertRaisesRegex(ValueError, "Unsafe"):
            self.archive(["src/CommunityOS.Web/dist/Generated.cs"])

    def test_unsupported_local_settings_fail(self):
        self.write("src/CommunityOS.Web/appsettings.Development.json", b"{}")
        with self.assertRaisesRegex(ValueError, "Unsupported"):
            self.archive()

    def test_unsupported_frontend_and_migration_additions_fail(self):
        for name in ("src/CommunityOS.PlatformApp/src/New.tsx",
                     "src/CommunityOS.Modules.Community/Infrastructure/Migrations/999_new__v2.sql",
                     "src/CommunityOS.Modules.Community/Infrastructure/Migrations/999_new_.sql"):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "Unsupported new"):
                self.archive([name])

    def test_index_entries_do_not_bypass_approval_or_ignore_rules(self):
        added = next(iter(self.additions))
        self.write(added, b"record Staged;\n")
        self.git("add", "--", added)
        self.index_before = self.index.read_bytes()
        with self.assertRaisesRegex(ValueError, "missing confirmation"):
            self.archive()
        _, archived = self.archive([added])
        self.assertEqual(archived[added], b"record Staged;\n")
        self.write(".gitignore", b"New.cs\n")
        with self.assertRaisesRegex(ValueError, "Ignored new build input"):
            self.archive([added])

    def test_unsafe_paths_and_conflicts_fail(self):
        for path in ("../escape.cs", "src/CommunityOS.Web/../escape.cs",
                     "src/CommunityOS.Web/.git/Hidden.cs", "src/CommunityOS.Web/CON.cs",
                     "src/CommunityOS.Web/Wrong\\Name.cs", "global.json"):
            with self.subTest(path=path), self.assertRaises(ValueError):
                self.archive([path])
        # A case mismatch in a parent is unsafe even when file basenames differ.
        with self.assertRaisesRegex(ValueError, "Conflicting"):
            context.validate_conflicts({"src/Project/Folder/One.cs", "src/Project/folder/Two.cs"})
        with self.assertRaisesRegex(ValueError, "Conflicting"):
            context.validate_conflicts({"src/Project/One.cs", "src/Project/One.cs/Two.cs"})

    def test_links_fail(self):
        name = "src/CommunityOS.Web/Linked.cs"
        os.link(self.root / self.changed, self.root / name)
        with self.assertRaisesRegex(ValueError, "ordinary files"):
            self.archive([name])
        (self.root / name).unlink()
        directory = self.root / "src/CommunityOS.Web"
        target = self.root / "other"
        directory.rename(target)
        if os.name == "nt":
            import _winapi

            _winapi.CreateJunction(str(target), str(directory))
            self.addCleanup(directory.rmdir)
        else:
            directory.symlink_to(target, target_is_directory=True)
        with self.assertRaises(ValueError):
            self.archive()

    def test_missing_required_input_and_private_key_fail(self):
        self.write(self.changed, b"-----BEGIN RSA PRIVATE KEY-----\nsynthetic")
        with self.assertRaisesRegex(ValueError, "Private key"):
            self.archive()
        self.write(self.changed, b"record Changed;\n")
        (self.root / "src/CommunityOS.Web/packages.lock.json").unlink()
        with self.assertRaisesRegex(ValueError, "Missing required"):
            self.archive()

    def test_manifest_must_match_and_changes_during_packaging_fail(self):
        manifest, _ = self.archive()
        with self.assertRaisesRegex(ValueError, "approved manifest"):
            self.archive(expected={**manifest, "context_sha256": "0" * 64})
        self.write(self.changed, b"changed after approval")
        with self.assertRaisesRegex(ValueError, "approved manifest"):
            self.archive(expected=manifest)
        original = context.read_input

        def change_after_read(root, name):
            data = original(root, name)
            if name == self.changed:
                self.write(name, b"changed while packaging")
            return data

        with patch.object(context, "read_input", side_effect=change_after_read):
            with self.assertRaisesRegex(ValueError, "changed while preparing"):
                self.archive()

    def test_invalid_context_fails_before_contacting_docker(self):
        self.write(next(iter(self.additions)), b"unapproved")
        with patch.object(stand, "ROOT", self.root), patch.object(stand.http.client, "HTTPConnection") as http:
            with self.assertRaisesRegex(ValueError, "missing confirmation"):
                stand.Docker(23750).build("communityos-test-stand:fixture")
            http.assert_not_called()
