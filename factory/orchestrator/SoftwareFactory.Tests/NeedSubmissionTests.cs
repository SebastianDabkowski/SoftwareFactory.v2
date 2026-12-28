using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class NeedSubmissionTests
{
    private static PanelSubmission Add(FeedbackInbox inbox, string? text) =>
        inbox.Submit("proj1", "need", null, text, null, null);

    [Fact]
    public void NeedIsASingleMultilineNoteEvenDuringAnActiveSprint()
    {
        using var f = new Fixture();
        using var projectLock = f.Store.LockProject("proj1");
        var state = f.Store.Load("proj1");
        state.Status = ProjectStatus.Running;
        state.Plan = f.Plan;
        state.ActiveSprintId = "sprint-0001";
        f.Store.Save(state);
        var before = File.ReadAllText(f.Store.StatePath("proj1"));
        var fingerprint = SprintReports.SourceFingerprint(f.Store.ProjectPath("proj1"));
        var inbox = new FeedbackInbox(f.Store);
        var item = Add(inbox, "  Eksport zamówień\r\n\r\nTylko dla księgowości.  ");

        Assert.Equal("Eksport zamówień\n\nTylko dla księgowości.", item.Description);
        Assert.Equal("need", item.Kind);
        Assert.Equal(item, Assert.Single(inbox.Submissions(state)));
        Assert.True(inbox.HasUnread(state));
        Assert.DoesNotContain(item.Id, File.ReadAllText(inbox.PathFor("proj1"))); // An older running CLI must not see a raw task.
        var note = Assert.Single(inbox.Capture(state)!.Notes);
        Assert.Equal(item, note.Submission);
        Assert.Contains("Potrzeba projektowa", note.Text);
        Assert.DoesNotContain("Nowe zadanie", note.Text);
        Assert.Equal(before, File.ReadAllText(f.Store.StatePath("proj1")));
        Assert.Equal(fingerprint, SprintReports.SourceFingerprint(f.Store.ProjectPath("proj1")));
    }

    [Fact]
    public void RetryAfterWritingFeedbackDoesNotDuplicateStagedNeeds()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        var state = f.Store.Load("proj1");
        var need = Add(inbox, "Historia zmian zamówienia");
        File.AppendAllText(inbox.PathFor("proj1"), "\n" + PanelFeedback.Format(need) + "\n");
        Assert.Equal(need, Assert.Single(inbox.Capture(state)!.Notes).Submission);
        Assert.Equal(need, Assert.Single(inbox.Capture(state)!.Notes).Submission);
    }

    [Fact]
    public async Task RepeatedPendingNeedSharesAnIdAndConcurrentNewNeedsSurviveAcknowledgement()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        var state = f.Store.Load("proj1");
        var first = Add(inbox, "Wyszukiwarka");
        var receipt = inbox.Capture(state)!;
        var results = await Task.WhenAll(new[] { "  Eksport\r\nCSV ", "Eksport\nCSV", "Filtry" }
            .Select(text => Task.Run(() => Add(new FeedbackInbox(f.Store), text))));
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.NotEqual(results[0].Id, results[2].Id);
        inbox.AssertUnchangedPrefix(state, receipt);
        state.Feedback.Receipts.Add(receipt);
        f.Store.Save(state);
        inbox.Recover(state);

        var loaded = f.Store.Load("proj1");
        Assert.Equal(3, inbox.Submissions(loaded).Count);
        var pending = inbox.Capture(loaded)!.Notes;
        Assert.Equal(2, pending.Count);
        Assert.Contains(pending, n => n.Submission == results[0]);
        Assert.Contains(pending, n => n.Submission == results[2]);
        Assert.NotEqual(first.Id, Add(inbox, first.Description).Id);
    }

    [Fact]
    public void NeedsAcceptOnlyNonemptyTextWithinThePanelLimit()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        Assert.Throws<ArgumentException>(() => Add(inbox, null));
        Assert.Throws<ArgumentException>(() => Add(inbox, "  \n "));
        Assert.Throws<ArgumentException>(() => Add(inbox, new string('a', 3001)));
        Assert.Throws<ArgumentException>(() => inbox.Submit("proj1", "need", null, "Opis", "image/png",
            Convert.FromBase64String(FeedbackAndReportTests.ScreenshotPng)));
        Assert.Throws<ArgumentException>(() => inbox.Submit("proj1", "need", null, "Opis", null, null, "task-101"));
        Assert.Null(inbox.Capture(f.Store.Load("proj1")));
        Assert.Equal(3000, Add(inbox, new string('a', 3000)).Description.Length);
    }
}
