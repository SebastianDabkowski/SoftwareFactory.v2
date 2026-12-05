#!/usr/bin/env python3
"""Watch blocked sprints and submit verified factory-only repairs."""
from datetime import datetime, timedelta, timezone
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

PROJECT_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}")
MODEL_PATH = re.compile(
    r"(?:factory/agents/[a-z][a-z0-9-]*\.md"
    r"|factory/orchestrator/(?:SoftwareFactory\.(?:Core|Cli|Tests))/[A-Za-z0-9_/.-]+\.cs)"
)
ERRORS = {
    "agent-response": r"(?i)JSON value could not be converted to SoftwareFactory\.Core\.|"
                      r"Agent response still does not match the required schema|invalid within a JSON string",
    "qa-preview": r"(?i)Cannot prepare temporary QA preview|"
                  r"QA preview requires an existing deployment service plan",
    "scope": r"(?i)Scope request denied:\s*Already within task scope",
}


def run(args, cwd=None, *, env=None, data=None, timeout=600):
    return subprocess.run(args, cwd=cwd, env=env, input=data, text=True,
                          capture_output=True, check=True, timeout=timeout).stdout


def blocked_sprints(root):
    for directory in sorted((root / "projects").iterdir()):
        if not PROJECT_ID.fullmatch(directory.name):
            continue
        try:
            state = json.loads((directory / ".factory/state.json").read_text(encoding="utf-8"))
        except FileNotFoundError:
            continue
        except (OSError, ValueError):
            print(f"Cannot read project state for {directory.name}", flush=True)
            continue
        if state.get("status") != "blocked" or state.get("activeSprintId") or state.get("autoResumePending"):
            continue
        sprints = state.get("sprints") or []
        if not sprints or sprints[-1].get("status") != "blocked":
            continue
        sprint = sprints[-1]
        for task in (state.get("plan") or {}).get("tasks", []):
            if task.get("id") not in (sprint.get("taskIds") or []) or task.get("status") != "failed":
                continue
            error = task.get("error") or ""
            category = next((name for name, pattern in ERRORS.items() if re.search(pattern, error)), None)
            if category:
                yield directory.name, sprint["id"], task["id"], task.get("attempts", 0), category


def read_settings(root):
    data = json.loads((root / "factory.json").read_text(encoding="utf-8-sig"))
    return {key.lower(): value for key, value in data.items()}


def model_flags(config):
    profiles = config.get("agentprofiles") or {}
    override = next((value for key, value in profiles.items() if key.lower() == "selffix"), {})
    profile = {key.lower(): value for key, value in override.items()}
    flags = []
    for key in ("provider", "model", "thinking"):
        value = profile.get(key)
        if value is None:
            value = config.get(key, "low" if key == "thinking" else None)
        if value:
            if not isinstance(value, str) or value.startswith("-") or any(c.isspace() for c in value):
                raise ValueError(f"Invalid Self Fix {key}")
            flags.extend([f"--{key}", value])
    return flags


def write_status(cache, enabled, phase, outcome=None, incident=None):
    now = datetime.now(timezone.utc)
    finished = phase == "waiting"
    project, sprint, task, _, category = incident or (None,) * 5
    status = {
        "phase": phase,
        "mode": "repair" if enabled else "monitor",
        "updatedAt": now.isoformat(),
        "checkedAt": now.isoformat() if finished else None,
        "nextCheckAt": (now + timedelta(minutes=1)).isoformat() if finished else None,
        "outcome": outcome,
        "project": project,
        "sprint": sprint,
        "task": task,
        "category": category,
    }
    temporary = cache / "status.tmp"
    temporary.write_text(json.dumps(status), encoding="utf-8")
    temporary.replace(cache / "status.json")


def repair(incident, root, candidate_path, report):
    project, sprint, task, _, category = incident
    repo = os.environ["SELF_FIX_REPO"]
    branch = os.environ.get("SELF_FIX_BRANCH", "main")
    verify = os.environ["SELF_FIX_VERIFY"]
    deploy = os.environ.get("SELF_FIX_DEPLOY")
    if not Path(verify).is_absolute() or not os.access(verify, os.X_OK):
        raise ValueError("Verification hook must be an absolute executable")
    git = ["git", "-c", "credential.interactive=never"]
    # Model gets a source snapshot and its model credentials, without Git's deployment credentials.
    pi_env = {key: value for key, value in os.environ.items()
              if key in {"HOME", "PATH", "LANG", "USER", "LOGNAME", "AZURE_API_KEY", "OPENAI_API_KEY",
                         "OPENROUTER_API_KEY", "ANTHROPIC_API_KEY"}}
    with tempfile.TemporaryDirectory(prefix="self-fix-") as temp:
        checkout, source = Path(temp) / "checkout", Path(temp) / "source"
        run(git + ["clone", "--depth", "1", "--branch", branch, "--", repo, str(checkout)])
        base = run(git + ["rev-parse", "HEAD"], checkout).strip()
        saved = candidate_path.exists()
        if saved:
            candidate = json.loads(candidate_path.read_text(encoding="utf-8"))
            if candidate["base"] != base:
                raise ValueError("The GitHub branch changed after verification")
            patch = candidate["patch"]
        else:
            source.mkdir()
            archive = Path(temp) / "source.tar"
            run(git + ["archive", "--format=tar", "-o", str(archive), base], checkout)
            run(["tar", "-xf", str(archive), "-C", str(source)])
            prompt = (
                "Diagnose a Software Factory bug in the checked out factory source. "
                f"Incident category: {category}. Known failure signature: {ERRORS[category]}. "
                "Return only a JSON object with a patch string containing a standard git unified diff, "
                "or a reason string if the factory bug cannot be verified from source. "
                "Modify only the factory orchestrator C# sources/tests or factory/agents markdown. "
                "Do not touch project source, deployment configuration, credentials or Git. "
                "Preserve tests, verification and permissions. Do not execute commands or change files."
            )
            output = run([os.environ.get("SELF_FIX_PI", "pi"), "--mode", "json", "--no-session",
                          "--no-extensions", "--no-mcp", "--no-skills", "--no-context-files",
                          "--tools", "read,grep,find,ls", *model_flags(read_settings(root)), "-p", prompt], source, env=pi_env, timeout=300)
            messages = [json.loads(line) for line in output.splitlines() if line.strip()]
            final = next(event["message"] for event in reversed(messages)
                         if event.get("type") == "message_end" and event.get("message", {}).get("role") == "assistant")
            response = json.loads("".join(part["text"] for part in final["content"] if part["type"] == "text"))
            patch = response.get("patch")
        if not patch:
            raise ValueError("Agent did not identify a factory repair")
        if len(patch) > 40000:
            raise ValueError("Repair exceeds 40 KB")
        run(git + ["apply", "--cached", "--check", "-"], checkout, data=patch)
        run(git + ["apply", "--cached", "-"], checkout, data=patch)
        changes = run(git + ["diff", "--cached", "--name-status", "-z", "--no-renames"], checkout).split("\0")[:-1]
        if not changes or len(changes) > 12 or len(changes) % 2:
            raise ValueError("Repair must change between one and six files")
        for kind, path in zip(changes[::2], changes[1::2]):
            if kind not in {"A", "M"} or not MODEL_PATH.fullmatch(path):
                raise ValueError("Repair tried to change a file outside the factory repair scope")
            stage = run(git + ["ls-files", "-s", "--", path], checkout)
            if not stage.startswith("100644 "):
                raise ValueError("Repair tried to change the file type")
        run(git + ["diff", "--cached", "--check"], checkout)
        run(git + ["checkout-index", "-a", "-f"], checkout)
        tree = run(git + ["write-tree"], checkout)
        report("verifying")
        run([verify, str(checkout), base], timeout=1200)
        if run(git + ["write-tree"], checkout) != tree or run(git + ["diff", "--name-only"], checkout).strip():
            raise ValueError("Verification altered tracked source")
        if not saved:
            temporary = candidate_path.with_suffix(".tmp")
            temporary.write_text(json.dumps({"base": base, "patch": patch}), encoding="utf-8")
            temporary.replace(candidate_path)
            print(f"Verified candidate for {project}/{sprint}/{task}", flush=True)
        if read_settings(root).get("selffixgithubsync") is not True:
            return "awaitingSync"
        if not deploy or not Path(deploy).is_absolute() or not os.access(deploy, os.X_OK):
            raise ValueError("Deployment hook must be an absolute executable")
        if incident not in blocked_sprints(root):
            return "superseded"
        report("publishing")
        candidate_path.with_suffix(".publish").touch()
        run(git + ["commit", "-m", f"Self Fix: {category}"], checkout)
        commit = run(git + ["rev-parse", "HEAD"], checkout).strip()
        # A regular push rejects concurrent, unrelated changes to the target branch.
        run(git + ["push", "origin", f"HEAD:refs/heads/{branch}"], checkout)
        candidate_path.unlink()
        print(f"Published {commit} for {project}/{sprint}/{task}", flush=True)
        report("deploying")
        run([deploy, str(checkout), base, commit, project, sprint, task], timeout=1200)
        print(f"Deployment and retry hook completed for {project}/{sprint}/{task}", flush=True)
        return "resumed"


def main():
    root = Path(os.environ["SELF_FIX_FACTORY_ROOT"])
    cache = Path(os.environ.get("STATE_DIRECTORY", "/var/lib/softwarefactory-self-fix"))
    cache.mkdir(parents=True, exist_ok=True)
    enabled = os.environ.get("SELF_FIX_ENABLED") == "1"
    with (cache / "lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        incident = None
        outcome = "noIssues"
        write_status(cache, enabled, "checking")
        try:
            for current in blocked_sprints(root):
                if incident is None:
                    incident = current
                    outcome = "detected"
                key = hashlib.sha256(json.dumps(current).encode()).hexdigest()
                receipt = cache / f"{'repair' if enabled else 'monitor'}-{key}"
                candidate = cache / f"candidate-{key}.json"
                if enabled and candidate.is_file():
                    incident = current
                    if read_settings(root).get("selffixgithubsync") is not True:
                        outcome = "awaitingSync"
                        continue
                    receipt = candidate.with_suffix(".publish")
                try:
                    receipt.touch(exist_ok=False)
                except FileExistsError:
                    continue
                print(f"{'Repair' if enabled else 'Observed'}: {' / '.join(map(str, current))}", flush=True)
                if enabled:
                    incident = current
                    write_status(cache, enabled, "repairing", incident=incident)
                    def report(phase):
                        write_status(cache, enabled, phase, incident=incident)

                    outcome = repair(incident, root, candidate, report)
                    break
        except Exception:
            outcome = "failed"
            raise
        finally:
            write_status(cache, enabled, "waiting", outcome, incident)


if __name__ == "__main__":
    try:
        main()
    except BlockingIOError:
        pass
    except (OSError, ValueError, KeyError, StopIteration, subprocess.SubprocessError) as error:
        # Child output can contain credentials. Report the stage without dumping it.
        print(f"Self Fix failed: {type(error).__name__} ({getattr(error, 'returncode', '')})", file=sys.stderr)
        sys.exit(1)
