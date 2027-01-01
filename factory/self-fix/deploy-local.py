#!/usr/bin/env python3
"""Activate a verified local CLI and hand its sprint back to the panel."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile

ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}")
REV = re.compile(r"[a-f0-9]{40,64}")
SOURCE = re.compile(r"(?:factory/agents/[a-z][a-z0-9-]*\.md|factory/orchestrator/"
                    r"SoftwareFactory\.(?:Core|Cli|Tests)/[A-Za-z0-9_/.-]+\.cs)")


def write_atomic(path, data, mode=0o600):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
        temporary = Path(file.name)
        try:
            file.write(data)
            file.flush()
            os.fchmod(file.fileno(), mode)
            os.fsync(file.fileno())
            file.close()
            temporary.replace(path)
        finally:
            temporary.unlink(missing_ok=True)


def normalized(data):
    return data.replace(b"\r\n", b"\n")


def build_cli(checkout, cache):
    # ProtectHome=read-only also protects NuGet's default HTTP cache. A warm
    # cache used to hide this until the vulnerability feed needed refreshing.
    http_cache = cache / "nuget-http-cache"
    http_cache.mkdir(mode=0o700, exist_ok=True)
    if http_cache.is_symlink() or not http_cache.is_dir():
        raise ValueError("Invalid NuGet cache directory")
    env = {**os.environ, "NUGET_HTTP_CACHE_PATH": str(http_cache)}
    return Path(subprocess.check_output(["node", str(checkout / "factory/cli-bootstrap.mjs")],
                                        cwd=checkout, env=env, text=True, timeout=360).strip())


def repair_files(git, base, commit):
    """Only accept a linear repair chain with disjoint batches and one verified tip."""
    chain = git("rev-list", "--parents", "--reverse", "--max-count=4", f"{base}..{commit}").decode().splitlines()
    if not 1 <= len(chain) <= 3:
        raise ValueError("Expected one to three repair batches")
    previous, seen, changes = base, set(), []
    for row in chain:
        revision, *parents = row.split()
        if parents != [previous]:
            raise ValueError("Repair batches are not rooted at the verified base")
        rows = git("diff", "--name-status", "-z", "--no-renames", previous, revision).split(b"\0")[:-1]
        if not rows or len(rows) % 2 or len(rows) > 12:
            raise ValueError("Expected one to six files per repair batch")
        for kind, path in zip(rows[::2], rows[1::2]):
            if path in seen:
                raise ValueError("Repair batches must not overlap")
            seen.add(path)
            changes.append((kind, path))
        previous = revision
    if previous != commit:
        raise ValueError("Repair batches do not end at the verified commit")
    return changes


def main():
    directory, base, commit, project, sprint, task, attempts = sys.argv[1:]
    if not all(ID.fullmatch(x) for x in (project, sprint, task)) or not all(REV.fullmatch(x) for x in (base, commit)):
        raise ValueError("Invalid repair coordinates")
    attempts = int(attempts)
    cache = Path(os.environ["STATE_DIRECTORY"])
    root = Path(os.environ["SELF_FIX_FACTORY_ROOT"]).resolve()
    checkout = Path(directory)
    requests = cache / "resume"
    requests.mkdir(exist_ok=True)
    identity = hashlib.sha256(f"{project}/{sprint}/{task}/{attempts}".encode()).hexdigest()
    request = requests / f"{identity}.json"
    receipt = request.with_suffix(".done")

    def git(*args):
        return subprocess.check_output(["git", "-C", directory, *args])

    if git("rev-parse", "HEAD").decode().strip() != commit:
        raise ValueError("The verified commit is not checked out")
    state = json.loads((root / "projects" / project / ".factory/state.json").read_text(encoding="utf-8"))
    sprints = state.get("sprints") or []
    if (state.get("status") != "blocked" or state.get("activeSprintId") or state.get("autoResumePending")
            or not sprints or sprints[-1]["id"] != sprint or sprints[-1].get("automaticDeploymentRecovery")):
        print("superseded", flush=True)
        return
    latest = sprints[-1]
    tasks = (state.get("plan") or {}).get("tasks", [])
    if task == "deployment" and latest["status"] == "needsRework":
        deployment = state.get("deployment") or {}
        matches = ((state.get("error") or "").startswith("Automatic sprint limit reached (")
                   and deployment.get("status") == "failed" and deployment.get("failureKind") == "quality"
                   and deployment.get("attempts") == attempts and attempts > 0
                   and tasks and all(t.get("status") == "done" for t in tasks)
                   and not any(bug.get("taskId") != "deployment" and bug.get("status") != "resolved"
                               for bug in (state.get("bugs") or [])))
    elif latest["status"] == "blocked" and task != "deployment":
        failed = [t for t in tasks if t.get("status") == "failed" and t["id"] in (latest.get("taskIds") or [])]
        matches = (attempts == 0 and not failed) if task == "sprint" else any(
            t["id"] == task and t.get("attempts", 0) == attempts for t in failed)
    else:
        matches = False
    if not matches:
        print("superseded", flush=True)
        return
    if not request.exists() and not receipt.exists():
        changes = []
        for raw_kind, raw_name in repair_files(git, base, commit):
            kind, name = raw_kind.decode(), raw_name.decode()
            target = root.parent / name
            if (kind not in ("A", "M") or not SOURCE.fullmatch(name) or ".." in Path(name).parts
                    or target != target.resolve() or not (checkout / name).is_file()
                    or not git("ls-tree", commit, "--", name).startswith(b"100644 ")):
                raise ValueError("Unapproved source path or type")
            original = target.read_bytes() if target.exists() else None
            expected = git("show", f"{base}:{name}") if kind == "M" else None
            new = git("show", f"{commit}:{name}")
            matches_base = (original is None and expected is None) or (
                original is not None and expected is not None and normalized(original) == normalized(expected))
            if original != new and not matches_base:
                raise ValueError(f"Live source changed since verification: {name}")
            if original != new:
                mode = stat.S_IMODE(target.stat().st_mode) if original is not None else 0o644
                changes.append((target, original, new, mode))

        bundle_root = cache / "releases"
        bundle_root.mkdir(exist_ok=True)
        bundle = bundle_root / commit
        if not bundle.exists():
            cli = build_cli(checkout, cache)
            if not cli.is_file() or not cli.resolve().is_relative_to(checkout.resolve()):
                raise ValueError("CLI build did not return a bundle")
            staging = Path(tempfile.mkdtemp(prefix=".release-", dir=bundle_root))
            try:
                shutil.copytree(cli.parent, staging, dirs_exist_ok=True)
                staging.rename(bundle)
            finally:
                if staging.exists():
                    shutil.rmtree(staging)
        applied = []
        try:
            for target, original, new, mode in changes:
                if (target.read_bytes() if target.exists() else None) != original:
                    raise ValueError(f"Live source changed during build: {target.name}")
                target.parent.mkdir(parents=True, exist_ok=True)
                write_atomic(target, new, mode)
                applied.append((target, original, mode))
            write_atomic(request, json.dumps({"revision": commit, "project": project,
                                              "sprint": sprint, "task": task, "attempts": attempts}).encode())
        except Exception:
            for target, original, mode in reversed(applied):
                if original is None:
                    target.unlink()
                else:
                    write_atomic(target, original, mode)
            raise
    print("prepared", flush=True)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Local deployment failed: {error}", file=sys.stderr)
        raise SystemExit(1)
