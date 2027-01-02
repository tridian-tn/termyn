using Termyn.Core.Settings;
using Termyn.Presentation;
using FileAttachment = Termyn.Core.Model.FileAttachment;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// The comments pane. Realised without ever being shown, as the other control tests are: the list
/// measures its rows against its own width, so it needs a window behind it to have one.
/// </summary>
public class CommentsViewTests
{
    private static CommentsView Realised(params CommentRow[] comments)
    {
        var view = new CommentsView { Theme = Theme.Resolve(ThemePreference.Light) };
        view.CreateControl();
        view.Size = new Size(420, 260);
        view.CanComment = true;
        view.Comments = comments;
        return view;
    }

    /// <summary>The compose area, which holds the box, the hint line and the attach link.</summary>
    private static Panel ComposeArea(CommentsView view) => view.Controls.OfType<Panel>().Single();

    private static Label Hint(CommentsView view) => ComposeArea(view).Controls.OfType<Label>().Single();

    private static LinkLabel Attach(CommentsView view) => Hint(view).Controls.OfType<LinkLabel>().Single();

    /// <summary>Puts the list on a row, standing in for the user having clicked or arrowed to it.</summary>
    private static void Select(CommentsView view, int index)
        => view.Controls.OfType<ListBox>().Single().SelectedIndex = index;

    private static CommentRow Comment(string id, string content, string posted = "12 Aug 2026, 09:30")
        => new(id, content, posted, null);

    /// <summary>A comment carrying a file, which has no url to fetch from while it's still processing.</summary>
    private static CommentRow WithFile(string id, bool pending = false)
        => new(id, "see attached", "12 Aug 2026, 09:30", new FileAttachment(
            "agenda.pdf", 8, "application/pdf", pending ? string.Empty : "https://files.example/a", pending));

    /// <summary>An entry on the row menu, greyed as it would be when the menu opens.</summary>
    private static ToolStripMenuItem MenuItem(CommentsView view, string text)
        => view.OpenRowMenu()!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == text);

    // ---- What it shows --------------------------------------------------------------------------

    [WinFormsFact]
    public void The_last_comment_is_the_one_it_lands_on()
    {
        // The newest is the one being replied to. Landing on the oldest would mean scrolling past
        // the whole conversation every time the pane opens.
        using var view = Realised(Comment("n1", "first"), Comment("n2", "second"), Comment("n3", "third"));

        Assert.Equal("n3", view.SelectedId);
    }

    [WinFormsFact]
    public void Nothing_is_selected_when_there_is_nothing_to_select()
    {
        using var view = Realised();

        Assert.Null(view.SelectedId);
    }

    [WinFormsFact]
    public void Sitting_on_the_newest_it_follows_the_conversation_on()
    {
        // Which is what makes posting one visible: the pane lands on the newest, so the comment you
        // just wrote is the one in view rather than somewhere below the fold.
        using var view = Realised(Comment("n1", "first"), Comment("n2", "second"));

        view.Comments = [Comment("n1", "first"), Comment("n2", "second"), Comment("n3", "third")];

        Assert.Equal("n3", view.SelectedId);
    }

    [WinFormsFact]
    public void Having_gone_back_up_the_conversation_it_stays_where_it_was_put()
    {
        // A sync republishes these every forty-five seconds. Reading an older comment and having the
        // selection jump to the bottom each time would take the delete key with it.
        using var view = Realised(Comment("n1", "first"), Comment("n2", "second"), Comment("n3", "third"));
        Select(view, index: 0);

        view.Comments = [Comment("n1", "first"), Comment("n2", "second"), Comment("n3", "third")];
        Assert.Equal("n1", view.SelectedId);

        view.Comments = [Comment("n1", "first"), Comment("n2", "second"), Comment("n3", "third"), Comment("n4", "fourth")];
        Assert.Equal("n1", view.SelectedId);
    }

    [WinFormsFact]
    public void Scrolling_up_without_touching_the_selection_still_counts_as_having_gone_back()
    {
        // The wheel and the scrollbar move the view and leave the selection alone, so the selection
        // says nothing about whether the newest comment is on screen. Following it on that alone
        // drags the highlight off screen — and the delete key with it.
        var many = Enumerable.Range(1, 30)
            .Select(i => Comment($"n{i}", $"comment number {i}, long enough to take a line or two of the panel"))
            .ToArray();

        using var view = Realised(many);
        var list = view.Controls.OfType<ListBox>().Single();

        Assert.Equal("n30", view.SelectedId);
        list.TopIndex = 0;

        view.Comments = [.. many, Comment("n31", "one more, arriving from a sync")];

        Assert.Equal("n30", view.SelectedId);
    }

    [WinFormsFact]
    public void A_comment_that_has_gone_does_not_leave_the_selection_on_it()
    {
        using var view = Realised(Comment("n1", "first"), Comment("n2", "second"));

        view.Comments = [Comment("n1", "first")];

        Assert.Equal("n1", view.SelectedId);
    }

    // ---- The box ---------------------------------------------------------------------------------

    [WinFormsFact]
    public void The_box_is_there_when_a_comment_can_be_added_and_gone_when_it_cannot()
    {
        using var view = Realised(Comment("n1", "first"));
        Assert.True(view.CanComment);

        view.CanComment = false;
        Assert.False(view.CanComment);

        view.CanComment = true;
        Assert.True(view.CanComment);
    }

    [WinFormsFact]
    public void Turning_the_box_on_gives_it_a_height_to_be_seen_in()
    {
        // It starts hidden precisely so that the first time it is turned on counts as a change. Left
        // visible from the outset, the set that turns it on would do nothing and the box would be
        // there at no height at all.
        using var view = new CommentsView { Theme = Theme.Resolve(ThemePreference.Light) };
        view.CreateControl();
        view.Size = new Size(420, 260);

        view.CanComment = true;

        var box = view.Controls.OfType<Panel>().Single();
        Assert.True(box.Height > 0, $"the compose area is {box.Height}px tall, so nothing can be typed into it");
    }

    // ---- What it says when there is nothing ------------------------------------------------------

    [WinFormsFact]
    public void An_empty_conversation_says_so_where_the_list_would_have_been()
    {
        using var view = Realised();
        view.Placeholder = "No comments yet.";

        var empty = view.Controls.OfType<Label>().Single(l => l.Text == "No comments yet.");
        Assert.True(empty.Visible, "the empty-state line is hidden, so the pane draws as blank");
    }

    [WinFormsFact]
    public void The_line_goes_once_there_is_something_to_read()
    {
        using var view = Realised();
        view.Placeholder = "No comments yet.";

        view.Comments = [Comment("n1", "something")];

        var empty = view.Controls.OfType<Label>().Single(l => l.Text == "No comments yet.");
        Assert.False(empty.Visible);
    }

    // ---- Attachments ------------------------------------------------------------------------------

    [WinFormsFact]
    public void Attaching_is_off_while_a_file_is_already_moving()
    {
        // One line to report a transfer in, so two at once would leave the user unable to tell which
        // had failed.
        using var view = Realised(Comment("n1", "first"));
        var attach = Attach(view);

        Assert.True(attach.Enabled);

        view.Progress = "Downloading agenda.pdf… 40%";
        Assert.False(attach.Enabled);

        view.Progress = null;
        Assert.True(attach.Enabled);
    }

    [WinFormsFact]
    public void A_transfer_owns_the_hint_line_while_it_runs()
    {
        using var view = Realised(Comment("n1", "first"));
        var hint = Hint(view);

        view.Progress = "Downloading agenda.pdf… 40%";
        Assert.Equal("Downloading agenda.pdf… 40%", hint.Text);

        view.Progress = null;
        Assert.Contains("Ctrl+Enter", hint.Text);
    }

    [WinFormsFact]
    public void Attaching_is_off_when_nothing_can_be_commented_on_at_all()
    {
        using var view = Realised(Comment("n1", "first"));
        var attach = Attach(view);

        view.CanComment = false;

        Assert.False(attach.Enabled);
    }

    [WinFormsFact]
    public void Escape_calls_a_transfer_off_and_otherwise_means_what_it_did()
    {
        // A download is the one thing in this window the user waits on, so the key that stops
        // waiting mustn't depend on whether the list or the box has the focus. It only claims
        // Escape while something is actually moving.
        using var view = Realised(Comment("n1", "first"));
        var cancelled = 0;
        view.CancelRequested += () => cancelled++;

        Assert.False(view.PressEscape());
        Assert.Equal(0, cancelled);

        view.Progress = "Downloading agenda.pdf… 40%";

        Assert.True(view.PressEscape());
        Assert.Equal(1, cancelled);
    }

    [WinFormsFact]
    public void What_was_typed_survives_an_upload_that_failed()
    {
        // The box is only emptied once the comment has actually been posted. Clearing it first would
        // lose the words alongside a file whose upload then failed.
        using var view = Realised();
        var compose = ComposeArea(view).Controls.OfType<TextBox>().Single();
        compose.Text = "  here it is  ";

        Assert.Equal("here it is", view.Draft);

        view.ClearDraft();
        Assert.Equal(string.Empty, view.Draft);
    }

    [WinFormsFact]
    public void A_comment_that_couldnt_be_posted_leaves_the_words_in_the_box()
    {
        // Emptied before the window had said whether it went, the box lost the typing whenever it
        // didn't.
        using var view = Realised();
        var compose = ComposeArea(view).Controls.OfType<TextBox>().Single();
        var posted = new List<string>();
        var works = false;
        view.Post = text =>
        {
            posted.Add(text);
            return works;
        };

        view.Send("here it is");
        Assert.Equal("here it is", compose.Text);

        works = true;
        view.Send("here it is");
        Assert.Equal(string.Empty, compose.Text);
        Assert.Equal(["here it is", "here it is"], posted);
    }

    [WinFormsFact]
    public void Delete_does_nothing_in_a_conversation_that_cannot_be_written_to()
    {
        // The menu greys Delete there, and the key mustn't be a way round it.
        using var view = Realised(Comment("n1", "first"));
        var deleted = new List<string>();
        view.Deleted += deleted.Add;
        view.CanComment = false;

        view.PressInList(Keys.Delete);
        Assert.Empty(deleted);

        view.CanComment = true;
        view.PressInList(Keys.Delete);
        Assert.Equal(["n1"], deleted);
    }

    [WinFormsFact]
    public void Somebody_elses_comment_offers_only_its_file_and_a_key_says_why()
    {
        using var view = Realised(WithFile("n1") with { ChangeRefusal = "Theirs." });
        var deleted = new List<string>();
        var said = new List<string>();
        view.Deleted += deleted.Add;
        view.ChangeRefused += said.Add;

        Assert.True(MenuItem(view, "Open attachment").Enabled);
        Assert.True(MenuItem(view, "Download attachment").Enabled);
        Assert.False(MenuItem(view, "Remove attachment").Enabled);
        Assert.False(view.OpenRowMenu()!.Items[^2].Enabled);
        Assert.False(view.OpenRowMenu()!.Items[^1].Enabled);

        view.PressInList(Keys.Delete);
        view.PressInList(Keys.F2);
        view.PressInList(Keys.Enter);

        Assert.Empty(deleted);
        Assert.Equal(string.Empty, view.Draft);
        Assert.Equal(["Theirs.", "Theirs.", "Theirs."], said);
    }

    [WinFormsFact]
    public void A_comment_with_a_file_offers_to_download_it()
    {
        using var view = Realised(WithFile("n1"));
        var asked = new List<string>();
        view.DownloadRequested += asked.Add;

        var download = MenuItem(view, "Download attachment");
        Assert.True(download.Enabled);

        download.PerformClick();

        Assert.Equal(["n1"], asked);
    }

    [WinFormsFact]
    public void A_comment_without_a_file_has_nothing_to_download()
    {
        using var view = Realised(Comment("n1", "words only"));

        Assert.False(MenuItem(view, "Download attachment").Enabled);
    }

    [WinFormsFact]
    public void A_file_still_being_processed_cannot_be_downloaded_yet()
    {
        // There's no url to fetch it from until Todoist has finished with it.
        using var view = Realised(WithFile("n1", pending: true));

        Assert.False(MenuItem(view, "Download attachment").Enabled);
    }

    [WinFormsFact]
    public void A_file_can_be_downloaded_from_a_comment_that_cannot_be_written_to()
    {
        // Saving a copy only reads, as opening does. A completed task's comments can't be added to,
        // but the files on them are still worth keeping.
        using var view = Realised(WithFile("n1"));
        view.CanComment = false;

        Assert.True(MenuItem(view, "Download attachment").Enabled);
        Assert.False(MenuItem(view, "Remove attachment").Enabled);
    }

    // ---- Height ----------------------------------------------------------------------------------

    [WinFormsFact]
    public void A_comment_of_many_lines_is_given_more_room_than_one_of_a_few_words()
    {
        // A fixed row height would either clip most comments or waste a short panel on the brief
        // ones, which is why the rows are measured at all.
        using var view = Realised(
            Comment("n1", "short"),
            Comment("n2", string.Join(" ", Enumerable.Repeat("a rather longer comment that has to wrap", 12))));

        var list = view.Controls.OfType<ListBox>().Single();

        Assert.True(
            list.GetItemHeight(1) > list.GetItemHeight(0),
            $"the long comment is {list.GetItemHeight(1)}px and the short one {list.GetItemHeight(0)}px");
    }
}
