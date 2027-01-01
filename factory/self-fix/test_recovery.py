"""Synthetic, offline Self Fix routing and terminal-failure recovery."""
import hashlib
import json
import os
from pathlib import Path
import runpy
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


class RecoveryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.cache = self.root / "state"
        self.cache.mkdir()
        (self.root / "factory.json").write_text(json.dumps({"agentProfiles": {
            "architect": {"model": "architecture-model"}, "devops": {"model": "ops-model"}}}))
        self.incident = ("project-a", "sprint-0114", "repair-0006", 14, "unclassified")
        key = hashlib.sha256(json.dumps(self.incident).encode()).hexdigest()
        self.original = self.cache / f"repair-mail-triage-{key}"
        self.receipt = self.cache / f"factory-architect-{key}"
        self.request = self.cache / f"escalate-{key}.json"
        self.state = self.root / "projects/project-a/.factory/state.json"
        self.state.parent.mkdir(parents=True)
        self.candidate = self.cache / f"candidate-{key}.json"
        self.task = dict(id="repair-0006", status="failed", failureKind="infrastructure", attempts=14,
                         comments=[dict(author="qa", kind="blocked", attempt=14) for _ in range(2)],
                         error="Qa blocked: preview could not start", execution={})
        self.save()
        self.globals = worker["main"].__globals__
        self.decision = dict(owner="factory", diagnosis="Incorrect host", plan="Check the command")
        self.phases = []
        folder = self.root / "factory/agents"
        folder.mkdir(parents=True)
        for role in ("factoryarchitect", "factorydeveloper", "devops"):
            (folder / f"{role}.md").write_bytes((SOURCE.parent / "agents" / f"{role}.md").read_bytes())

    def save(self):
        self.state.write_text(json.dumps(dict(status="blocked",
            sprints=[dict(id="sprint-0114", taskIds=["repair-0006"], status="blocked")],
            plan=dict(tasks=[self.task]))))

    def run_monitor(self, repair, model=None):
        settings = dict(os.environ, SELF_FIX_ENABLED="1", SELF_FIX_FACTORY_ROOT=str(self.root),
                        SELF_FIX_REPO="synthetic", SELF_FIX_LOCAL="1", SELF_FIX_VERIFY=sys.executable,
                        STATE_DIRECTORY=str(self.cache))
        with patch.object(os, "environ", settings), patch.dict(self.globals, repair=repair,
                run=Mock(side_effect=AssertionError("unexpected external process")), ask_self_fix=model):
            worker["main"]()

    def proposal(self, decision):
        return worker["propose_repair"](self.root, self.root, self.incident, {}, self.phases.append, decision)

    def fail_patch(self, incident, root, candidate, report, decision):
        decision.update(self.decision)
        report("repairing")
        raise worker["ResponseSchemaError"]("rejected diff")

    def test_exhausted_repair_gets_one_alternative_then_verified_worker_path(self):
        failing = Mock(side_effect=self.fail_patch)
        with patch.object(worker["time"], "sleep"):
            self.run_monitor(failing)
        self.assertEqual(failing.call_count, 3)
        self.assertEqual(self.original.read_text(), "failed")
        self.assertEqual(self.receipt.read_text(), "queued")
        source = self.root / "factory/orchestrator/SoftwareFactory.Core/Preview.cs"
        source.parent.mkdir(parents=True)
        source.write_text("before\n")
        model = Mock(side_effect=[dict(owner="factory", plan="New strategy"),
            dict(summary="Repaired", edits=[dict(path=source.relative_to(self.root).as_posix(), before="before", after="after")])])

        def verify(incident, root, candidate, report, decision):
            diff, _, assignment = self.proposal(decision)
            self.assertIn("+after", diff)
            self.assertIsNone(assignment)
            self.assertEqual(source.read_text(), "before\n")
            return "verified"

        recovering = Mock(side_effect=verify)
        self.run_monitor(recovering, model)
        self.run_monitor(recovering, model)
        recovering.assert_called_once()
        self.assertEqual(self.phases, ["factoryarchitect", "factorydeveloper"])
        self.assertEqual(model.call_args_list[0].args[1][1], "architecture-model")
        self.assertIn("rejected diff", model.call_args_list[0].args[4]["selfFixReason"])
        self.assertEqual(model.call_args.args[4]["factoryArchitectPlan"], "New strategy")
        self.assertEqual(self.receipt.read_text(), "verified")
        self.assertEqual(self.original.read_text(), "failed")

    def test_recovery_timeout_never_reenters_retry_loop(self):
        with patch.object(worker["time"], "sleep"):
            self.run_monitor(self.fail_patch)
        recovering = Mock(side_effect=worker["ModelTimeout"]("private", 480))
        for _ in range(3):
            self.run_monitor(recovering)
        recovering.assert_called_once()
        self.assertEqual(self.receipt.read_text(), "failed")
        self.assertFalse(list(self.cache.glob("model-retry-*")))
        history = json.loads((self.cache / "history.json").read_text(encoding="utf-8"))
        self.assertIn("eskalacja", history[0]["summary"])
        self.assertNotIn("private", str(history))

    def test_refusals_and_verified_candidates_are_not_replanned(self):
        for change in (dict(owner="provider"), dict(owner="operator"), dict(declined="declined"), {}):
            with self.subTest(change=change), patch.dict(self.decision, change), patch.object(worker["time"], "sleep"):
                self.original.unlink(missing_ok=True)
                if not change:
                    self.candidate.write_text("{}")
                self.run_monitor(self.fail_patch)
                self.assertFalse(self.receipt.exists())

    def test_factory_architect_declines_or_delegates_but_never_supplies_a_patch(self):
        for owner in ("operator", "provider", "project", "factory"):
            decision = dict(self.decision, refusal="Self Fix failed", factoryReview=True)
            answer = dict(owner=owner, plan="Check the command", patch="untrusted")
            model = Mock(return_value=answer)
            with self.subTest(owner=owner), patch.dict(self.globals, ask_self_fix=model):
                if owner == "factory":
                    with self.assertRaisesRegex(worker["ResponseSchemaError"], "powtórzył"):
                        self.proposal(decision)
                else:
                    diff, _, assignment = self.proposal(decision)
                    self.assertIsNone(diff)
                    self.assertEqual(bool(assignment), owner == "project")
                    self.assertIsNone(worker["technical_review"](self.root, self.incident, decision))
                model.assert_called_once()

    def test_host_preflight_or_two_qa_reports_go_directly_to_devops(self):
        self.task["execution"]["qaDevOpsRequested"] = True
        for preflight in (False, True):
            if preflight:
                self.task.update(error="QA preview account preflight failed: no account", comments=[])
            self.save()
            model = Mock(return_value=dict(owner="operator", plan="Confirm test account prerequisite"))
            with self.subTest(preflight=preflight), patch.dict(self.globals, ask_self_fix=model):
                diff, _, assignment = self.proposal({})
                self.assertIsNone(diff)
                self.assertIsNone(assignment)
                self.assertEqual(model.call_args.args[4]["assignedRole"], "devops")
                self.assertEqual(model.call_args.args[1][1], "ops-model")
                model.assert_called_once()

    def test_untrusted_or_stale_text_cannot_request_devops(self):
        requested = worker["qa_devops_requested"]
        self.task["error"] += " qaDevOpsRequested true"
        self.assertFalse(requested(self.incident, self.task))
        self.task["execution"]["qaDevOpsRequested"] = True
        for change in (dict(status="done"), dict(failureKind="quality"), dict(attempts=13),
                       dict(comments=self.task["comments"][:1]), dict(error="Reviewer blocked: QA")):
            with self.subTest(change=change), patch.dict(self.task, change):
                self.assertFalse(requested(self.incident, self.task))
        self.assertNotIn("private", worker["safe_text"]("EXAMPLE_PREVIEW_PASSWORD='private text'"))

    def historical_failure(self):
        name = "attempt-14-" + "a" * 32
        workspace = self.root / "workspaces" / self.incident[0] / self.task["id"] / name
        workspace.mkdir(parents=True)
        workspace.with_suffix(".baseline.json").write_text("{}")
        previous = "self-fix-sprint-0113-12"
        self.task["comments"][:0] = [
            dict(author="selfFix", kind="changesRequested", attempt=12, id=previous),
            dict(author="architect", kind="verificationApproved", attempt=12,
                 id=f"repair-0006-{previous}-architecture-Architect-verificationApproved"),
            dict(author="qa", kind="approved", attempt=13),
            dict(author="reviewer", kind="changesRequested", attempt=13)]
        self.task.update(reworkWorkspace=name,
            execution=dict(developerSummary="updated", checks=[dict(exitCode=0)],
                           checkpoint=dict(next="qa", attempt=14, workspace=name)),
            error="Qa blocked: fake production transport. Read-only checks confirmed the disposable PostgreSQL binding, "
                  "matching UI/API sessions, and healthy private listeners. The hosted Playwright command stopped in "
                  "devGuard.ts before login because EXAMPLE_PREVIEW_EMAIL and EXAMPLE_PREVIEW_PASSWORD were still "
                  "absent from the runner. The host must privately inject both disposable credentials. "
                  "The summary link focused the API-key field at 200%. Reviewer approval and operator Stage acceptance remain pending.")
        self.save()
        self.original.write_text("failed")
        worker["record_history"](self.cache, self.incident, "failed", "Repair failed", decision=self.decision)

    def test_closed_failure_reopens_only_for_exact_operator_request_and_matching_checkpoint(self):
        self.historical_failure()
        before = self.state.read_bytes()
        repair = Mock(wraps=worker["repair"])
        self.run_monitor(repair)
        self.request.write_text(json.dumps(dict(action="architect", incident=[*self.incident[:3], 12, "unclassified"])))
        self.run_monitor(repair)
        repair.assert_not_called()
        self.request.write_text(json.dumps(dict(action="architect", incident=self.incident)))
        request = self.cache / "resume" / (worker["resume_identity"](self.incident) + "-feedback.json")

        def acknowledge(_):
            feedback = json.loads(request.read_text(encoding="utf-8"))["feedback"]
            self.assertTrue(feedback.startswith("SELF FIX TECHNICAL REVIEW\nHOST QA PREVIEW RECHECK\n"))
            self.assertIn("jednorazowe konto", feedback)
            self.assertIn("factory-a11y", feedback)
            self.assertNotIn("EXAMPLE", feedback)
            self.assertLessEqual(len(feedback), 1600)
            request.with_suffix(".done").write_text("queued")

        with patch.object(worker["time"], "sleep", side_effect=acknowledge):
            self.run_monitor(repair)
            self.run_monitor(repair)
        repair.assert_called_once()
        self.assertEqual(self.state.read_bytes(), before)
        self.assertEqual(self.original.read_text(), "failed")
        self.assertEqual(self.receipt.read_text(), "handedOff")

    def test_unrelated_secrets_prerequisites_or_missing_progress_cannot_reopen(self):
        self.historical_failure()
        decision = dict(owner="factory", requestedReview=True, requestedFailedReview=True)
        self.assertFalse(worker["technical_review"](self.root, self.incident, self.decision))
        for reason in ("credentials missing", "requires real payment", "API key required", "local tests failed",
                       "provider outage", "needs operator approval", "business decision", "password=secret",
                       "EXAMPLE_PREVIEW_PASSWORD=secret", "live services", "isolation unconfirmed", "production data"):
            with self.subTest(reason=reason), patch.dict(self.task, error=self.task["error"] + " " + reason):
                self.save()
                self.assertFalse(worker["technical_review"](self.root, self.incident, decision))
        for change in (dict(execution={}), dict(comments=self.task["comments"][1:3]),
                       dict(execution=dict(self.task["execution"], checks=[dict(exitCode=1)])),
                       dict(comments=self.task["comments"] + [dict(author="qa", kind="changesRequested", attempt=14)]),
                       dict(comments=self.task["comments"][:2] + self.task["comments"][3:]),
                       dict(comments=self.task["comments"] + [dict(author="ba", kind="blocked", attempt=14)])):
            with self.subTest(change=change), patch.dict(self.task, change):
                self.save()
                self.assertFalse(worker["technical_review"](self.root, self.incident, decision))


if __name__ == "__main__":
    unittest.main()
