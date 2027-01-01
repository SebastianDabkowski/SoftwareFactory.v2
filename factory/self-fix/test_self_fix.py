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
        # Restoring os.environ in place drops empty Git configuration values on Windows.
        settings = dict(os.environ, SELF_FIX_ENABLED="1", SELF_FIX_FACTORY_ROOT=str(self.root),
                        STATE_DIRECTORY=str(self.cache))
        with patch.dict(main.__globals__, repair=repair, run=model), patch.object(os, "environ", settings):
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

    def prepare_specialists(self):
        definitions = self.root / "factory" / "agents"
        definitions.mkdir(parents=True)
        for role in ("devops", "factorydeveloper"):
            (definitions / f"{role}.md").write_bytes((SOURCE.parent / "agents" / f"{role}.md").read_bytes())
        (self.root / "factory.json").write_text(json.dumps({"agentProfiles": {
            "SelfFix": {"model": "triage-model"}, "devOps": {"model": "ops-model"},
            "FactoryDeveloper": {"model": "factory-model"}}}))
        self.decision.update(owner="factory", diagnosis="Missing step", plan="Check the contract")
        name = "factory/orchestrator/SoftwareFactory.Core/Preview.cs"
        path = self.root / name
        path.parent.mkdir(parents=True)
        path.write_text("before\n")
        return {"summary": "New check", "edits": [{"path": name, "before": "before", "after": "after"}]}

    def test_self_fix_refusal_routes_preview_to_devops_then_factory_developer(self):
        edits = self.prepare_specialists()
        ask = Mock(side_effect=[{"reason": "HTTPS preview lacks isolated SMTP. token=private-key"},
                                {"owner": "factory", "plan": "Verify isolated listeners."}, edits])
        diff, summary, assignment = self.propose(ask)
        self.assertIn("+after", diff)
        self.assertIsNone(assignment)
        self.assertEqual(summary, "New check")
        self.assertEqual(self.phases, ["repairing", "devops", "factorydeveloper"])
        self.assertEqual(self.decision["agent"], "factorydeveloper")
        self.assertEqual([c.args[1] for c in ask.call_args_list], [
            ["--model", name, "--thinking", "low"] for name in ("triage-model", "ops-model", "factory-model")])
        self.assertIn("# DevOps", ask.call_args_list[1].args[3])
        self.assertIn("# Factory Developer", ask.call_args_list[2].args[3])
        self.assertEqual(ask.call_args.args[4]["devOpsPlan"], "Verify isolated listeners.")
        self.assertNotIn("private-", str(ask.call_args_list))
        self.assertEqual((self.root / edits["edits"][0]["path"]).read_text(), "before\n")

    def test_non_environment_repair_skips_devops_and_rejects_application_edit(self):
        edits = self.prepare_specialists()
        edits["edits"][0]["path"] = "factory/projects/project-a/src/App.cs"
        ask = Mock(side_effect=[{"reason": "Unclear validator rule"}, edits])
        with self.assertRaises(worker["ResponseSchemaError"]):
            self.propose(ask)
        self.assertEqual(self.phases, ["repairing", "factorydeveloper"])

    def test_devops_project_handoff_requires_architect_and_ba(self):
        self.prepare_specialists()
        ask = Mock(side_effect=[{"reason": "Missing isolated test"}, {"owner": "project", "plan": "Test fixture"}])
        diff, _, assignment = self.propose(ask)
        self.assertIsNone(diff)
        self.assertIn("BA", assignment)
        self.assertIn("task-103", assignment)
        self.assertIn("Test fixture", assignment)
        self.assertEqual(self.phases, ["repairing", "devops"])

    def test_missing_operator_prerequisite_stops_at_devops_and_keeps_history(self):
        self.prepare_specialists()
        ask = Mock(side_effect=[{"reason": "Missing sandbox"}, {"owner": "operator", "plan": "Provide sandbox"}])
        diff, summary, assignment = self.propose(ask)
        self.assertIsNone(diff)
        self.assertIsNone(assignment)
        self.assertEqual(self.phases, ["repairing", "devops"])
        worker["record_history"](self.cache, self.incident, "noChange", summary, decision=self.decision)
        entry = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))[0]
        self.assertEqual((entry["agent"], entry["owner"]), ("devops", "operator"))
        for phase in ("devops", "waiting"):
            worker["write_status"](self.cache, True, phase, incident=self.incident, agent="devops")
            status = json.loads((self.cache / "status.json").read_text())
            self.assertEqual(status.get("agent"), "devops" if phase == "devops" else None)

    def blocked_technical_review(self):
        state = json.loads(self.state.read_text())
        task = state["plan"]["tasks"][0]
        name = "attempt-05-" + "a" * 32
        task.update(failureKind="developerBlocked", reworkWorkspace=name,
                    comments=[dict(author="architect", kind="reviewDecision", attempt=4),
                              dict(author="developer", kind="blocked", attempt=5, body="private-comment")],
                    error=("Developer blocked: Local verification passed: 491 backend and 222 end-to-end tests. "
                           "The original runtime configuration and cause of the missing key remain unknown. "
                           "The required actual 200% browser zoom and screen-reader announcement checks remain "
                           "unperformed; no screen reader is available locally. Independent QA remains pending."))
        self.state.write_text(json.dumps(state))
        workspace = self.root / "workspaces" / self.incident[0] / task["id"] / name
        workspace.mkdir(parents=True)
        workspace.with_suffix(".baseline.json").write_text('{"src/App.cs":"baseline"}')
        return state

    def test_no_change_technical_review_is_single_limited_request_and_observed_separately(self):
        self.blocked_technical_review()
        before = self.state.read_bytes()
        key = worker["hashlib"].sha256(json.dumps(self.incident).encode()).hexdigest()
        request = self.cache / "resume" / (worker["resume_identity"](self.incident) + "-feedback.json")
        model = Mock(side_effect=[dict(diagnosis="private-diagnosis"), dict(owner="operator", plan="private-plan")])

        def acknowledge(_):
            payload = json.loads(request.read_text(encoding="utf-8"))
            self.assertEqual(payload["attempts"], 5)
            self.assertNotIn("revision", payload)
            feedback = payload["feedback"]
            self.assertTrue(feedback.startswith("SELF FIX TECHNICAL REVIEW\n"))
            self.assertLessEqual(len(feedback), 1600)
            for term in ("Architekcie", "wznowieniu", "task-103", "biznesowych", "BA",
                         "QA", "Reviewera", "factory-a11y --help", "czytnik"):
                self.assertIn(term, feedback)
            self.assertNotIn("private", feedback)
            request.replace(request.with_suffix(".pending"))
            request.with_suffix(".done").write_text("queued")

        settings = dict(os.environ, SELF_FIX_REPO="synthetic", SELF_FIX_VERIFY=sys.executable, SELF_FIX_LOCAL="0")
        repair = Mock(wraps=worker["repair"])
        with patch.object(os, "environ", settings), patch.dict(worker["main"].__globals__, ask_self_fix=model), \
                patch.object(worker["time"], "sleep", side_effect=acknowledge):
            for _ in range(2):
                self.run_monitor(repair, Mock(return_value="base"))
        repair.assert_called_once()
        self.assertEqual(model.call_count, 2)
        self.assertEqual(self.state.read_bytes(), before)
        self.assertEqual((self.cache / f"repair-mail-triage-{key}").read_text(), "handedOff")
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertEqual([(h["outcome"], h["owner"]) for h in history], [("handedOff", "project")])
        self.assertNotIn("private", str(history))
        self.assertEqual(worker["reported_resume"](self.cache, self.incident, "handedOff"), "handedOff")

    def test_legacy_operator_must_opt_in_this_attempt_without_another_model_or_code_checkout(self):
        self.blocked_technical_review()
        key = worker["hashlib"].sha256(json.dumps(self.incident).encode()).hexdigest()
        original = self.cache / f"repair-mail-triage-{key}"
        original.write_text("noChange")
        worker["record_history"](self.cache, self.incident, "noChange", "Previous refusal",
                                 decision=dict(owner="operator"))
        request = self.cache / f"escalate-{key}.json"
        feedback = self.cache / "resume" / (worker["resume_identity"](self.incident) + "-feedback.json")
        repair = Mock(wraps=worker["repair"])
        command = Mock(side_effect=AssertionError("Legacy handoffs cannot invoke git or Pi"))
        self.run_monitor(repair, command)
        request.write_text(json.dumps(dict(incident=self.incident)))
        self.run_monitor(repair, command)
        request.write_text(json.dumps(dict(action="architect", incident=[*self.incident[:3], 4, self.incident[-1]])))
        self.run_monitor(repair, command)
        repair.assert_not_called()

        def acknowledge(_):
            self.assertIn("TECHNICAL REVIEW", json.loads(feedback.read_text(encoding="utf-8"))["feedback"])
            feedback.with_suffix(".done").write_text("already-forwarded")

        request.write_text(json.dumps(dict(action="architect", incident=self.incident)))
        settings = dict(os.environ, SELF_FIX_REPO="synthetic", SELF_FIX_VERIFY=sys.executable, SELF_FIX_LOCAL="1")
        with patch.object(os, "environ", settings), patch.object(worker["time"], "sleep", side_effect=acknowledge):
            self.run_monitor(repair, command)
            self.run_monitor(repair, command)
        command.assert_not_called()
        repair.assert_called_once()
        self.assertEqual(original.read_text(), "noChange")
        self.assertEqual((self.cache / f"specialist-{key}").read_text(), "alreadyForwarded")

    def test_technical_review_excludes_unsafe_unverified_and_already_escalated_attempts(self):
        state = self.blocked_technical_review()
        task = state["plan"]["tasks"][0]

        def eligible(incident=self.incident, **decision):
            self.state.write_text(json.dumps(state))
            return worker["technical_review"](self.root, incident, {"owner": "operator", **decision})

        self.assertTrue(eligible())
        self.assertTrue(eligible(owner="factory"))
        self.assertFalse(eligible(owner="provider"))
        self.assertFalse(eligible(declined="Already declined"))
        for category in ("usage-limit", "provider-filter", "scope", "deployment", "agent-response"):
            self.assertFalse(eligible((*self.incident[:-1], category)))
        for reason in ("credentials missing", "requires real payment", "API key required", "local tests failed",
                       "provider outage", "needs operator approval", "business decision", "password=secret",
                       "live services", "isolation unconfirmed", "production data"):
            with self.subTest(reason=reason), patch.dict(task, error=task["error"] + " " + reason):
                self.assertFalse(eligible())
        for author, kind, attempt in (("selfFix", "changesRequested", 1), ("architect", "blocked", 5),
                                       ("reviewer", "changesRequested", 5), ("ba", "blocked", 5)):
            previous = task["comments"] + [dict(author=author, kind=kind, attempt=attempt)]
            with self.subTest(author=author), patch.dict(task, comments=previous):
                self.assertFalse(eligible())
        for field in (dict(comments=[]), dict(attempts=6), dict(status="done"), dict(failureKind="quality"),
                      dict(reworkWorkspace=".."), dict(reworkWorkspace="attempt-04-" + "a" * 32)):
            with self.subTest(field=field), patch.dict(task, field):
                self.assertFalse(eligible())
        with patch.dict(task, error="Qa blocked: browser unavailable on isolation host", failureKind="infrastructure",
                        comments=[dict(author="qa", kind="blocked", attempt=5)]):
            self.assertTrue(eligible())
        with patch.dict(state, autoResumePending=True):
            self.assertFalse(eligible())
        with patch.dict(state["sprints"][-1], taskIds=["task-001"]):
            self.assertFalse(eligible())
        directory = self.root / "workspaces" / self.incident[0] / task["id"]
        second = directory / ("attempt-05-" + "b" * 32)
        second.mkdir()
        second.with_suffix(".baseline.json").write_text("{}")
        self.assertFalse(eligible())
        (directory / (task["reworkWorkspace"] + ".baseline.json")).unlink()
        self.assertFalse(eligible())

    def blocked_browser_harness(self):
        state = json.loads(self.state.read_text())
        state["deployment"] = {"plan": {"postgres": {"connectionStringEnv": "ConnectionStrings__PrivateDb"}}}
        task = state["plan"]["tasks"][0]
        task.update(failureKind="developerBlocked", reworkWorkspace="attempt-5", ownedPaths=["tests/browser"],
                    comments=[dict(author="reviewer", kind="changesRequested", attempt=4),
                              dict(author="frontendDeveloper", kind="blocked", attempt=5, body="private-comment")],
                    error=("FrontendDeveloper blocked: Added a stop in tests/browser/playwright.preview.config.ts: "
                           "hosted writes cannot run without a verifiable binding to the disposable database and "
                           "non-delivering sinks. Missing isolation guard. Local verification passed. "
                           "No hosted writes were attempted. SMTP sink receipt unconfirmed. "
                           "Host verification and independent QA remain required. token=private-key"))
        self.state.write_text(json.dumps(state))
        return state

    def test_preview_binding_gap_routes_only_a_technical_assignment_without_model_or_patch(self):
        state = self.blocked_browser_harness()
        ask = Mock(side_effect=AssertionError("Do not forward project data to a specialist"))
        for role, author in (("FrontendDeveloper", "frontendDeveloper"), ("Developer", "developer")):
            task = state["plan"]["tasks"][0]
            task["error"] = task["error"].replace("FrontendDeveloper", role)
            if role == "Developer":
                task["error"] = task["error"].replace("Local verification", "Local checks").replace("SMTP", "inFakt")
            task["comments"][-1]["author"] = author
            self.state.write_text(json.dumps(state))
            self.decision.clear()
            diff, summary, feedback = self.propose(ask)
            self.assertIsNone(diff)
            self.assertEqual(self.decision["owner"], "project")
            for term in ("Architekta", "task-103", "wznowieniu", "tests/browser", "zleć deweloperowi", "Dev", "PostgreSQL",
                         "SMTP", "inFakt", "zatrzymaj zapisy", "QA", "Reviewera"):
                self.assertIn(term, feedback)
            self.assertLessEqual(len(feedback), 1600)
            self.assertNotIn("private", str((summary, feedback, self.decision)).lower())
            self.assertEqual(json.loads(self.state.read_text()), state)
        ask.assert_not_called()

    def test_preview_binding_review_requires_the_managed_browser_attempt_and_no_other_blocker(self):
        state = self.blocked_browser_harness()
        task = state["plan"]["tasks"][0]
        deployment = state["deployment"]
        eligible = worker["preview_binding_review"]
        self.assertFalse(eligible(self.incident, task, {}))
        self.assertFalse(eligible((*self.incident[:-1], "provider-filter"), task, deployment))
        for change in (dict(failureKind="infrastructure"), dict(reworkWorkspace=None), dict(attempts=6),
                       dict(ownedPaths=["tests/browser-other"]), dict(comments=[]),
                       dict(comments=[dict(author="frontendDeveloper", kind="blocked", attempt=4)]),
                       dict(error=task["error"].replace("FrontendDeveloper", "Qa")),
                       dict(error=task["error"].replace("passed", "failed")),
                       dict(error=task["error"].replace("disposable database", "database")),
                       dict(error=task["error"] + " Missing provider credentials.")):
            with self.subTest(change=change):
                self.assertFalse(eligible(self.incident, {**task, **change}, deployment))
        for author, kind in (("qa", "changesRequested"), ("reviewer", "changesRequested"),
                             ("architect", "blocked"), ("ba", "blocked"), ("selfFix", "changesRequested")):
            comments = task["comments"] + [dict(author=author, kind=kind, attempt=5)]
            self.assertFalse(eligible(self.incident, dict(task, comments=comments), deployment))

    def test_preview_binding_review_keeps_operator_receipt_and_respects_panel_retry_limit(self):
        self.blocked_browser_harness()
        key = worker["hashlib"].sha256(json.dumps(self.incident).encode()).hexdigest()
        receipt = self.cache / ("repair-mail-triage-" + key)
        receipt.write_text("noChange")
        worker["record_history"](self.cache, self.incident, "noChange", "Previous refusal",
                                 decision=dict(agent="devops", owner="operator"))
        repair = Mock()
        self.run_monitor(repair, Mock())
        repair.assert_not_called()
        self.assertEqual(receipt.read_text(), "noChange")

        # A fresh incident may request a handoff. The panel remains authoritative across attempts.
        state = json.loads(self.state.read_text())
        task = state["plan"]["tasks"][0]
        task.update(attempts=6, reworkWorkspace="attempt-6")
        task["comments"][-1]["attempt"] = 6
        self.state.write_text(json.dumps(state))
        fresh, = worker["blocked_sprints"](self.root)
        request = self.cache / "resume" / (worker["resume_identity"](fresh) + "-feedback.json")
        def acknowledge(_):
            payload = json.loads(request.read_text(encoding="utf-8"))
            self.assertEqual(payload["attempts"], 6)
            self.assertIn("tests/browser", payload["feedback"])
            request.with_suffix(".done").write_text("already-forwarded")
        repair = Mock(wraps=worker["repair"])
        settings = dict(os.environ, SELF_FIX_REPO="synthetic", SELF_FIX_VERIFY=sys.executable, SELF_FIX_LOCAL="0")
        with patch.object(os, "environ", settings), \
                patch.object(worker["time"], "sleep", side_effect=acknowledge):
            for _ in range(2):
                self.run_monitor(repair, Mock(return_value="base"))
        repair.assert_called_once()
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertEqual([row["outcome"] for row in history], ["alreadyForwarded", "noChange"])
        self.assertNotIn("private-key", str(history))

    def test_specialist_timeout_preserves_handoff_instead_of_repeating_diagnosis(self):
        edits = self.prepare_specialists()
        ask = Mock(side_effect=[{"reason": "Isolated email"}, {"owner": "factory", "plan": "Check the port"},
                                worker["ModelTimeout"]("pi", 480), edits])
        with self.assertRaises(worker["ModelTimeout"]):
            self.propose(ask)
        file = self.cache / "checkpoint.json"
        worker["save_model_retry"](file, self.decision, {"factorydeveloper": 1})
        self.decision = json.loads(file.read_text())["decision"]
        self.assertIn("+after", self.propose(ask)[0])
        self.assertEqual(self.phases, ["repairing", "devops", "factorydeveloper", "factorydeveloper"])

    def test_specialists_use_only_their_assigned_skills(self):
        folder = self.root / ".agent-skills"
        content = b"---\nname: operations\ndescription: Check evidence\n---\nRead evidence."
        version = worker["hashlib"].sha256(content).hexdigest().upper()
        path = folder / "versions" / version / "operations" / "SKILL.md"
        path.parent.mkdir(parents=True)
        path.write_bytes(content)
        (folder / "catalog.json").write_text(json.dumps([
            dict(name="operations", roles=["devops"], version=version, enabled=True)]))
        flags = worker["self_fix_skill_flags"]
        self.assertEqual(flags(self.root, "devops"), ["--skill", str(path.resolve())])
        self.assertEqual(flags(self.root, "factorydeveloper"), [])
        self.assertEqual(flags(self.root), [])

    def test_legacy_no_change_requires_exact_request_and_only_escalates_once(self):
        edits = self.prepare_specialists()
        key = worker["hashlib"].sha256(json.dumps(self.incident).encode()).hexdigest()
        original = self.cache / ("repair-mail-triage-" + key)
        original.write_text("noChange")
        worker["record_history"](self.cache, self.incident, "noChange", "No HTTPS preview proof",
                                 decision=self.decision)
        calls = []
        def repair(incident, root, candidate, report, decision):
            calls.append(incident)
            self.decision = decision
            ask = Mock(side_effect=[{"owner": "factory", "plan": "Fix host"}, edits])
            self.assertIn("+after", self.propose(ask)[0])
            self.assertEqual(self.phases, ["devops", "factorydeveloper"])
            self.assertEqual(ask.call_args.args[4]["operatorObservation"], "Reported evidence")
            return "verified"
        request = self.cache / ("escalate-" + key + ".json")
        self.run_monitor(repair, Mock())
        request.write_text(json.dumps({"incident": [*self.incident[:3], 1, self.incident[-1]]}))
        self.run_monitor(repair, Mock())
        self.assertEqual(calls, [])
        request.write_text(json.dumps({"incident": self.incident, "context": "Reported evidence"}))
        self.run_monitor(repair, Mock())
        self.run_monitor(repair, Mock())
        self.assertEqual(calls, [self.incident])
        self.assertEqual(original.read_text(), "noChange")
        self.assertEqual((self.cache / ("specialist-" + key)).read_text(), "verified")

    def test_queue_receipt_does_not_confirm_start_or_rerun_after_interruption(self):
        repair = Mock()
        directory = self.cache / "resume"
        directory.mkdir()
        receipt = directory / (worker["resume_identity"](self.incident) + ".done")
        receipt.write_text("queued")
        self.assertEqual(worker["await_resume"](receipt, Mock()), "retryQueued")
        self.assertEqual(worker["await_resume"](receipt, Mock(), handoff=True), "handedOff")
        receipt.write_text("interrupted")
        self.assertEqual(worker["await_resume"](receipt, Mock()), "resumeInterrupted")
        key = worker["hashlib"].sha256(json.dumps(self.incident).encode()).hexdigest()
        marker = self.cache / ("repair-mail-triage-" + key)
        marker.write_text("resumed")
        self.run_monitor(repair, Mock())
        self.assertFalse((self.cache / "history.json").exists())
        marker.write_text("retryQueued")
        data = dict(zip(("project", "sprint", "task", "attempts"), self.incident))
        receipt.with_suffix(".result").write_text(json.dumps(dict(data, outcome="resumeInterrupted")))
        self.run_monitor(repair, Mock())
        self.run_monitor(repair, Mock())
        self.assertEqual(worker["reported_resume"](self.cache, self.incident, "retryQueued"), "resumeInterrupted")
        self.assertEqual(marker.read_text(), "retryQueued")
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertEqual([h["outcome"] for h in history], ["resumeInterrupted"])
        repair.assert_not_called()

    def test_new_sprint_is_reported_once_even_when_no_longer_blocked(self):
        repair = Mock()
        self.state.write_text(json.dumps(dict(status="running")))
        directory = self.cache / "resume"
        directory.mkdir()
        result = directory / (worker["resume_identity"](self.incident) + "-feedback.result")
        data = dict(zip(("project", "sprint", "task", "attempts"), self.incident))
        result.write_text(json.dumps(dict(data, outcome="sprintStarted", startedSprint="sprint-0003")))
        self.run_monitor(repair, Mock())
        self.run_monitor(repair, Mock())
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertEqual([h["outcome"] for h in history], ["sprintStarted"])
        self.assertIn("sprint-0003", history[0]["summary"])
        repair.assert_not_called()

    def test_declined_devops_handoff_gets_one_host_only_review_without_repeating_feedback(self):
        self.prepare_specialists()
        key = worker["hashlib"].sha256(json.dumps(self.incident).encode()).hexdigest()
        (self.cache / ("repair-mail-triage-" + key)).write_text("noChange")
        (self.cache / ("specialist-" + key)).write_text("handedOff")
        worker["record_history"](self.cache, self.incident, "handedOff", "Preview assignment",
                                 decision=dict(agent="devops", owner="project", plan="Check preview"))
        state = json.loads(self.state.read_text())
        comments = state["plan"]["tasks"][0]["comments"] = [
            dict(id="self-fix-sprint-0002-5", author="selfFix", kind="changesRequested", attempt=5),
            dict(id="task-103-self-fix-sprint-0002-5-architecture-Ba-blocked", author="ba", kind="blocked",
                 attempt=4, body="No product change. token=private-value")]
        calls = []
        def repair(incident, root, candidate, report, decision):
            calls.append(incident)
            self.decision = decision
            ask = Mock(return_value={"owner": "project", "plan": "Cannot establish isolation"})
            diff, _, feedback = self.propose(ask)
            self.assertIsNone(diff)
            self.assertIsNone(feedback)
            self.assertEqual(self.phases, ["factorydeveloper"])
            self.assertIn("No product change", ask.call_args.args[4]["projectDecision"])
            self.assertNotIn("private-value", str(ask.call_args))
            return "noChange"
        self.state.write_text(json.dumps(state))
        self.run_monitor(repair, Mock())
        self.assertEqual(calls, [])
        comments[-1]["attempt"] = 5
        self.state.write_text(json.dumps(state))
        self.run_monitor(repair, Mock())
        self.assertEqual(calls, [], "A business refusal cannot authorize a technical escalation")
        comments[-1].update(author="architect", id="task-103-self-fix-sprint-0002-5-architecture-Architect-blocked",
                            body="No product change. Cannot establish preview isolation. token=private-value")
        self.state.write_text(json.dumps(state))
        directory = self.cache / "resume"
        directory.mkdir()
        pending = directory / (worker["resume_identity"](self.incident) + "-feedback.pending")
        pending.touch()
        self.run_monitor(repair, Mock())
        self.assertEqual(calls, [], "The retry is still running")
        data = dict(zip(("project", "sprint", "task", "attempts"), self.incident))
        pending.unlink()
        pending.with_suffix(".result").write_text(json.dumps(dict(data, outcome="resumeBlocked")))
        self.run_monitor(repair, Mock())
        self.run_monitor(repair, Mock())
        self.assertEqual(calls, [self.incident])
        self.assertEqual((self.cache / ("factory-review-" + key)).read_text(), "noChange")

    def test_declined_review_handoff_is_bound_to_matching_assignment_and_attempt(self):
        worker["record_history"](self.cache, self.incident, "handedOff", "Repair the runner",
                                 decision=dict(agent="devops", owner="project", plan="Check the preview"))
        state = json.loads(self.state.read_text())
        comments = state["plan"]["tasks"][0]["comments"] = [
            dict(author="selfFix", kind="changesRequested", attempt=5),
            dict(author="architect", kind="blocked", attempt=5, body="Preview unavailable.")]
        def declined():
            self.state.write_text(json.dumps(state))
            return worker["declined_handoff"](self.root, self.cache, self.incident)
        for prefix in ("review-", "isolated-repair-", "rework-"):
            assignment = f"self-fix-{prefix}sprint-0002-5"
            comments[0]["id"] = assignment
            comments[1]["id"] = "task-103-self-fix-sprint-0002-5-architecture-Architect-blocked"
            self.assertIsNone(declined())
            comments[1]["id"] = f"task-103-{assignment}-architecture-Architect-blocked"
            self.assertEqual(declined()["agent"], "factorydeveloper")
        for invalid in ("self-fix-review-sprint-0001-5", "self-fix-review-sprint-0002-4", "self-fix-other-sprint-0002-5"):
            comments[0]["id"] = invalid
            comments[1]["id"] = f"task-103-{invalid}-architecture-Architect-blocked"
            self.assertIsNone(declined())

    def test_application_finding_goes_to_architect_with_BA_without_patch(self):
        before = self.state.read_bytes()
        ask = Mock(side_effect=[{"diagnosis": "Client issue"}, {"owner": "project", "plan": "Check the form"},
                                {"assignment": "Confirm with BA and test the form", "patch": "untrusted"}])
        diff, _, assignment = self.propose(ask)
        self.assertIsNone(diff)
        self.assertEqual(self.phases, ["diagnosing", "planning", "forwarding"])
        self.assertIn("Architekta", assignment)
        self.assertIn("BA", assignment)
        self.assertIn("Tylko w sprawach biznesowych", assignment)
        self.assertIn("wznowieniu", assignment)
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
            with self.assertRaisesRegex(worker["ResponseSchemaError"], "poza zakresem naprawy fabryki"):
                fn(self.incident, self.root, self.cache / "candidate.json", self.phases.append)
        self.assertNotIn("deploying", self.phases)
        self.assertFalse((self.root / "projects/project-a/file").exists())

    def test_exact_edits_distinguish_missing_linked_stale_and_too_many_files(self):
        edits = []
        for i in range(19):
            name = f"factory/orchestrator/SoftwareFactory.Tests/Test{i}.cs"
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"old\n")
            edits.append(dict(path=name, before="old", after="new"))
        patch_from_edits = worker["patch_from_edits"]
        error = worker["ResponseSchemaError"]
        self.assertEqual(patch_from_edits(self.root, edits[:18]).count("+new"), 18)
        with self.assertRaisesRegex(error, "3 partii po 6"):
            patch_from_edits(self.root, edits)
        path.unlink()
        with self.assertRaisesRegex(error, "nr 7 nie istnieje"):
            patch_from_edits(self.root, edits[:6] + [edits[-1]])
        with self.assertRaisesRegex(error, "Nie znaleziono fragmentu"):
            patch_from_edits(self.root, [dict(edits[0], before="private-stale-content")])
        resolve = Path.resolve
        with patch.object(Path, "resolve", lambda p: self.root if p == path else resolve(p)):
            with self.assertRaisesRegex(error, "inną ścieżkę"):
                patch_from_edits(self.root, [edits[-1]])

    def test_auto_batches_verify_together_and_release_once_or_not_at_all(self):
        if not __import__("shutil").which("git"):
            self.skipTest("Git required")
        seed = self.root / "seed"
        seed.mkdir()
        names = [f"factory/orchestrator/SoftwareFactory.Core/Preview{i}.cs" for i in range(7)]
        for name in names:
            path = seed / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"old\n")
        for args in (["init", "-b", "main"], ["add", "."], ["commit", "-m", "seed"]):
            subprocess.run(["git", "-c", "core.autocrlf=false", "-c", "user.name=Test",
                            "-c", "user.email=t@example.test", *args], cwd=seed, check=True, capture_output=True)
        (self.root / "factory.json").write_text(json.dumps({"selfFixGitHubSync": True}))
        candidate = self.cache / "candidate.json"
        settings = dict(os.environ, SELF_FIX_REPO=str(seed), SELF_FIX_BRANCH="main",
                        SELF_FIX_VERIFY=sys.executable, SELF_FIX_PREFLIGHT=sys.executable,
                        SELF_FIX_DEPLOY=sys.executable, SELF_FIX_LOCAL="0")
        events = []
        fn = worker["repair"]
        original_run = fn.__globals__["run"]

        def fake_hooks(args, *rest, **kwargs):
            if args[0] == sys.executable:
                root = Path(args[1])
                if len(args) == 3:
                    self.assertTrue(all((root / n).read_text() == "new\n" for n in names))
                    events.append("verify")
                    if reject:
                        raise subprocess.CalledProcessError(1, ["verify"])
                else:
                    def git(*git_args):
                        return subprocess.check_output(["git", *git_args], cwd=root)
                    self.assertEqual(len(deploy["repair_files"](git, args[2], args[3])), 7)
                    self.assertEqual(git("rev-list", "--count", f"{args[2]}..{args[3]}").strip(), b"2")
                    events.append(self.phases[-1])
                return ""
            if "push" in args:
                events.append("push")
                return ""
            return original_run(args, *rest, **kwargs)

        edits = [dict(path=n, before="old", after="new") for n in names]
        ask = Mock(return_value={"summary": "test", "edits": edits})
        self.decision.update(owner="factory", diagnosis="cause", plan="fix", useExactEdits=True)
        with patch.object(os, "environ", settings), patch.dict(fn.__globals__, run=fake_hooks, ask_self_fix=ask):
            reject = True
            with self.assertRaisesRegex(subprocess.CalledProcessError, "verify"):
                fn(self.incident, self.root, candidate, self.phases.append, self.decision)
            self.assertEqual(events, ["verify"])
            self.assertFalse(candidate.exists())
            events.clear()
            reject = False
            result = fn(self.incident, self.root, candidate, self.phases.append, self.decision)
        self.assertEqual(result, "retryQueued")
        self.assertIn("3 batches of 6", ask.call_args.args[-2])
        self.assertEqual(events, ["verify", "verifying", "push", "deploying"])
        self.assertFalse(candidate.exists())
        self.assertTrue(all((seed / n).read_bytes() == b"old\n" for n in names))
        record = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))[0]
        self.assertEqual(record["files"], names)
        self.assertIn("2 partie", record["summary"])

    def test_deployer_requires_a_bounded_chain_of_disjoint_batches(self):
        files = deploy["repair_files"]
        for chain, batches in [
                (b"a base\n", [b"M\0first\0" * 7]),
                (b"a base\nb a\n", [b"M\0first\0", b"M\0first\0"]),
                (b"a other\n", []), (b"a base other\n", []),
                (b"a base\nb a\nc b\nd c\n", [])]:
            with self.subTest(chain=chain), self.assertRaises(ValueError):
                files(Mock(side_effect=[chain, *batches]), "base", chain.splitlines()[-1].decode()[0])


if __name__ == "__main__":
    unittest.main()
