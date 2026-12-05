using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class TicketCommentTests
{
    [Fact]
    public void CommentIsPersistedWithTargetAndSentToSprintPlanning()
    {
        using var f = new Fixture();
        var inbox = new FeedbackInbox(f.Store);
        var item = inbox.Submit("proj1", "task", "Pytanie", "Moja odpowiedź", null, null,
            "owner-123", "Pytanie agenta: jaki wariant?");
        var saved = Assert.Single(inbox.Submissions(f.Store.Load("proj1")));
        Assert.Equal(item.Id, saved.Id);
        Assert.Equal("owner-123", saved.ReplyTo);
        var receipt = inbox.Capture(f.Store.Load("proj1"));
        Assert.NotNull(receipt);
        var note = Assert.Single(receipt.Notes);
        Assert.Contains("owner-123", note.Text);
        Assert.Contains("Moja odpowiedź", note.Text);
        Assert.Contains("jaki wariant?", note.Text);
    }
}
