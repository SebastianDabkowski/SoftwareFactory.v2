import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).parent
if sys.platform != "linux":
    raise unittest.SkipTest("The Self Fix publisher runs under systemd on Linux")
worker = runpy.run_path(str(HERE / "self-fix.py"))
publisher = runpy.run_path(str(HERE / "github-publish.py"))
git = publisher["git"]
publish = publisher["publish"]


class PublishingTests(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.root = Path(root.name)
        self.remote = self.root / "public"
        self.local = self.root / "private"
        self.state = self.root / "receipts"
        self.queue = self.root / "github-outbox"
        self.branch = "self-fix/ovh"
        self.state.mkdir()
        self.remote.mkdir()
        git(self.remote, "init", "-q", "--initial-branch", "main")
        self.name = "factory/agents/qa.md"
        (self.remote / self.name).parent.mkdir(parents=True)
        (self.remote / self.name).write_text("initial\n")
        self.main = self.commit(self.remote)
        git(self.remote, "branch", self.branch)
        git(self.root, "clone", "-q", str(self.remote), str(self.local))
        (self.local / "private.txt").write_text("VPS only\n")
        self.base = self.commit(self.local)

    def commit(self, repo):
        git(repo, "add", ".")
        git(repo, "commit", "-qm", "test")
        return git(repo, "rev-parse", "HEAD").strip().decode()

    def enqueue(self, text="verified\n", name=None):
        path = self.local / (name or self.name)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
        commit = self.commit(self.local)
        worker["queue_github_patch"](self.local, self.base, commit, self.root)
        self.base = commit

    def sync(self, **kwargs):
        publish(str(self.remote), self.branch, self.queue, self.state, **kwargs)

    def test_only_verified_delta_and_idempotent_after_missing_receipt(self):
        self.enqueue()
        self.sync(check=True)
        self.assertEqual(git(self.remote, "rev-parse", self.branch).strip().decode(), self.main)
        self.sync()
        self.assertEqual(git(self.remote, "show", f"{self.branch}:{self.name}"), b"verified\n")
        self.assertNotIn(b"private.txt", git(self.remote, "ls-tree", "-r", self.branch))
        self.assertEqual(git(self.remote, "rev-parse", "main").strip().decode(), self.main)
        next(self.state.iterdir()).unlink()
        self.sync()
        self.enqueue("verified twice\n")
        self.sync()
        self.sync()
        self.assertEqual(git(self.remote, "rev-list", "--count", f"main..{self.branch}").strip(), b"2")

    def test_local_repair_to_publication(self):
        repair = worker["repair"]
        for folder in ["public-router", "orchestrator/SoftwareFactory.Core",
                       "orchestrator/SoftwareFactory.Cli", "orchestrator/SoftwareFactory.Tests"]:
            directory = self.local / "factory" / folder
            directory.mkdir(parents=True)
            (directory / "fixture.md").write_text("local context\n")
        incident = ("synthetic", "sprint-0001", "task-101", 1, "qa-preview")
        candidate = self.root / "candidate.json"
        deploy = self.root / "deploy.sh"
        deploy.write_text("#!/bin/sh\necho queued\n")
        deploy.chmod(0o700)
        diff = ("diff --git a/factory/agents/qa.md b/factory/agents/qa.md\n"
                "--- a/factory/agents/qa.md\n+++ b/factory/agents/qa.md\n"
                "@@ -1 +1 @@\n-initial\n+verified\n")
        with patch.dict(os.environ, SELF_FIX_LOCAL="1", SELF_FIX_GITHUB_OUTBOX="1",
                        SELF_FIX_REPO=str(self.remote), SELF_FIX_BRANCH="main",
                        SELF_FIX_VERIFY="/usr/bin/true", SELF_FIX_DEPLOY=str(deploy)), \
                patch.dict(repair.__globals__, blocked_sprints=lambda root: [incident],
                           propose_repair=lambda *args: (diff, "test", None)):
            result = repair(incident, self.local / "factory", candidate, lambda phase: None)
        self.assertEqual(result, "retryQueued")
        self.assertEqual(len(list(self.queue.glob("*.patch"))), 1)
        self.sync()
        self.assertEqual(git(self.remote, "show", f"{self.branch}:{self.name}"), b"verified\n")
        self.assertEqual(git(self.remote, "show", f"main:{self.name}"), b"initial\n")
        self.assertNotIn(b"fixture.md", git(self.remote, "ls-tree", "-r", self.branch))

    def test_batches_push_once_and_a_late_conflict_does_not_publish_a_prefix(self):
        for i in range(7):
            (self.local / f"factory/agents/qa{i}.md").write_text("new\n")
        self.enqueue("verified\n")
        with patch.dict(publish.__globals__, git=unittest.mock.Mock(wraps=git)):
            self.sync()
            calls = publish.__globals__["git"].call_args_list
            self.assertEqual(sum(call.args[1] == "push" for call in calls), 1)
        self.assertEqual(git(self.remote, "rev-list", "--count", f"main..{self.branch}").strip(), b"2")
        tip = git(self.remote, "rev-parse", self.branch)
        (self.local / "factory/agents/qa6.md").write_text("different on VPS\n")
        self.base = self.commit(self.local)
        for i in range(7):
            (self.local / f"factory/agents/qa{i}.md").write_text("updated\n")
        self.enqueue("verified again\n")
        with self.assertRaises(subprocess.CalledProcessError):
            self.sync()
        self.assertEqual(git(self.remote, "rev-parse", self.branch), tip)

    def test_pause_makes_no_git_calls(self):
        self.enqueue()
        (self.root / "settings").write_text(json.dumps({"selfFixGitHubSync": False}))
        main = publisher["main"]
        with patch.dict(os.environ, CREDENTIALS_DIRECTORY=str(self.root)), patch.dict(
                main.__globals__, git=lambda *a, **k: self.fail("Git called")):
            main()
        self.assertFalse(list(self.state.iterdir()))

    def test_conflict_retains_patch_and_does_not_change_remote(self):
        (self.local / self.name).write_text("different on VPS\n")
        self.base = self.commit(self.local)
        self.enqueue()
        with self.assertRaises(subprocess.CalledProcessError):
            self.sync()
        self.assertTrue(list(self.queue.glob("*.patch")))
        self.assertFalse(list(self.state.iterdir()))
        self.assertEqual(git(self.remote, "rev-parse", self.branch).strip().decode(), self.main)

    def test_rejects_other_paths_and_modified_queue_entries(self):
        self.enqueue("never publish\n", "factory/projects/example/src/App.cs")
        with self.assertRaisesRegex(ValueError, "Unexpected path"):
            self.sync()
        next(self.queue.glob("*.patch")).write_bytes(b"tampered")
        with self.assertRaisesRegex(ValueError, "digest"):
            self.sync()
        with self.assertRaisesRegex(ValueError, "branch"):
            publish(str(self.remote), "main", self.queue, self.state)
        self.assertFalse(list(self.state.iterdir()))

    def test_rejects_embedded_credentials(self):
        self.enqueue("github_pat_" + ("x" * 25))
        with self.assertRaisesRegex(ValueError, "credential"):
            self.sync()


if __name__ == "__main__":
    unittest.main()
