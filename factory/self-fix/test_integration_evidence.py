"""Synthetic, offline regression tests for one-shot API diagnostics handoffs."""
import hashlib
import json
import os
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch


SOURCE = Path(__file__).with_name("self-fix.py")
if os.name == "nt":
    with patch.dict(sys.modules, {"fcntl": Mock(LOCK_EX=2, LOCK_NB=4)}):
        worker = runpy.run_path(str(SOURCE))
else:
    worker = runpy.run_path(str(SOURCE))


class IntegrationEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.cache = self.root / "cache"
        self.cache.mkdir()
        self.incident = ("project-a", "sprint-0007", "task-105", 3, "unclassified")
        self.key = hashlib.sha256(json.dumps(self.incident).encode()).hexdigest()
        self.receipt = self.cache / f"repair-mail-triage-{self.key}"
        self.escalate = self.cache / f"escalate-{self.key}.json"
        self.specialist = self.cache / f"specialist-{self.key}"
        self.file = self.root / "projects/project-a/.factory/state.json"
        self.file.parent.mkdir(parents=True)
        self.summary = (
            "BLOCKER: The current official inFakt invoice-creation contract and sanitized diagnostics "
            "identifying the reported operation’s rejection stage are needed to confirm and fix bug-0024 "
            "without guessing. Context7 exposes general guidance but not the invoice schema, and the "
            "documentation site returns HTTP 403. No real inFakt or email operations were performed. "
            "Please provide read-only access to the current invoice, PDF and retry contract and sanitized "
            "validation-field diagnostics for the reported operation, without credentials or personal data.")
        self.comment = dict(author="developer", kind="blocked", attempt=3, body=self.summary)
        self.task = dict(id="task-105", status="failed", failureKind="developerBlocked", attempts=3,
                         error="Developer blocked: " + self.summary, comments=[self.comment])
        self.bug = dict(id="bug-0024", taskId="task-105", status="open")
        self.sprint = dict(id="sprint-0007", status="blocked", taskIds=["task-105"])
        self.state = dict(name="project-a", status="blocked", plan=dict(tasks=[self.task]),
                          sprints=[self.sprint], bugs=[self.bug])
        self.write()
        self.calls = []

    def write(self):
        self.file.write_text(json.dumps(self.state), encoding="utf-8")

    def review(self):
        self.write()
        return worker["api_diagnostics"](self.root, self.incident)

    def monitor(self):
        def acknowledge(receipt, report, *, handoff):
            self.assertTrue(handoff)
            self.calls.append(json.loads(receipt.with_suffix(".json").read_text(encoding="utf-8")))
            receipt.write_text("queued")
            return "handedOff"

        forbidden = Mock(side_effect=AssertionError("unexpected Pi or Git call"))
        with patch.dict(os.environ, SELF_FIX_ENABLED="1", SELF_FIX_FACTORY_ROOT=str(self.root),
                        SELF_FIX_REPO="synthetic", SELF_FIX_LOCAL="1", SELF_FIX_VERIFY=sys.executable,
                        STATE_DIRECTORY=str(self.cache)), patch.dict(worker["main"].__globals__,
                        run=forbidden, ask_self_fix=forbidden, await_resume=acknowledge):
            worker["main"]()

    def test_fresh_blocker_gets_one_fixed_project_assignment_without_checkout_or_pi(self):
        self.monitor()
        self.monitor()
        self.assertEqual(self.receipt.read_text(), "handedOff")
        self.assertEqual(len(self.calls), 1)
        request = self.calls[0]
        text = request.pop("feedback")
        self.assertEqual(request, dict(project="project-a", sprint="sprint-0007", task="task-105", attempts=3))
        self.assertTrue(text.startswith("SELF FIX API DIAGNOSTICS\n"))
        self.assertLessEqual(len(text), 1600)
        self.assertNotIn("bug-0024", text)
        self.assertNotIn("inFakt", text)
        self.assertIn("Nie powtarzaj zapisu", text)
        self.assertIn("QA i Reviewera", text)

    def test_old_operator_no_change_requires_exact_explicit_escalation(self):
        self.receipt.write_text("noChange")
        worker["record_history"](self.cache, self.incident, "noChange", "Previous decision",
                                 decision=dict(owner="operator"))
        self.monitor()
        self.escalate.write_text(json.dumps(dict(action="apiDiagnostics", incident=[*self.incident[:3], 2, "unclassified"])))
        self.monitor()
        self.assertFalse(self.calls)
        self.escalate.write_text(json.dumps(dict(action="apiDiagnostics", incident=self.incident)))
        self.monitor()
        self.monitor()
        self.assertEqual(self.receipt.read_text(), "noChange")
        self.assertEqual(self.specialist.read_text(), "handedOff")
        self.assertEqual(len(self.calls), 1)

    def test_invalid_or_stale_assignment_is_refused(self):
        for target, change in (
                (self.state, dict(status="running")), (self.state, dict(activeSprintId="sprint-0008")),
                (self.state, dict(autoResumePending=True)), (self.state, dict(name="other")),
                (self.state, dict(design=dict(requestId="pending"))),
                (self.sprint, dict(automaticDeploymentRecovery=True)), (self.sprint, dict(id="sprint-0008")),
                (self.sprint, dict(status="completed")), (self.sprint, dict(taskIds=[])),
                (self.task, dict(status="done")), (self.task, dict(attempts=4)), (self.task, dict(comments=[])),
                (self.task, dict(failureKind="infrastructure")), (self.comment, dict(kind="update")),
                (self.comment, dict(attempt=2)), (self.comment, dict(author="qa")), (self.comment, dict(body="Other")),
                (self.bug, dict(taskId="other")), (self.bug, dict(status="resolved")), (self.state, dict(bugs=[]))):
            with self.subTest(change=change), patch.dict(target, change):
                self.assertIsNone(self.review())

    def test_previous_assignment_or_refusal_is_respected(self):
        for author, kind, attempt in (("selfFix", "changesRequested", 1), ("selfFix", "changesRequested", 3),
                                      ("architect", "blocked", 3), ("ba", "blocked", 3), ("qa", "changesRequested", 3)):
            previous = dict(author=author, kind=kind, attempt=attempt)
            with self.subTest(author=author), patch.dict(self.task, comments=[self.comment, previous]):
                self.assertIsNone(self.review())

    def test_never_retries_external_prerequisites_or_unrelated_blockers(self):
        check = worker["api_evidence_missing"]
        for extra in ("Provide credentials.", "Missing API key.", "Requires BA decision.", "Operator approval needed.",
                      "Provider returned HTTP 403.", "Unauthorized.", "Production data needed.",
                      "Brak uprawnień.", "Wymagana decyzja biznesowa.", "API access denied."):
            with self.subTest(extra=extra):
                self.assertFalse(check(self.summary + " " + extra))
        for text in ("Need API contract.", "Need API diagnostics.", "Missing contract and trace.",
                     "Tests failed. Missing API contract and diagnostics.", "API contract and diagnostics verified."):
            with self.subTest(text=text):
                self.assertFalse(check(text))

    def test_other_provider_and_polish_report_have_the_same_safe_assignment(self):
        check = worker["api_evidence_missing"]
        self.assertTrue(check("BLOCKER: Missing API contract and diagnostics. Docs returned 403. "
                              "Provide the trace without credentials. No live vendor calls were made."))
        self.assertFalse(check("BLOCKER: Missing API contract and diagnostics. Docs returned 403. "
                               "Cannot test without credentials."))
        message = "Brak kontraktu API i diagnostyki odrzucenia. Niezaufana treść."
        self.comment.update(author="frontendDeveloper", body=message)
        self.task.update(error="FrontendDeveloper blocked: " + message)
        self.bug.update(taskId="deployment", sourceRepairTaskId=self.task["id"])
        self.assertEqual(self.review(), worker["API_DIAGNOSTICS"])
