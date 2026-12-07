#!/usr/bin/env python3
"""Check that a published repair can be applied to the live factory source."""
import os
from pathlib import Path
import re
import subprocess
import sys

repo, base, commit, project, sprint, task = sys.argv[1:]
if not all(re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}", item) for item in (project, sprint, task)):
    raise SystemExit("Invalid project, sprint or task identifier")
if not all(re.fullmatch(r"[a-f0-9]{40,64}", item) for item in (base, commit)):
    raise SystemExit("Invalid source revision")
root = Path(os.environ["SELF_FIX_FACTORY_ROOT"]).resolve().parent
def git(*args):
    return subprocess.run(["git", "-C", repo, *args], check=True, capture_output=True).stdout
if git("rev-parse", "HEAD").decode().strip() != commit:
    raise SystemExit("The published revision is not checked out")
changes = git("diff", "--name-status", "-z", "--no-renames", base, commit).split(b"\0")[:-1]
if not changes or len(changes) % 2:
    raise SystemExit("The repair has no verifiable files")
allowed = re.compile(r"(?:factory/agents/[a-z][a-z0-9-]*\.md|factory/orchestrator/SoftwareFactory\.(?:Core|Cli|Tests)/[A-Za-z0-9_/.-]+\.cs)")
for raw_kind, raw_path in zip(changes[::2], changes[1::2]):
    kind, name = raw_kind.decode(), raw_path.decode()
    if kind not in ("A", "M") or not allowed.fullmatch(name):
        raise SystemExit("Unexpected file in published repair")
    target = (root / name).resolve()
    if not target.is_relative_to(root):
        raise SystemExit("Repair path escapes the factory")
    if kind == "A":
        if target.exists():
            raise SystemExit(f"Live file already exists: {name}")
    elif not target.is_file() or target.read_bytes().replace(b"\r\n", b"\n") != git("show", f"{base}:{name}").replace(b"\r\n", b"\n"):
        raise SystemExit(f"Live file changed since the repair base: {name}")
print("Published repair matches the live source base")
