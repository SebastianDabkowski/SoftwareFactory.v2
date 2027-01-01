using Microsoft.Extensions.Logging.Abstractions;
using SoftwareFactory.Core;

internal static class SelfFixResumeChecks
{
    public static void Run(FactoryStore store)
    {
        static void Check(bool ok, string error)
        {
            if (!ok) throw new InvalidOperationException(error);
        }

        using var monitor = new SelfFixResumeMonitor(store, new CommandQueue(null, store, NullLogger<CommandQueue>.Instance),
            store.Root, NullLogger<SelfFixResumeMonitor>.Instance);
        foreach (var gate in new[] { AgentRole.Qa, AgentRole.Reviewer })
        {
            var state = store.CreateProject($"repair-{gate}");
            state.Status = ProjectStatus.Blocked;
            var task = new WorkItem { Id = "task-101", Attempts = 2, Status = WorkStatus.Failed,
                OwnedPaths = ["src/frontend", "tests/browser"], Description = $"Check /app/{state.Name}/dev/" };
            state.Plan = new() { Tasks = [task] };
            state.Deployment.Plan = new() { Postgres = new("ConnectionStrings__Test") };
            state.Bugs.Add(new() { Id = "bug-1", TaskId = task.Id });
            bool Forward(string sprint) => monitor.SaveFeedback(state, sprint, task.Id, "Review " + sprint);
            TicketComment Approval(TicketComment request) => new(
                $"{task.Id}-{request.Id}-architecture-Architect-verificationApproved", DateTimeOffset.UtcNow,
                AgentRole.Architect, "verificationApproved", "Verify only", request.Attempt);
            void Block(int attempt, string summary = "Preview blocked pending isolated SMTP.")
            {
                task.Attempts = attempt;
                task.FailureKind = FailureKind.DeveloperBlocked;
                task.Execution.DeveloperSummary = summary;
                task.Error = "FrontendDeveloper blocked: " + task.Execution.DeveloperSummary;
                task.Comments.Add(new($"block-{attempt}", DateTimeOffset.UtcNow, AgentRole.FrontendDeveloper,
                    "blocked", task.Execution.DeveloperSummary, attempt));
                task.ReworkWorkspace = $"attempt-{attempt:D2}-saved";
                var root = Path.Combine(store.WorkspacePath(state.Name, task.Id), task.ReworkWorkspace);
                FactoryStore.AtomicWrite(root + ".baseline.json", "{}");
                foreach (var stub in new[] { "smtpStub.ts", "inFaktStub.ts" })
                    FactoryStore.AtomicWrite(Path.Combine(root, "tests/browser/support/stubs", stub), "// test");
            }

            Check(Forward("sprint-1"), "Allow the ordinary assignment.");
            var first = task.Comments.Single();
            var approval = Approval(first);
            var rejection = new TicketComment("review", DateTimeOffset.UtcNow, gate, "changesRequested", "Fix guard", 3);
            task.Comments.Add(approval);
            task.Comments.Add(rejection);
            Block(5);
            foreach (var invalid in new[] { approval with { Author = AgentRole.Ba }, approval with { Attempt = 1 },
                         approval with { Kind = "update" }, approval with { Id = "unrelated" } })
            {
                task.Comments[1] = invalid;
                Check(!Forward("sprint-2"), "Only the Architect's exact verification decision qualifies.");
            }
            task.Comments[1] = approval;
            task.Comments[2] = rejection with { Attempt = 1 };
            Check(!Forward("sprint-2"), "A review predating verification cannot unlock a second assignment.");
            task.Comments[2] = rejection;
            task.Comments.Add(rejection with { Id = "resolved", Kind = "approved", Attempt = 4 });
            Check(!Forward("sprint-2"), "Cleared findings cannot unlock an assignment.");
            task.Comments.RemoveAt(task.Comments.Count - 1);
            var saved = task.ReworkWorkspace;
            task.ReworkWorkspace = null;
            Check(!Forward("sprint-2"), "The current saved attempt must match.");
            task.ReworkWorkspace = saved;

            Check(Forward("sprint-2"), "The rejected verification needs an isolated integration repair.");
            var extra = task.Comments.Last();
            Check(extra.Id == "self-fix-isolated-repair-sprint-2-5", "Mark the extra assignment separately.");
            var restored = store.Load(state.Name);
            Check(monitor.SaveFeedback(restored, "sprint-2", task.Id, "Repeated request")
                && restored.Plan!.Tasks.Single().Comments.Last() == extra
                && restored.Plan.Tasks.Single().RevisionFeedback.Count == 2 && restored.Bugs.Single().Comments.Count == 2,
                "A busy queue must reuse the saved comment on the task and open bug.");

            task.Comments.Add(Approval(extra));
            task.Comments.Add(rejection with { Id = "later", Attempt = 6 });
            Block(7);
            Check(!Forward("sprint-3"), "Allow only one extra isolated repair, even after another rejection.");
            task.Error = "Rework conflict: test.ts changed in the accepted project. Inspect the rejected workspace before retrying.";
            Check(Forward("sprint-3") && Forward("sprint-3"), "Keep the separate conflict allowance idempotent.");
            task.Attempts++;
            Check(!Forward("sprint-4"), "A second conflict still requires manual review.");

            // Branch from the saved isolated assignment, before the simulated conflict.
            state = restored;
            task = state.Plan!.Tasks.Single();
            var decision = new TicketComment($"{task.Id}-{extra.Id}-architecture-Architect-update",
                DateTimeOffset.UtcNow, AgentRole.Architect, "update", "Repair the test guards.", extra.Attempt);
            task.Comments.Add(decision);
            var passed = new TicketComment("qa-passed", DateTimeOffset.UtcNow, AgentRole.Qa, "approved",
                "The isolated checkout passed.", gate == AgentRole.Reviewer ? 14 : 13);
            task.Comments.Add(passed);
            var finding = rejection with { Id = "regression", Attempt = 14,
                Body = "[Poważny · regresja #3] Runner rejects database — test-browser.mjs fails.\nRun the official scripts." };
            task.Comments.Add(finding);
            Block(16, "Partial repair. Playwright still rejects the temporary database and runner ports.");
            var decisionIndex = task.Comments.IndexOf(decision);
            var passIndex = task.Comments.IndexOf(passed);
            var findingIndex = task.Comments.IndexOf(finding);
            task.Comments[decisionIndex] = decision with { Id = "other-approval" };
            Check(!Forward("sprint-5"), "A different repair's approval does not authorize a follow-up.");
            task.Comments[decisionIndex] = decision;
            task.Comments[passIndex] = passed with { Attempt = 2 };
            Check(!Forward("sprint-5"), "Old QA success is not progress after repair.");
            task.Comments[passIndex] = passed;
            task.Comments[findingIndex] = finding with { Body = "  FIX \n guard " };
            Check(!Forward("sprint-5"), "Whitespace and case changes cannot reopen the same finding.");
            task.Comments[findingIndex] = finding with
                { Body = "[Krytyczny · bezpieczeństwo] Fix guard — Different evidence.\nA different explanation." };
            Check(!Forward("sprint-5"), "Updated evidence for the same finding must not trigger paid work.");
            task.Comments[findingIndex] = finding;
            task.Comments.Add(finding with { Id = "resolved", Kind = "approved", Attempt = 15 });
            Check(!Forward("sprint-5"), "A resolved rejection cannot trigger the review follow-up.");
            task.Comments.RemoveAt(task.Comments.Count - 1);
            task.ReworkWorkspace = saved;
            Check(!Forward("sprint-5"), "A follow-up cannot restore an older attempt.");
            task.ReworkWorkspace = "attempt-16-saved";
            Check(Forward("sprint-5") && Forward("sprint-5"), "A new blocker after QA can reach the Architect once.");
            var followUp = task.Comments.Last();
            Check(followUp.Id == "self-fix-review-sprint-5-16" && task.RevisionFeedback.Count == 3
                && state.Bugs.Single().Comments.Count == 3, "Duplicate follow-up requests must reuse the assignment.");
            task.Comments.Add(decision with { Attempt = 16, Id = $"{task.Id}-{followUp.Id}-architecture-Architect-update" });
            task.Comments.Add(passed with { Id = "passed-again", Attempt = 17 });
            var next = finding with { Id = "another", Attempt = 18, Body = "Another finding" };
            task.Comments.Add(next);
            Block(19);
            Check(!Forward("sprint-6"), "Rewording alone must not trigger another cycle.");
            var resolution = new TicketComment("decision-18", DateTimeOffset.UtcNow, AgentRole.Architect,
                "reviewDecision", "Fix confirmed regression.", 18);
            task.Comments.Add(resolution with { Attempt = 17 });
            Check(!Forward("sprint-6"), "The decision must cover the current rejection.");
            task.Comments.Add(resolution);
            var nextIndex = task.Comments.IndexOf(next);
            task.Comments[nextIndex] = next with { Body = finding.Body };
            Check(!Forward("sprint-6"), "An escalation cannot reopen the same defect.");
            task.Comments[nextIndex] = next;
            Check(Forward("sprint-6") && Forward("sprint-6") &&
                task.Comments.Count(c => c.Id == "self-fix-review-sprint-6-19") == 1,
                "A fresh escalation after progress must not be blocked by another defect's history.");

            var fresh = task.Comments.Last();
            task.Comments.Add(Approval(fresh));
            Block(21);
            task.FailureKind = FailureKind.Infrastructure;
            task.Error = "Qa blocked: missing disposable preview credentials";
            task.Execution.Checkpoint = new(21, task.ReworkWorkspace!, "qa", "test");
            task.Comments.Add(new("qa-block", DateTimeOffset.UtcNow, AgentRole.Qa, "blocked", "preview", 21));
            bool Recheck() => monitor.SaveFeedback(state, "sprint-7", task.Id,
                "SELF FIX TECHNICAL REVIEW\nHOST QA PREVIEW RECHECK\nConfirm runner binding.");
            Check(!Recheck(), "An older rejection must not authorize a fresh recheck.");
            task.Comments.Add(passed with { Attempt = 20, Id = "approved-20" });
            task.Comments.Add(rejection with { Author = AgentRole.Reviewer, Attempt = 20, Id = "rejected-20" });
            task.Comments.Add(rejection with { Attempt = 21, Id = "current-rejection" });
            Check(!Recheck(), "Do not bypass a current rejection.");
            task.Comments.RemoveAt(task.Comments.Count - 1);
            Check(!Forward("sprint-7") && Recheck() && Recheck() &&
                task.Comments.Count(c => c.Id == "self-fix-qa-recheck-sprint-7-21") == 1,
                "Only a targeted QA recheck may reopen this infrastructure failure and must be idempotent.");
        }
    }
}
