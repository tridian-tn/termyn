using System.Globalization;
using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>What the comments pane is handed, and what it can ask for.</summary>
public class CommentTests
{
    private static readonly DateOnly Today = new(2026, 8, 14);

    [Fact]
    public void The_comments_on_a_task_come_back_ready_to_draw()
    {
        var presenter = Seeded(("notes", "n1", """{"id":"n1","item_id":"i1","content":"the first thing said","posted_at":"2026-08-12T09:30:00Z"}"""));

        var row = Assert.Single(presenter.CommentsOn("i1"));

        Assert.Equal("n1", row.Id);
        Assert.Equal("the first thing said", row.Content);
        Assert.NotEqual(string.Empty, row.Posted);
        Assert.Null(row.AttachmentName);
    }

    [Fact]
    public void When_it_was_posted_is_written_in_the_accounts_timezone_the_way_the_region_writes_a_date()
    {
        // 08:30 UTC is 09:30 in London in August.
        var was = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = Regions.American;
            var presenter = Seeded(
                ("user", "user", """{"id":"u","tz_info":{"timezone":"Europe/London"}}"""),
                ("notes", "n1", """{"id":"n1","item_id":"i1","content":"said","posted_at":"2026-08-12T08:30:00Z"}"""));

            Assert.Equal(
                Meridiem.AsWritten("Aug 12, 2026 9:30 AM", CultureInfo.CurrentCulture),
                Assert.Single(presenter.CommentsOn("i1")).Posted);
        }
        finally
        {
            CultureInfo.CurrentCulture = was;
        }
    }

    [Fact]
    public void One_that_has_not_reached_the_server_says_nothing_about_when_it_was_posted()
    {
        // Which is how the pane knows to say so. Offline this is the ordinary state of a comment,
        // not a fault, and it may sit that way for a while.
        var presenter = Seeded();
        presenter.AddComment("i1", "written offline");

        Assert.Equal(string.Empty, Assert.Single(presenter.CommentsOn("i1")).Posted);
    }

    [Fact]
    public void An_unparseable_posted_time_is_left_blank_rather_than_guessed_at()
    {
        var presenter = Seeded(("notes", "n1", """{"id":"n1","item_id":"i1","content":"odd","posted_at":"not a date"}"""));

        Assert.Equal(string.Empty, Assert.Single(presenter.CommentsOn("i1")).Posted);
    }

    [Fact]
    public void A_file_on_a_comment_is_named_even_with_nothing_said_alongside_it()
    {
        var presenter = Seeded((
            "notes",
            "n1",
            """{"id":"n1","item_id":"i1","content":"","file_attachment":{"file_name":"agenda.pdf"}}"""));

        Assert.Equal("agenda.pdf", Assert.Single(presenter.CommentsOn("i1")).AttachmentName);
    }

    // ---- How a row reads -------------------------------------------------------------------------

    [Fact]
    public void The_line_above_a_comment_says_when_it_was_posted()
        => Assert.Equal("12 Aug", new CommentRow("n1", "words", "12 Aug", null).Meta);

    [Fact]
    public void One_not_sent_yet_says_so_where_the_time_would_be()
    {
        // Rather than a blank, which reads as a comment whose time failed to load.
        Assert.Equal("Not sent yet", new CommentRow("n1", "written offline", string.Empty, null).Meta);
    }

    [Fact]
    public void A_file_is_named_on_the_line_above_after_the_time()
    {
        var row = new CommentRow("n1", "see attached", "12 Aug", new FileAttachment("agenda.pdf", 2048, "application/pdf", "https://x/a", false));

        Assert.Equal("12 Aug   📎 agenda.pdf (2 KB)", row.Meta);
    }

    [Fact]
    public void A_comment_reads_what_it_says()
        => Assert.Equal("the first thing said", new CommentRow("n1", "the first thing said", "12 Aug", null).Body);

    [Fact]
    public void A_file_with_nothing_said_alongside_it_reads_as_no_message_rather_than_as_blank()
    {
        // A blank row reads as a comment that failed to load.
        var row = new CommentRow("n1", string.Empty, "12 Aug", new FileAttachment("agenda.pdf", 0, string.Empty, string.Empty, true));

        Assert.Equal("(no message)", row.Body);
    }

    [Fact]
    public void A_comment_with_neither_words_nor_a_file_says_it_is_empty()
        => Assert.Equal("(empty)", new CommentRow("n1", string.Empty, "12 Aug", null).Body);

    // ---- Writing ---------------------------------------------------------------------------------

    [Fact]
    public void Adding_a_comment_shows_it_at_once()
    {
        var presenter = Seeded();

        Assert.True(presenter.AddComment("i1", "said it"));
        Assert.Equal("said it", Assert.Single(presenter.CommentsOn("i1")).Content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n")]
    public void Whitespace_is_not_a_comment(string text)
    {
        var presenter = Seeded();

        Assert.False(presenter.AddComment("i1", text));
        Assert.Empty(presenter.CommentsOn("i1"));
    }

    [Fact]
    public void A_comment_is_trimmed_of_what_the_box_left_round_it()
    {
        var presenter = Seeded();
        presenter.AddComment("i1", "  said it  \r\n");

        Assert.Equal("said it", Assert.Single(presenter.CommentsOn("i1")).Content);
    }

    [Fact]
    public void Commenting_on_nothing_at_all_is_declined_rather_than_queued()
    {
        var presenter = Seeded();

        Assert.False(presenter.AddComment(null, "into the void"));
        Assert.False(presenter.AddComment("no such task", "nor here"));
    }

    [Fact]
    public void Emptying_a_comment_is_not_an_edit()
    {
        // Deleting is a different action with a different consequence — it can't be undone. An edit
        // that empties the box must not quietly become one.
        var presenter = Seeded(("notes", "n1", """{"id":"n1","item_id":"i1","content":"still means something"}"""));

        Assert.False(presenter.EditComment("n1", "   "));
        Assert.Equal("still means something", Assert.Single(presenter.CommentsOn("i1")).Content);
    }

    [Fact]
    public void Deleting_a_comment_takes_it_off_the_pane()
    {
        var presenter = Seeded(("notes", "n1", """{"id":"n1","item_id":"i1","content":"regretted"}"""));

        presenter.DeleteComment("n1");

        Assert.Empty(presenter.CommentsOn("i1"));
    }

    [Fact]
    public async Task A_comment_is_neither_changed_nor_removed_where_it_cannot_be_commented_on()
    {
        // The pane goes read-only while the token's turned away, but the Delete key reached the
        // presenter regardless and the delete went through.
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up"}""");
        store.PutResource("notes", "n1", """{"id":"n1","item_id":"i1","content":"keep me"}""");
        var api = new FakeApi();
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)));

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));

        Assert.False(presenter.CanCommentOn("i1"));
        Assert.False(presenter.EditComment("n1", "changed"));
        Assert.False(presenter.DeleteComment("n1"));
        Assert.Equal("keep me", Assert.Single(presenter.CommentsOn("i1")).Content);
    }

    [Fact]
    public async Task A_file_isnt_taken_off_a_comment_that_cannot_be_changed()
    {
        // Agreed to in the question while the token was being turned away: the comment changed and
        // the change was queued regardless, read-only or not.
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up"}""");
        store.PutResource("notes", "n1", """{"id":"n1","item_id":"i1","content":"see attached","file_attachment":{"file_name":"a.pdf","file_url":"https://files/a","upload_state":"completed"}}""");
        var api = new FakeApi();
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)));

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            "The file is still on the comment, as the comment can't be changed here now.",
            presenter.DetachFile("n1"));
        Assert.NotNull(Assert.Single(presenter.CommentsOn("i1")).Attachment);
        Assert.Empty(api.DeletedUploads);
    }

    [Fact]
    public async Task Somebody_elses_file_stays_on_Todoist()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("user", "user", """{"id":"me"}""");
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up"}""");
        store.PutResource("notes", "n1", """{"id":"n1","item_id":"i1","content":"see attached","posted_uid":"them","file_attachment":{"file_name":"a.pdf","file_url":"https://files/a","upload_state":"completed"}}""");
        var api = new FakeApi();
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)));

        Assert.Throws<NotPermittedException>(() => presenter.DetachFile("n1"));
        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Empty(api.DeletedUploads);
        Assert.NotNull(Assert.Single(presenter.CommentsOn("i1")).Attachment);
    }

    [Fact]
    public void A_row_says_why_only_when_the_comment_is_somebody_elses()
    {
        var presenter = Seeded(
            ("user", "user", """{"id":"me"}"""),
            ("notes", "n1", """{"id":"n1","item_id":"i1","content":"theirs","posted_uid":"them"}"""),
            ("notes", "n2", """{"id":"n2","item_id":"i1","content":"mine","posted_uid":"me"}"""));

        var rows = presenter.CommentsOn("i1");

        Assert.NotNull(rows.Single(r => r.Id == "n1").ChangeRefusal);
        Assert.Null(rows.Single(r => r.Id == "n2").ChangeRefusal);
    }

    [Fact]
    public void A_comment_on_something_held_can_still_be_changed_and_removed()
    {
        var presenter = Seeded(("project_notes", "pn1", """{"id":"pn1","project_id":"p1","content":"on the project"}"""));

        Assert.True(presenter.EditComment("pn1", "said better"));
        Assert.Equal("said better", Assert.Single(presenter.CommentsOn("p1")).Content);
        Assert.True(presenter.DeleteComment("pn1"));
        Assert.Empty(presenter.CommentsOn("p1"));
    }

    // ---- Whether the box should be there at all --------------------------------------------------

    [Fact]
    public void A_task_and_a_project_can_both_be_commented_on()
    {
        var presenter = Seeded();

        Assert.True(presenter.CanCommentOn("i1"));
        Assert.True(presenter.CanCommentOn("p1"));
    }

    [Fact]
    public void Something_the_account_no_longer_holds_cannot()
    {
        var presenter = Seeded();

        Assert.False(presenter.CanCommentOn("gone"));
        Assert.False(presenter.CanCommentOn(null));
    }

    // ---- The mark in the outline ------------------------------------------------------------------

    [Fact]
    public void A_task_carries_how_many_comments_are_on_it()
    {
        // Only the count. Without it the outline gives no sign a task has a conversation on it, and
        // carrying the comments themselves would put them on every row on every publish.
        var presenter = Seeded(
            ("notes", "n1", """{"id":"n1","item_id":"i1","content":"one"}"""),
            ("notes", "n2", """{"id":"n2","item_id":"i1","content":"two"}"""));

        Assert.Equal(2, presenter.Rows.Single(r => r.Id == "i1").CommentCount);
    }

    [Fact]
    public void The_count_the_pane_shows_keeps_up_with_what_is_written()
    {
        // Read off the last publish rather than a fresh projection of the account, so each write
        // has to have published for the count to be right.
        var presenter = Seeded(("project_notes", "pn1", """{"id":"pn1","project_id":"p1","content":"on the project"}"""));

        Assert.Equal(1, presenter.CommentCountOn("p1"));
        Assert.Equal(0, presenter.CommentCountOn("i1"));
        Assert.Equal(0, presenter.CommentCountOn(null));

        presenter.AddComment("i1", "first");
        presenter.AddComment("i1", "second");
        Assert.Equal(2, presenter.CommentCountOn("i1"));

        presenter.DeleteComment(presenter.CommentsOn("i1")[0].Id);
        Assert.Equal(1, presenter.CommentCountOn("i1"));
    }

    [Fact]
    public void A_task_with_no_comments_says_none_rather_than_nothing()
        => Assert.Equal(0, Seeded().Rows.Single(r => r.Id == "i1").CommentCount);

    [Fact]
    public void A_project_comment_is_not_counted_against_a_task()
    {
        var presenter = Seeded(("project_notes", "pn1", """{"id":"pn1","project_id":"p1","content":"on the project"}"""));

        Assert.Equal(0, presenter.Rows.Single(r => r.Id == "i1").CommentCount);
        Assert.Single(presenter.CommentsOn("p1"));
    }

    [Fact]
    public void Comments_are_not_carried_on_every_row()
    {
        // The same reasoning as the description: only the selected owner's are ever on screen, and
        // the outline projects every row on every publish.
        Assert.DoesNotContain(
            typeof(TaskRow).GetProperties(),
            p => p.PropertyType != typeof(int) && p.Name.Contains("Comment", StringComparison.Ordinal));
    }

    // ---- Setup ------------------------------------------------------------------------------------

    private static MainPresenter Seeded(params (string Type, string Id, string Json)[] resources)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up","project_id":"p1"}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Home"}""");

        foreach (var (type, id, json) in resources)
            store.PutResource(type, id, json);

        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();

        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)));
        presenter.Select(ViewSelection.Of(SmartView.All));
        return presenter;
    }
}
