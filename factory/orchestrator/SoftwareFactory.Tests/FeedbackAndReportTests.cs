using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class FeedbackAndReportTests
{
    private static FactoryOrchestrator Factory(Fixture f, int capacity = 2, int sprints = 5) => new(f.Store,
        new FactoryOptions { MaxTasksPerSprint = capacity, MaxSprints = sprints, MaxAttempts = 1 }, f.Agents, f.Commands);
    private static SprintPlanningInput Input(AgentRequest r) => Json.Parse<SprintPlanningInput>(r.Prompt.Split("INPUT_JSON:\n", StringSplitOptions.None)[1]);
    private static string FeedbackPath(Fixture f) => new FeedbackInbox(f.Store).PathFor("proj1");
    private static string ReportPath(Fixture f, int number) => Path.Combine(f.Store.ProjectPath("proj1"), $"docs/summary-sprint{number}.md");

    internal const string ScreenshotPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWioAAAAASUVORK5CYII=";

    [Fact]
    public async Task PanelBugScreenshotReachesPlanningAndOnlyItsLinkedWork()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        var before = File.ReadAllText(f.Store.StatePath("proj1"));
        var bytes = Convert.FromBase64String(ScreenshotPng);
        Assert.Throws<ArgumentException>(() => inbox.Submit("proj1", "bug", "Wrong MIME", "Steps", "image/jpeg", bytes));
        var bug = inbox.Submit("proj1", "bug", "Błąd po logowaniu", "Krok 1\nKrok 2", "image/png", bytes);
        var task = inbox.Submit("proj1", "task", "Dodaj filtr", "Kolejna uwaga", null, null);
        Assert.Equal(before, File.ReadAllText(f.Store.StatePath("proj1"))); // operator does not edit the plan or launch work
        Assert.Equal(2, inbox.Submissions(f.Store.Load("proj1")).Count);
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning" && Input(r).Notes is { Count: > 0 } notes)
            {
                Assert.Contains(notes, n => n.Submission?.Id == bug.Id && n.Text.Contains("Krok 1\nKrok 2"));
                Assert.Contains(notes, n => n.Submission?.Id == task.Id && n.Submission.Kind == "task");
                result.SprintProposal!.FeedbackAnalysis = "Błąd kierujemy do naprawy, druga uwaga nie dotyczy zakresu.";
                result.SprintProposal.FeedbackDecisions = notes.Select(n => n.Submission?.Id == bug.Id
                    ? new FeedbackDecision { NoteId = n.Id, Outcome = FeedbackOutcome.Accepted, TaskIds = ["task-101"], Reason = "Do naprawy" }
                    : new FeedbackDecision { NoteId = n.Id, Outcome = FeedbackOutcome.NotRelevant, Reason = "Poza zakresem" }).ToList();
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f, capacity: 1).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
        Assert.False(inbox.HasUnread(state));
        Assert.Equal(2, inbox.Submissions(state).Count);
        var attached = f.Agents.Calls.Where(r => r.FeedbackImages.Count > 0).ToArray();
        Assert.Equal(5, attached.Length); // BA decision, Architect, Developer, QA, Reviewer on the linked work only
        Assert.Single(attached, r => r is { Role: AgentRole.Ba, Purpose: "business-decision" });
        Assert.All(attached, r =>
        {
            var image = Assert.Single(r.FeedbackImages);
            Assert.Equal(bug.Id, image.SubmissionId);
            Assert.Equal(bytes, File.ReadAllBytes(image.Path));
            Assert.Contains(bug.Id, r.Prompt);
        });
        Assert.DoesNotContain(ScreenshotPng, File.ReadAllText(f.Store.StatePath("proj1")));
    }

    [Fact]
    public async Task SummariesDescribeActualDeliveriesEvidenceVersionsAndRemainFrozen()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102", ["task-101"]));
        var factory = Factory(f, capacity: 1);
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Equal("0.1.1", state.Sprints[0].Report!.Version.Version);
        Assert.Equal("0.1.2", state.Sprints[1].Report!.Version.Version);
        var report = File.ReadAllText(ReportPath(f, 1));
        Assert.Contains("Implement task-101", report);
        Assert.Contains("src/task-101/code.txt", report);
        Assert.Contains("PASS", report);
        Assert.Contains("0.1.1", report);
        Assert.Contains("Brak potwierdzonego wdrozenia", report);
        Assert.Single(state.Sprints[0].Report!.Tasks);
        await factory.StartAsync("proj1", true);
        Assert.Equal(report, File.ReadAllText(ReportPath(f, 1)));
        Assert.Equal("0.1.2", f.Store.Load("proj1").ApplicationVersion.Version); // no synthetic bump for a check-only sprint
    }

    [Fact]
    public async Task RejectedTaskIsNotReportedAsDeliveredOrDeployed()
    {
        using var f = new Fixture();
        f.Agents.OnRun = r => Task.FromResult(r.Role == AgentRole.Qa
            ? new AgentResult { Summary = "Missing edge-case test.", Approved = false } : f.Agents.Default(r));
        var state = await Factory(f, sprints: 1).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Blocked, state.Status);
        var report = File.ReadAllText(ReportPath(f, 1));
        Assert.Contains("Niezaakceptowane", report);
        Assert.Contains("Missing edge-case test", report);
        Assert.Contains("Brak potwierdzonego wdrozenia", report);
        Assert.Null(state.Sprints[0].Report!.Version.Version);
    }

    [Fact]
    public void LegacyBackfillDoesNotInventHistoricalVersionOrDeployment()
    {
        using var f = new Fixture();
        var state = f.Store.Load("proj1");
        state.Plan = f.Plan;
        state.ApplicationVersion.Version = "0.1.99";
        state.Runtime.Urls = ["http://127.0.0.1:9999/"];
        state.Sprints.Add(new SprintRecord
        {
            Id = "sprint-0001", Number = 1, Status = SprintStatus.NeedsRework, FinishedAt = DateTimeOffset.UtcNow,
            Summary = "Rejected scripts, no feature tasks.", TaskIds = []
        });
        f.Store.RefreshReports(state);
        var report = File.ReadAllText(ReportPath(f, 1));
        Assert.Contains("Raport historyczny", report);
        Assert.Contains("Brak zadan implementacyjnych", report);
        Assert.DoesNotContain("0.1.99", report);
        Assert.DoesNotContain("9999", report);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task ArchitectSelectsCoherentVerticalSliceRatherThanFirstNTasks()
    {
        using var f = new Fixture();
        f.Plan.Tasks.Add(Fixture.Task("task-102")); // independent, less relevant to the demo
        f.Plan.Tasks.Add(Fixture.Task("task-103", ["task-101"]));
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.TaskId == "sprint-planning" && r.Role == AgentRole.Architect && Input(r).Plan.Tasks.All(t => t.Status == WorkStatus.Pending))
            {
                result.SprintProposal!.TaskIds = ["task-101", "task-103"];
                result.SprintProposal.Goal = "Lista produktow od API do ekranu.";
                result.SprintProposal.DemoSteps = ["Otworz katalog i wyszukaj produkt."];
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(new[] { "task-101", "task-103" }, state.Sprints[0].TaskIds);
        Assert.Contains("od API do ekranu", File.ReadAllText(ReportPath(f, 1)));
        Assert.Contains("wyszukaj produkt", File.ReadAllText(ReportPath(f, 1)));
        Assert.Equal(new[] { "task-102" }, state.Sprints[1].TaskIds);
    }

    [Fact]
    public async Task CorrectingSprintSelectionKeepsValidatedFeedbackForTheNextSprint()
    {
        using var f = new Fixture();
        var seeded = f.Store.Load("proj1");
        seeded.Plan = f.Plan;
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        await new BugTracker(f.Store, journal).ReportAsync(seeded, f.Plan.Tasks[0], AgentRole.Qa, "Fix the ready regression.");
        File.AppendAllText(FeedbackPath(f), "Dodaj filtr.\n");
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning" && Input(r).Notes.Count > 0)
            {
                var proposal = result.SprintProposal!;
                var feature = Fixture.Task("feature-1");
                proposal.TaskIds = [feature.Id];
                proposal.NewTasks = [feature];
                proposal.FeedbackAnalysis = "Filtr wymaga nowego zadania.";
                proposal.FeedbackDecisions = [new() { NoteId = "note-001", Outcome = FeedbackOutcome.Accepted,
                    Reason = "Nowa funkcja.", TaskIds = [feature.Id] }];
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f, capacity: 1).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(new[] { "task-101" }, state.Sprints[0].TaskIds);
        Assert.Equal(new[] { "feature-1" }, state.Sprints[1].TaskIds);
        var receipt = Assert.Single(state.Feedback.Receipts);
        Assert.Equal(new[] { "feature-1" }, receipt.NewTaskIds);
        Assert.True(receipt.MarkerWritten);
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
    }

    [Fact]
    public async Task ConcurrentFeedbackAppendIsAcknowledgedAtExactBoundaryAndScheduledOnce()
    {
        using var f = new Fixture();
        File.AppendAllText(FeedbackPath(f), "Dodaj wyszukiwanie.\n");
        int batches = 0;
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning")
            {
                var input = Input(r);
                if (input.Notes.Count > 0)
                {
                    batches++;
                    var taskId = $"feature-{batches}";
                    var task = Fixture.Task(taskId, [batches == 1 ? "task-101" : "feature-1"]);
                    result.SprintProposal!.NewTasks = [task];
                    result.SprintProposal.FeedbackAnalysis = "Aktualna uwaga wymaga nowego zadania.";
                    result.SprintProposal.FeedbackDecisions = [new()
                    {
                        NoteId = Assert.Single(input.Notes).Id, Outcome = FeedbackOutcome.Accepted, Reason = "Brakuje funkcji w kodzie i backlogu.", TaskIds = [taskId]
                    }];
                    if (batches == 1) File.AppendAllText(FeedbackPath(f), "Dodaj filtr kategorii.\n"); // during analysis
                    else
                    {
                        Assert.Contains("filtr kategorii", input.Notes[0].Text);
                        var file = File.ReadAllText(FeedbackPath(f));
                        Assert.True(file.IndexOf("factory-feedback:feedback-0001", StringComparison.Ordinal) < file.IndexOf("Dodaj filtr kategorii", StringComparison.Ordinal));
                    }
                }
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f, capacity: 1).StartAsync("proj1", true);
        Assert.Equal(ProjectStatus.Completed, state.Status);
        Assert.Equal(2, batches);
        Assert.Equal(2, state.Feedback.Receipts.Count);
        Assert.All(state.Feedback.Receipts, receipt => Assert.True(receipt.MarkerWritten));
        Assert.Equal(3, state.Plan!.Tasks.Count);
        Assert.All(state.Plan.Tasks, task => Assert.Equal(WorkStatus.Done, task.Status));
        Assert.Equal("feedback-0001", state.Plan.Tasks.Single(t => t.Id == "feature-1").FeedbackId);
        Assert.False(new FeedbackInbox(f.Store).HasUnread(state));
        Assert.True(File.Exists(Path.Combine(f.Store.ProjectPath("proj1"), "docs/feedback/feedback-0001.md")));
        Assert.Contains("feedback-0001", File.ReadAllText(ReportPath(f, 2)));
    }

    [Fact]
    public async Task NotesWrittenDuringFinalImplementationTriggerNextSprintWithoutAnotherStart()
    {
        using var f = new Fixture();
        bool appended = false;
        f.Agents.OnRun = r =>
        {
            if (r.Role == AgentRole.Developer && !appended)
            {
                appended = true;
                File.AppendAllText(FeedbackPath(f), "Prosze potwierdzic obsluge listy.\n");
            }
            var result = f.Agents.Default(r); // explicit NotRelevant test decision; no fake task is added
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Equal(2, state.Sprints.Count);
        Assert.Single(state.Feedback.Receipts);
        Assert.Contains("feedback-0001", state.Sprints[1].FeedbackIds);
    }

    [Fact]
    public async Task AlreadySatisfiedFeedbackIsExplainedWithoutDuplicateImplementationOrReplay()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        await factory.StartAsync("proj1", true);
        File.AppendAllText(FeedbackPath(f), "Lista powinna istniec.\n");
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning")
            {
                result.SprintProposal!.FeedbackAnalysis = "Funkcja juz zaakceptowana; nie duplikujemy zadania.";
                result.SprintProposal.FeedbackDecisions = [new()
                {
                    NoteId = Input(r).Notes[0].Id, Outcome = FeedbackOutcome.AlreadyDone, Reason = "task-101 zostal zakonczony i ma dowody testow.", TaskIds = ["task-101"]
                }];
            }
            return Task.FromResult(result);
        };
        var state = await factory.StartAsync("proj1", true);
        var calls = f.Agents.Calls.Count;
        await factory.StartAsync("proj1", true);
        Assert.Equal(calls, f.Agents.Calls.Count);
        Assert.Single(state.Plan!.Tasks);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Equal(FeedbackOutcome.AlreadyDone, state.Feedback.Receipts[0].Decisions[0].Outcome);
    }

    [Fact]
    public async Task ScriptFeedbackRoutesToDeployerWithLinkedBugNotAnUnownedSourceTask()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        await factory.StartAsync("proj1", true);
        File.AppendAllText(FeedbackPath(f), "Sprawdz sprzatanie procesow w skrypcie.\n");
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning")
                result.SprintProposal!.FeedbackDecisions = [new()
                {
                    NoteId = Input(r).Notes[0].Id, Outcome = FeedbackOutcome.Accepted, Reason = "Wymagany test skryptow startowych.", TaskIds = ["deployment"]
                }];
            return Task.FromResult(result);
        };
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(BugStatus.Resolved, Assert.Single(state.Bugs).Status);
        Assert.Equal(AgentRole.Architect, state.Bugs[0].ReportedBy);
        Assert.Equal("deployment", state.Bugs[0].TaskId);
        Assert.Single(f.Agents.Calls, r => r.Role == AgentRole.Developer);
        Assert.Equal(2, f.Agents.Calls.Count(r => r.Role == AgentRole.Deployer));
    }

    [Theory]
    [InlineData("missingDecision")]
    [InlineData("metadata")]
    [InlineData("dependency")]
    [InlineData("capacity")]
    [InlineData("unknownIdWithReadyCorrection")]
    public async Task InvalidRefinementDoesNotConsumeFeedbackOrExecuteInventedWork(string failure)
    {
        using var f = new Fixture();
        if (failure == "unknownIdWithReadyCorrection")
        {
            var seeded = f.Store.Load("proj1");
            seeded.Plan = f.Plan;
            using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
            await new BugTracker(f.Store, journal).ReportAsync(seeded, f.Plan.Tasks[0], AgentRole.Qa, "Fix the ready regression.");
        }
        File.AppendAllText(FeedbackPath(f), "Dodaj filtr.\n");
        var original = File.ReadAllText(FeedbackPath(f));
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning")
            {
                var proposal = result.SprintProposal!;
                var task = Fixture.Task("feature-1", ["task-101"]);
                proposal.NewTasks = [task];
                proposal.FeedbackDecisions = [new() { NoteId = "note-001", Outcome = FeedbackOutcome.Accepted, Reason = "Missing behavior.", TaskIds = [task.Id] }];
                if (failure == "missingDecision") proposal.FeedbackDecisions = [];
                if (failure == "metadata") task.OwnedPaths = ["docs/feedback.md"];
                if (failure == "dependency") proposal.TaskIds = [task.Id];
                if (failure == "capacity") proposal.TaskIds = ["task-101", task.Id];
                if (failure == "unknownIdWithReadyCorrection") proposal.TaskIds = ["unknown-id"];
            }
            return Task.FromResult(result);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Factory(f, capacity: 1).StartAsync("proj1", true));
        var state = f.Store.Load("proj1");
        Assert.Empty(state.Feedback.Receipts);
        Assert.Equal(original, File.ReadAllText(FeedbackPath(f)));
        Assert.Single(state.Plan!.Tasks);
        Assert.DoesNotContain(f.Agents.Calls, r => r.Role == AgentRole.Developer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingAcknowledgementRecoversWithoutReanalysisOrDuplicateMarkers(bool markerWasAlreadyWritten)
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        File.AppendAllText(FeedbackPath(f), "Ocen pierwszy punkt.\n");
        var state = f.Store.Load("proj1");
        var receipt = inbox.Capture(state)!;
        state.Feedback.Receipts.Add(receipt);
        f.Store.Save(state); // durable receipt, simulated crash before marker/state acknowledgement
        if (markerWasAlreadyWritten) File.AppendAllText(FeedbackPath(f), receipt.Marker);
        File.AppendAllText(FeedbackPath(f), "Drugi punkt jeszcze nieprzeczytany.\n");
        var recovered = f.Store.Load("proj1");
        var next = inbox.Capture(recovered)!;
        Assert.True(recovered.Feedback.Receipts[0].MarkerWritten);
        Assert.Contains("Drugi punkt", Assert.Single(next.Notes).Text);
        Assert.Equal(1, File.ReadAllText(FeedbackPath(f)).Split("factory-feedback:feedback-0001", StringSplitOptions.None).Length - 1);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public async Task FeedbackEditedDuringAnalysisIsNotAcknowledgedOrOverwritten()
    {
        using var f = new Fixture();
        File.AppendAllText(FeedbackPath(f), "Pierwotna uwaga.\n");
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning") File.WriteAllText(FeedbackPath(f), "Zmieniona uwaga.");
            return Task.FromResult(result);
        };
        await Assert.ThrowsAsync<IOException>(() => Factory(f).StartAsync("proj1", true));
        Assert.Equal("Zmieniona uwaga.", File.ReadAllText(FeedbackPath(f)));
        Assert.Empty(f.Store.Load("proj1").Feedback.Receipts);
    }

    [Fact]
    public async Task FeedbackLinkedToExistingTaskReachesDeveloperAndQualityPrompts()
    {
        using var f = new Fixture();
        File.AppendAllText(FeedbackPath(f), "Potwierdz pusty stan listy.\n");
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning")
                result.SprintProposal!.FeedbackDecisions = [new()
                {
                    NoteId = Input(r).Notes[0].Id, Outcome = FeedbackOutcome.Accepted, Reason = "Istniejace zadanie juz obejmuje ten przypadek.", TaskIds = ["task-101"]
                }];
            if (r.Role is AgentRole.Developer or AgentRole.Qa || (r.Role == AgentRole.Reviewer && r.TaskId == "task-101"))
            {
                Assert.Contains("OWNER FEEDBACK LINKED TO THIS TASK", r.Prompt);
                Assert.Contains("Potwierdz pusty stan listy", r.Prompt);
            }
            return Task.FromResult(result);
        };
        var state = await Factory(f).StartAsync("proj1", true);
        Assert.Single(state.Plan!.Tasks);
        Assert.Contains("feedback-0001", state.Sprints[0].FeedbackIds);
    }

    [Fact]
    public async Task LaterAnswerIncludesTheEarlierClarificationContext()
    {
        using var f = new Fixture();
        var factory = Factory(f);
        await factory.StartAsync("proj1", true);
        File.AppendAllText(FeedbackPath(f), "Zmien kolor.\n");
        int analyses = 0;
        f.Agents.OnRun = r =>
        {
            var result = f.Agents.Default(r);
            if (r.Role == AgentRole.Architect && r.TaskId == "sprint-planning")
            {
                analyses++;
                var input = Input(r);
                if (analyses == 1)
                    result.SprintProposal!.FeedbackDecisions = [new()
                    {
                        NoteId = input.Notes[0].Id, Outcome = FeedbackOutcome.NeedsClarification, Reason = "Jaki kolor i ktory element?"
                    }];
                else
                {
                    var previous = Assert.Single(input.FeedbackHistory);
                    Assert.Equal("Zmien kolor.", previous.Notes[0].Text);
                    Assert.Contains("ktory element", previous.Decisions[0].Reason);
                    Assert.True(File.Exists(previous.ReportPath));
                }
            }
            return Task.FromResult(result);
        };
        await factory.StartAsync("proj1", true);
        File.AppendAllText(FeedbackPath(f), "Chodzi o czerwony przycisk.\n");
        var state = await factory.StartAsync("proj1", true);
        Assert.Equal(2, state.Feedback.Receipts.Count);
        Assert.Equal(2, analyses);
    }

    [Fact]
    public void PartialMarkerWriteIsNotReinterpretedAsNewOwnerFeedback()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        File.AppendAllText(FeedbackPath(f), "Pierwszy punkt.\n");
        var state = f.Store.Load("proj1");
        var receipt = inbox.Capture(state)!;
        state.Feedback.Receipts.Add(receipt);
        f.Store.Save(state);
        var original = receipt.PendingSource! + "Jeszcze nieprzeczytany drugi punkt.\n";
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), $".factory/feedback/{receipt.Id}.before-ack.md"), original);
        var partial = receipt.PendingSource + receipt.Marker[..24] + "broken tail";
        File.WriteAllText(FeedbackPath(f), partial);
        Assert.Throws<IOException>(() => inbox.Capture(state));
        Assert.Equal(partial, File.ReadAllText(FeedbackPath(f)));
        Assert.False(receipt.MarkerWritten);
        Assert.Empty(f.Agents.Calls);
    }

    [Fact]
    public void LineEndingConversionDoesNotReplayAcknowledgedFeedback()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        File.AppendAllText(FeedbackPath(f), "Pierwsza uwaga.\n");
        var state = f.Store.Load("proj1");
        state.Feedback.Receipts.Add(inbox.Capture(state)!);
        f.Store.Save(state);
        inbox.Recover(state);
        File.WriteAllText(FeedbackPath(f), File.ReadAllText(FeedbackPath(f)).Replace("\n", "\r\n", StringComparison.Ordinal) + "Druga uwaga.\r\n");
        var next = inbox.Capture(state)!;
        Assert.Equal("Druga uwaga.", Assert.Single(next.Notes).Text);
        Assert.Single(state.Feedback.Receipts);
    }

    [Fact]
    public void FeedbackAndSummariesAreNeverCopiedOrPublishedAsDeveloperSource()
    {
        using var f = new Fixture();
        FactoryStore.AtomicWrite(FactoryStore.SafePath(f.Store.ProjectPath("proj1"), "docs/summary-sprint1.md"), "host report");
        var snapshot = new WorkspaceManager(f.Store).Create("proj1", f.Plan.Tasks[0]);
        Assert.False(File.Exists(Path.Combine(snapshot.Root, "docs/feedback.md")));
        Assert.False(File.Exists(Path.Combine(snapshot.Root, "docs/summary-sprint1.md")));
        FactoryStore.AtomicWrite(FactoryStore.SafePath(snapshot.Root, "docs/feedback.md"), "untrusted overwrite");
        FactoryStore.AtomicWrite(FactoryStore.SafePath(snapshot.Root, "docs/summary-sprint1.md"), "fake report");
        Assert.Empty(WorkspaceManager.Changes(snapshot, f.Plan.Tasks[0]));
        Assert.Contains("Feedback", File.ReadAllText(FeedbackPath(f)));
    }
}
