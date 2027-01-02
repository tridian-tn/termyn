using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>What the window says when a key asks to change somebody else's comment.</summary>
public class CommentRefusedTests
{
    [WinFormsFact]
    public void Delete_on_somebody_elses_comment_says_why_on_the_status_bar()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("user", "user", """{"id":"me"}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Home"}""");
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up","project_id":"p1"}""");
        store.PutResource("notes", "n1", """{"id":"n1","item_id":"i1","content":"theirs","posted_uid":"them"}""");

        using var window = TestWindow.WithSecrets(nameof(CommentRefusedTests), store, new FakeSecrets(), new RecordingLog(), out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.OfProject("p1"));
        TestWindow.Find<OutlineView>(window).SelectId("i1");
        window.ShowPanelTab(comments: true);

        TestWindow.Find<CommentsView>(window).PressInList(Keys.Delete);

        Assert.StartsWith("Somebody else posted this comment", TestWindow.StatusLine(window).Text);
        Assert.Single(presenter.CommentsOn("i1"));
    }
}
