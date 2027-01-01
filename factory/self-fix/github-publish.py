#!/usr/bin/env python3
"""Publish verified local Self Fix deltas on a dedicated branch with a separate service identity."""
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys
import tempfile

SOURCE = re.compile(r"factory/(?:agents/[a-z][a-z0-9-]*\.md|orchestrator/"
                    r"SoftwareFactory\.(?:Core|Cli|Tests)/[A-Za-z0-9_/.-]+\.cs)")
PATCH = re.compile(r"\d{16,20}-([a-f0-9]{64})\.patch")
SECRET = re.compile(rb"(?im)^\+.*(?:-----BEGIN [\w ]*PRIVATE KEY-----|github_pat_|gh[pousr]_[\w-]{20,}|"
                    rb"sk-[\w-]{24,}|https?://[^/\s]+:[^/\s]+@)")


def git(directory, *args, data=None):
    return subprocess.run(["git", "-c", "core.hooksPath=/dev/null", "-c", "user.name=Software Factory",
                           "-c", "user.email=self-fix@localhost", *args], cwd=directory, input=data,
                          capture_output=True, timeout=60, check=True).stdout


def commit_patch(repo, data, digest):
    """Commit bounded batches in the temporary repo. Push the complete change only once."""
    if not data or len(data) > 256000 or SECRET.search(data):
        raise ValueError("Invalid patch or possible credential")
    stats = git(repo, "apply", "--numstat", "-z", "-", data=data).decode()
    paths = [line.split("\t", 2)[-1] for line in stats.split("\0") if line]
    if not 1 <= len(paths) <= 18 or len(set(paths)) != len(paths):
        raise ValueError("Invalid file count or duplicate paths")
    if any(not SOURCE.fullmatch(path) or ".." in Path(path).parts for path in paths):
        raise ValueError("Unexpected path or file type")
    for start in range(0, len(paths), 6):
        batch = paths[start:start + 6]
        stage_batch(repo, data, batch)
        # The receipt check uses the exact digest on the final commit, including after interrupted pushes.
        suffix = "" if start + len(batch) == len(paths) else f" (batch {start // 6 + 1})"
        git(repo, "commit", "-q", "-m", f"Self Fix: {digest}{suffix}")


def stage_batch(repo, data, batch):
    git(repo, "apply", "--cached", "--whitespace=error", *("--include=" + path for path in batch), "-", data=data)
    rows = git(repo, "diff", "--cached", "--name-status", "-z", "--no-renames").decode().split("\0")[:-1]
    if not rows or len(rows) != len(batch) * 2 or set(rows[1::2]) != set(batch) or len(rows) > 12:
        raise ValueError("Invalid file count")
    for kind, path in zip(rows[::2], rows[1::2]):
        if (kind not in ("A", "M") or not SOURCE.fullmatch(path) or ".." in Path(path).parts
                or not git(repo, "ls-files", "-s", "--", path).startswith(b"100644 ")):
            raise ValueError("Unexpected path or file type")
    git(repo, "diff", "--cached", "--check")


def publish(remote, branch, queue, state, check=False):
    if not re.fullmatch(r"self-fix/[a-zA-Z0-9_-]+", branch):
        raise ValueError("A dedicated self-fix branch is required")
    pending = []
    for file in sorted(queue.glob("*.patch")):
        match = PATCH.fullmatch(file.name)
        if not match or file.is_symlink() or not file.is_file():
            raise ValueError("Unexpected queue entry")
        if not (state / file.stem).exists():
            pending.append((file, match[1]))
    if not check and not pending:
        return
    with tempfile.TemporaryDirectory() as folder:
        repo = Path(folder)
        git(repo, "init", "-q", "--initial-branch", branch)
        ref = f"refs/heads/{branch}"
        git(repo, "fetch", "--no-tags", "--depth=1", "--", remote, ref)
        git(repo, "update-ref", "HEAD", "FETCH_HEAD")
        git(repo, "read-tree", "HEAD")
        if check:
            git(repo, "push", "--dry-run", "--", remote, f"HEAD:{ref}")
            print(f"GitHub access verified for {branch}")
            return
        for file, digest in pending[:10]:
            with file.open("rb") as source:
                data = source.read(256001)
            if hashlib.sha256(data).hexdigest() != digest:
                raise ValueError("Incorrect patch digest")
            # A network interruption can happen after the push but before the receipt.
            if git(repo, "log", "-1", "--format=%B").strip() != f"Self Fix: {digest}".encode():
                commit_patch(repo, data, digest)
                git(repo, "push", "--", remote, f"HEAD:{ref}")
            commit = git(repo, "rev-parse", "HEAD").strip().decode()
            (state / file.stem).write_text(commit + "\n", encoding="ascii")
            print(f"GitHub published {commit} on {branch}", flush=True)


def main():
    credentials = Path(os.environ["CREDENTIALS_DIRECTORY"])
    settings = json.loads((credentials / "settings").read_text(encoding="utf-8-sig"))
    if not any(k.lower() == "selffixgithubsync" and v is True for k, v in settings.items()):
        print("GitHub synchronization paused")
        return
    remote = os.environ["SELF_FIX_GITHUB_REPO"]
    if not re.fullmatch(r"git@github\.com:[\w.-]+/[\w.-]+\.git", remote):
        raise ValueError("Expected a GitHub SSH address")
    os.environ.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL="/dev/null", GIT_TERMINAL_PROMPT="0",
                      GIT_SSH_COMMAND=shlex.join(["ssh", "-F", "/dev/null", "-i", str(credentials / "identity"),
                          "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes", "-o", "StrictHostKeyChecking=yes",
                          "-o", f"UserKnownHostsFile={credentials / 'known_hosts'}", "-o", "ConnectTimeout=10"]))
    publish(remote, os.environ["SELF_FIX_GITHUB_BRANCH"], Path(os.environ["SELF_FIX_GITHUB_QUEUE"]),
            Path(os.environ["STATE_DIRECTORY"]), check=sys.argv[1:] == ["--check"])


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"GitHub publication failed ({type(error).__name__}). Check branch, access and pending patches.",
              file=sys.stderr)
        sys.exit(1)
