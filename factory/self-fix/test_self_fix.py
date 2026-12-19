"""Regression tests. Uses synthetic incidents and never contacts Pi or a live project."""
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

SOURCE = Path(__file__).parent
if os.name == "nt":
    with patch.dict(sys.modules, {"fcntl": Mock(LOCK_EX=2, LOCK_NB=4)}):
        worker = runpy.run_path(str(SOURCE / "self-fix.py"))
else:
    worker = runpy.run_path(str(SOURCE / "self-fix.py"))
deploy = runpy.run_path(str(SOURCE / "deploy-local.py"))


class RepairTests(unittest.TestCase):
    def test_self_fix_skills_are_approved_for_the_role_and_hash_checked(self):
        flags = worker["self_fix_skill_flags"]
        self.assertEqual(flags(self.root), [])
        folder = self.root / ".agent-skills"
        document = b"---\nname: verify\ndescription: Check evidence\n---\nRead evidence."
        version = worker["hashlib"].sha256(document).hexdigest().upper()
        path = folder / "versions" / version / "verify" / "SKILL.md"
        path.parent.mkdir(parents=True)
        path.write_bytes(document)
        entry = dict(name="verify", roles=["selffix", "qa"], version=version, enabled=True)
        (folder / "catalog.json").write_text(json.dumps([dict(entry, roles=["developer"], name="dev"),
                                                        dict(entry, enabled=False, name="disabled"), entry]))
        self.assertEqual(flags(self.root), ["--skill", str(path.resolve())])
        path.write_text("changed")
        self.assertEqual(flags(self.root), [])

    def run_monitor(self, repair, model):
        main = worker["main"]
        with patch.dict(main.__globals__, repair=repair, run=model), patch.dict(os.environ,
                SELF_FIX_ENABLED="1", SELF_FIX_FACTORY_ROOT=str(self.root), STATE_DIRECTORY=str(self.cache)):
            main()

    def test_timeout_budget_is_per_phase_and_timer_resumes_the_saved_decision(self):
        def answer(data):
            return json.dumps({"type": "message_end", "message": {"role": "assistant", "content": [
                {"type": "text", "text": json.dumps(data)}]}})

        def repair(incident, root, candidate, report, decision):
            decision["base"] = "validated-base"
            diff, _, _ = worker["propose_repair"](root, root, incident, {}, report, decision)
            self.assertEqual(diff, "factory diff")
            return "verified"

        timeout = subprocess.TimeoutExpired("private-command", 480, output="private-output")
        model = Mock(side_effect=[timeout, timeout, answer({"diagnosis": "Saved diagnosis"}),
                                  timeout, answer({"owner": "factory", "plan": "Saved plan"}),
                                  timeout, answer({"patch": "factory diff", "summary": "done"})])
        for _ in range(4):
            self.run_monitor(repair, model)
            self.assertFalse(list(self.cache.glob("repair-mail-triage-*")))
            checkpoint, = self.cache.glob("model-retry-*.json")
            self.assertNotIn("private", checkpoint.read_text())
        self.run_monitor(repair, model)
        self.assertFalse(checkpoint.exists())
        self.assertEqual(model.call_count, 7)
        self.assertEqual(model.call_args_list[0].kwargs["timeout"], 480)
        self.assertEqual(model.call_args_list[1].kwargs["timeout"], 600)
        self.assertIn("Saved diagnosis", model.call_args.args[0][-1])
        self.assertIn("Saved plan", model.call_args.args[0][-1])
        self.assertEqual(next(self.cache.glob("repair-mail-triage-*")).read_text(), "verified")

    def test_repair_timeout_reduces_thinking_on_retries_without_changing_provider_or_replanning(self):
        (self.root / "factory.json").write_text(json.dumps({"agentProfiles": {
            "SelfFix": {"provider": "synthetic", "model": "test-model", "thinking": "max"}}}))
        state = json.loads(self.state.read_text())
        state["plan"]["tasks"][0]["error"] = (
            "QA preview service failed. Error: Cannot find module '/src/frontend/node_modules/vite/bin/vite.js' MODULE_NOT_FOUND")
        self.state.write_text(json.dumps(state))

        def repair(incident, root, candidate, report, decision):
            decision.setdefault("diagnosis", "No Vite")
            decision.setdefault("owner", "factory")
            decision.setdefault("plan", "Verify script")
            worker["propose_repair"](root, root, incident, {}, report, decision)
            return "verified"

        timeout = subprocess.TimeoutExpired("pi", 600)
        done = json.dumps({"type": "message_end", "message": {"role": "assistant", "content": [
            {"type": "text", "text": json.dumps({"patch": "test", "summary": "done"})}]}})
        model = Mock(side_effect=[timeout, timeout, done])
        for _ in range(3):
            self.run_monitor(repair, model)
        self.assertEqual(model.call_count, 3)
        for call, level in zip(model.call_args_list, ["max", "medium", "low"]):
            args = call.args[0]
            self.assertEqual(args[args.index("--thinking") + 1], level)
            self.assertEqual(args[args.index("--provider") + 1], "synthetic")
            self.assertEqual(args[args.index("--model") + 1], "test-model")
            self.assertIn("dependencyCheck", args[-1])
            self.assertIn("Step 3", args[-1])
            self.assertEqual("repairRetry" in args[-1], level != "max")
        self.assertFalse(list(self.cache.glob("model-retry-*.json")))
        for level in ("minimal", "off", "low"):
            flags = ["--thinking", level]
            self.assertEqual(worker["repair_flags"](flags, 2), flags)

    def test_repeated_model_timeout_stops_after_three_calls_for_one_phase(self):
        def repair(incident, root, candidate, report, decision):
            return worker["propose_repair"](root, root, incident, {}, report, decision)

        model = Mock(side_effect=subprocess.TimeoutExpired("private-command", 480))
        for _ in range(4):
            self.run_monitor(repair, model)
        self.assertEqual(model.call_count, 3)
        self.assertFalse(list(self.cache.glob("model-retry-*.json")))
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertEqual(len(history), 1)
        self.assertIn("diagnosing", history[0]["summary"])
        self.assertNotIn("private", str(history))

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.cache = self.root / "state"
        self.cache.mkdir()
        (self.root / "factory.json").write_text("{}")
        self.incident = ("project-a", "sprint-0002", "task-103", 5, "unclassified")
        state = self.root / "projects/project-a/.factory/state.json"
        state.parent.mkdir(parents=True)
        state.write_text(json.dumps({"status": "blocked",
            "sprints": [{"id": "sprint-0002", "status": "blocked", "taskIds": ["task-103"]}],
            "plan": {"tasks": [{"id": "task-103", "status": "failed", "attempts": 5,
                                "error": "Qa blocked: invalid test identifier. password=private-value"}]}}))
        self.state = state
        self.decision = {}
        self.phases = []

    def test_design_question_is_not_a_factory_incident(self):
        state = json.loads(self.state.read_text())
        state["design"] = {"requestId": "pending", "question": "Jakich kolorów użyć?"}
        self.state.write_text(json.dumps(state))
        self.assertEqual(list(worker["blocked_sprints"](self.root)), [])

    def test_usage_limit_skips_model_and_records_one_intervention(self):
        state = json.loads(self.state.read_text())
        state["plan"]["tasks"][0]["error"] = "Codex error: The usage limit has been reached"
        self.state.write_text(json.dumps(state))
        main = worker["main"]
        repair = Mock(side_effect=AssertionError("quota must not invoke repair"))
        with patch.dict(main.__globals__, repair=repair), patch.dict(main.__globals__["os"].environ,
                SELF_FIX_ENABLED="1", SELF_FIX_FACTORY_ROOT=str(self.root), STATE_DIRECTORY=str(self.cache)):
            main()
            main()
        repair.assert_not_called()
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertEqual(len(history), 1)
        self.assertIn("Limit użycia", history[0]["summary"])

    def propose(self, ask):
        fn = worker["propose_repair"]
        with patch.dict(fn.__globals__, ask_self_fix=ask):
            return fn(self.root, self.root, self.incident, {}, self.phases.append, self.decision)

    def test_application_finding_goes_to_architect_with_BA_without_patch(self):
        before = self.state.read_bytes()
        ask = Mock(side_effect=[{"diagnosis": "Client issue"}, {"owner": "project", "plan": "Check the form"},
                                {"assignment": "Confirm with BA and test the form", "patch": "untrusted"}])
        diff, _, assignment = self.propose(ask)
        self.assertIsNone(diff)
        self.assertEqual(self.phases, ["diagnosing", "planning", "forwarding"])
        self.assertIn("Architekta", assignment)
        self.assertIn("BA", assignment)
        self.assertIn("task-103", assignment)
        self.assertNotIn("untrusted", assignment)
        self.assertNotIn("private-value", str(ask.call_args_list))
        self.assertEqual(self.state.read_bytes(), before)
        self.assertEqual(self.decision["owner"], "project")

    def test_factory_retries_only_the_failed_prompt_on_the_same_base(self):
        ask = Mock(side_effect=[{"diagnosis": "host issue"}, {"owner": "factory", "plan": "Fix host"},
                                subprocess.TimeoutExpired("pi", 300), {"patch": "factory diff", "summary": "done"}])
        with self.assertRaises(subprocess.TimeoutExpired):
            self.propose(ask)
        self.decision["lastFailure"] = "timeout"
        self.assertEqual(self.propose(ask), ("factory diff", "done", None))
        self.assertEqual(self.phases, ["diagnosing", "planning", "repairing", "repairing"])
        self.assertEqual(ask.call_args.args[-1]["previousAttempt"], "timeout")
        self.assertEqual(ask.call_args.args[-1]["diagnosis"], "host issue")

    def test_planning_accepts_structured_steps_without_copying_unrelated_fields(self):
        steps = ["Porównaj wersje.", {"action": "Popraw kod. token=private-key", "patch": "private-patch"}]
        for plan in (steps, {"steps": steps, "verification": ["Powtórz test."], "private": "private-data"}):
            owner, text = worker["repair_plan"]({"owner": "project", "plan": plan})
            self.assertEqual(owner, "project")
            self.assertIn("Porównaj wersje. • Popraw kod.", text)
            self.assertNotIn("private", text)
            if isinstance(plan, dict):
                self.assertIn("Powtórz test.", text)

    def test_rejected_workspace_conflict_requires_architect_and_BA_on_the_same_task(self):
        state = json.loads(self.state.read_text())
        state["plan"]["tasks"][0]["error"] = (
            "Rework conflict: tests/backend/CrmTestHost.cs changed in the accepted project. "
            "Inspect the rejected workspace before retrying.")
        self.state.write_text(json.dumps(state))
        before = self.state.read_bytes()
        self.assertEqual(list(worker["blocked_sprints"](self.root)), [self.incident])
        for owner in ("operator", "factory", "project"):
            self.phases.clear()
            self.decision.clear()
            proposal = {"owner": owner} if owner == "operator" else {"owner": owner, "plan": {"steps": ["Nadpisz plik."]}}
            ask = Mock(side_effect=[{"diagnosis": "Konflikt CrmTestHost.cs"},
                                     {**proposal, "patch": "unsafe"},
                                     {"assignment": "Uzgodnij zakres testów z BA.", "patch": "unsafe"}])
            diff, summary, assignment = self.propose(ask)
            self.assertIsNone(diff)
            if owner == "operator":
                self.assertIn("Brakuje pola „plan”", summary)
            self.assertEqual(self.decision["owner"], "project")
            self.assertEqual(self.phases, ["diagnosing", "planning", "forwarding"])
            self.assertIn("Architekta", assignment)
            self.assertIn("decyzję BA", assignment)
            self.assertIn("task-103", assignment)
            self.assertIn("Zachowaj zaakceptowane poprawki i pracę z odrzuconej próby", assignment)
            self.assertNotIn("Nadpisz", assignment)
            self.assertNotIn("unsafe", assignment)
            self.assertEqual(self.state.read_bytes(), before)

    def test_interrupted_workspace_is_not_a_rejected_attempt(self):
        state = json.loads(self.state.read_text())
        state["plan"]["tasks"][0]["error"] = (
            "Rework conflict: src/app.cs changed in the accepted project. "
            "Inspect the interrupted workspace before retrying.")
        self.state.write_text(json.dumps(state))
        result = self.propose(Mock(side_effect=[{"diagnosis": "Interrupted"}, {"owner": "operator", "plan": "Inspect"}]))
        self.assertIsNone(result[2])
        self.assertEqual(self.decision["owner"], "operator")

    def test_schema_errors_reach_retries_and_history_without_raw_answers(self):
        ask = Mock(side_effect=[{"diagnosis": "Weryfikacja przerwana."},
                                {"owner": "private-owner", "plan": "private-plan"},
                                {"owner": "operator", "private": "private-data"},
                                {"owner": "operator", "plan": {"patch": "private-patch"}}])
        main = worker["main"]
        def fake_repair(incident, root, candidate, report, decision):
            return worker["propose_repair"](root, root, incident, {}, report, decision)
        with patch.object(os, "environ", {**os.environ, "SELF_FIX_ENABLED": "1",
                                         "SELF_FIX_FACTORY_ROOT": str(self.root), "STATE_DIRECTORY": str(self.cache)}), \
             patch.dict(main.__globals__, repair=fake_repair, ask_self_fix=ask), patch("time.sleep"):
            main()
        self.assertEqual(ask.call_count, 4)
        self.assertIn("nonempty JSON strings", ask.call_args_list[1].args[-2])
        self.assertIn("„owner”", ask.call_args_list[2].args[-1]["previousAttempt"])
        self.assertIn("Brakuje pola „plan”", ask.call_args_list[3].args[-1]["previousAttempt"])
        log = (self.cache / "history.json").read_text(encoding="utf-8")
        self.assertNotIn("private", log + str(ask.call_args_list))
        entry = json.loads(log)[0]
        self.assertIn("planning", entry["summary"])
        self.assertIn("Pole „plan”", entry["summary"])
        self.assertNotIn("owner", entry)
        self.assertEqual(entry["diagnosis"], "Weryfikacja przerwana.")

    def test_malformed_model_json_produces_a_fixed_diagnostic(self):
        ask = worker["ask_self_fix"]
        for answer in ("private-answer", '["private-answer"]'):
            event = {"type": "message_end", "message": {"role": "assistant", "content": [{"type": "text", "text": answer}]}}
            with patch.dict(ask.__globals__, run=Mock(return_value=json.dumps(event))):
                with self.assertRaises(worker["ResponseSchemaError"]) as failure:
                    ask(self.root, [], {}, "", {})
            detail = worker["failure_detail"](failure.exception, "planning")
            self.assertIn("JSON", detail)
            self.assertNotIn("private", detail)

    def test_only_one_complete_fenced_json_is_recovered(self):
        ask = worker["ask_self_fix"]
        reply = '```json\n{"summary":"ok"}\n```'
        for text in (reply, "comment " + reply, reply + reply):
            event = {"type": "message_end", "message": {"role": "assistant", "content": [{"type": "text", "text": text}]}}
            with patch.dict(ask.__globals__, run=Mock(return_value=json.dumps(event))):
                if text == reply:
                    self.assertEqual(ask(self.root, [], {}, "", {}), {"summary": "ok"})
                else:
                    with self.assertRaises(worker["ResponseSchemaError"]):
                        ask(self.root, [], {}, "", {})

    def test_git_rejection_switches_to_checked_exact_edits(self):
        if not __import__("shutil").which("git"):
            self.skipTest("Git required")
        repo = self.root / "seed"
        name = "factory/orchestrator/SoftwareFactory.Core/Preview.cs"
        file = repo / name
        file.parent.mkdir(parents=True)
        original = b"first\nold\nlast"
        file.write_bytes(original)
        for args in (["init", "-b", "main"], ["add", name], ["commit", "-m", "seed"]):
            subprocess.run(["git", "-c", "core.autocrlf=false", "-c", "user.name=Test", "-c", "user.email=t@example.test", *args],
                           cwd=repo, check=True, capture_output=True)
        fn = worker["repair"]
        self.decision.update(diagnosis="factory", owner="factory", plan="repair")
        settings = dict(os.environ, SELF_FIX_REPO=str(repo), SELF_FIX_BRANCH="main",
                        SELF_FIX_VERIFY=sys.executable, SELF_FIX_LOCAL="0")
        with patch.object(os, "environ", settings), \
             patch.dict(fn.__globals__, ask_self_fix=Mock(return_value={"patch": "broken", "summary": "test"})):
            with self.assertRaises(subprocess.CalledProcessError):
                fn(self.incident, self.root, self.cache / "candidate.json", self.phases.append, self.decision)
        self.assertTrue(self.decision["useExactEdits"])
        self.assertNotIn("verifying", self.phases)
        ask = Mock(return_value={"edits": [{"path": name, "before": "old", "after": "new"},
                                           {"path": name, "before": "last", "after": "end"}], "summary": "done"})
        with patch.dict(fn.__globals__, ask_self_fix=ask):
            diff, _, _ = worker["propose_repair"](self.root, repo, self.incident, {}, self.phases.append, self.decision)
        self.assertIn("edits array", ask.call_args.args[-2])
        self.assertEqual(original, file.read_bytes())
        subprocess.run(["git", "apply", "--cached", "--check", "-"], cwd=repo, input=diff.encode(), check=True)
        self.assertIn("+new", diff)
        self.assertIn("+end", diff)
        error = subprocess.CalledProcessError(128, ["git"], stderr="error: corrupt patch at line 42\nprivate")
        detail = worker["failure_detail"](error, "repairing")
        self.assertIn("42", detail)
        self.assertNotIn("private", detail)

    def test_exact_edits_reject_ambiguous_stale_overlapping_and_out_of_scope_changes(self):
        path = "factory/orchestrator/SoftwareFactory.Tests/Preview.cs"
        file = self.root / path
        file.parent.mkdir(parents=True)
        file.write_bytes(b"first line\nlast line\n")
        edit = {"path": path, "before": "first line", "after": "new"}
        for edits in ([dict(edit, before="line")], [dict(edit, before="missing")],
                      [edit, dict(edit, before="first")], [dict(edit, path="factory/projects/project-a/a.cs")],
                      [dict(edit, path=path.replace("Preview", "../SoftwareFactory.Tests/Preview"))]):
            with self.assertRaises(worker["ResponseSchemaError"]):
                worker["patch_from_edits"](self.root, edits)
        self.assertEqual(file.read_bytes(), b"first line\nlast line\n")

    def test_provider_filter_never_requests_a_patch_or_handoff(self):
        self.incident = (*self.incident[:-1], "provider-filter")
        result = self.propose(Mock(side_effect=[{"diagnosis": "provider"}, {"owner": "factory", "plan": "inspect"}]))
        self.assertIsNone(result[0])
        self.assertIsNone(result[2])
        self.assertEqual(self.decision["owner"], "provider")

    def test_error_history_is_actionable_without_raw_output(self):
        failure = subprocess.CalledProcessError(1, ["private-command"],
            stderr="error NU1900: Read-only file system : '/private/path' password=private-value")
        detail = worker["failure_detail"](failure, "deploying")
        self.assertIn("NU1900", detail)
        self.assertNotIn("private", detail)
        worker["record_intervention"](self.root, self.cache, self.incident, "failed", detail,
            decision={"diagnosis": "cause", "plan": "repair", "owner": "factory", "lastFailure": "private-trace"})
        log = (self.cache / "history.json").read_text(encoding="utf-8")
        self.assertNotIn("private", log)
        entry = json.loads(log)[0]
        self.assertEqual((entry["diagnosis"], entry["plan"], entry["owner"]), ("cause", "repair", "factory"))

    def test_deploy_uses_writable_nuget_http_cache_without_disabling_audit(self):
        fn = deploy["build_cli"]
        with patch.object(subprocess, "check_output", return_value="bundle/cli.dll\n") as call:
            self.assertEqual(fn(self.root, self.cache), Path("bundle/cli.dll"))
        env = call.call_args.kwargs["env"]
        path = Path(env["NUGET_HTTP_CACHE_PATH"])
        self.assertEqual(path.parent, self.cache)
        self.assertTrue(path.is_dir())
        self.assertEqual(env.get("NuGetAudit"), os.environ.get("NuGetAudit"))

    def test_unsafe_factory_diff_never_reaches_a_deployer(self):
        if not __import__("shutil").which("git"):
            self.skipTest("Git required")
        repo = self.root / "seed"
        repo.mkdir()
        def git(*args):
            subprocess.run(["git", "-c", "user.name=Test", "-c", "user.email=t@example.test", *args],
                           cwd=repo, check=True, capture_output=True)
        git("init", "-b", "main")
        (repo / "file").write_text("example")
        git("add", "file")
        git("commit", "-m", "seed")
        diff = ("diff --git a/factory/projects/project-a/file b/factory/projects/project-a/file\n"
                "new file mode 100644\n--- /dev/null\n+++ b/factory/projects/project-a/file\n@@ -0,0 +1 @@\n+data\n")
        fn = worker["repair"]
        with patch.dict(os.environ, {"SELF_FIX_REPO": str(repo), "SELF_FIX_BRANCH": "main",
                                     "SELF_FIX_VERIFY": sys.executable, "SELF_FIX_LOCAL": "0"}), \
             patch.dict(fn.__globals__, propose_repair=Mock(return_value=(diff, "x", None))):
            with self.assertRaisesRegex(ValueError, "outside the factory"):
                fn(self.incident, self.root, self.cache / "candidate.json", self.phases.append)
        self.assertNotIn("deploying", self.phases)
        self.assertFalse((self.root / "projects/project-a/file").exists())


if __name__ == "__main__":
    unittest.main()
