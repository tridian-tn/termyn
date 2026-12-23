using CoreGraphics;
using ObjCRuntime;
using Termyn.Core.Api;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// The comments pane: what it lists for the task or project it's on, writing and changing one in the
/// box, deleting one having asked, and the files on them; and the inspector's switch between the
/// comments and the description.
/// </summary>
public sealed class CommentsPaneTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "termyn-comments-tests", Guid.NewGuid().ToString("N"));

    public CommentsPaneTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- What it's on --------------------------------------------------------------------------

    [AppKitFact]
    public void A_tasks_comments_are_listed_oldest_first_with_the_file_on_one_said()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;

        pane.Show(TaskSubject(presenter, "a"));

        Assert.Equal(["First thought", "see attached"], pane.Comments.Select(c => c.Body));
        Assert.Contains("a.pdf (2 KB)", pane.Comments[1].Meta);
        Assert.Equal("Task: Ship it", pane.Heading);
        Assert.Equal(string.Empty, pane.Placeholder);
        Assert.True(pane.CanComment);
    }

    [AppKitFact]
    public void The_list_opens_on_the_newest_comment()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;

        pane.Show(TaskSubject(presenter, "a"));

        Assert.Equal("n2", pane.SelectedId);
    }

    [AppKitFact]
    public void A_project_on_its_own_shows_the_projects_comments()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;

        pane.Show(PanelSubject.Of(null, presenter.Sidebar.First(n => n.Id == "p1")));

        Assert.Equal(["About the project"], pane.Comments.Select(c => c.Body));
    }

    [AppKitFact]
    public void Nothing_selected_says_what_to_select_and_offers_no_box()
    {
        var (pane, _, window) = Pane();
        using var __ = window;

        pane.Show(PanelSubject.None);

        Assert.Equal("Select a task or a project to see its comments.", pane.Placeholder);
        Assert.False(pane.CanComment);
    }

    [AppKitFact]
    public void A_task_with_no_comments_says_so()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;

        pane.Show(TaskSubject(presenter, "c"));

        Assert.Equal("No comments yet.", pane.Placeholder);
    }

    [AppKitFact]
    public void A_project_that_takes_no_comments_says_so_and_offers_no_box()
    {
        var (pane, presenter, window) = Pane(more: store =>
        {
            store.PutResource("projects", "w", """{"id":"w","name":"Team","can_comment":false}""");
            store.PutResource("items", "t", """{"id":"t","content":"Theirs","project_id":"w","child_order":1}""");
        });
        using var _ = window;

        pane.Show(TaskSubject(presenter, "t"));

        Assert.Equal("You can't comment in Team.", pane.Placeholder);
        Assert.False(pane.CanComment);
    }

    [AppKitFact]
    public void Comments_nobody_is_looking_at_are_not_read_in()
    {
        // The pane is asked on every render, a sync's included, while the description's in front.
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Showing = false;

        pane.Show(TaskSubject(presenter, "a"));
        Assert.Empty(pane.Comments);

        pane.Showing = true;
        Assert.Equal(2, pane.Comments.Count);
    }

    [AppKitFact]
    public void A_sync_leaves_the_list_where_the_user_went_back_to()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");

        pane.Show(TaskSubject(presenter, "a"));

        Assert.Equal("n1", pane.SelectedId);
    }

    [AppKitFact]
    public void Sitting_on_the_newest_follows_the_conversation_on()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));

        presenter.AddComment("a", "Said on the web");
        pane.Show(TaskSubject(presenter, "a"));

        Assert.Equal("Said on the web", pane.Comments.Single(c => c.Id == pane.SelectedId).Body);
    }

    // ---- Writing -------------------------------------------------------------------------------

    [AppKitFact]
    public void A_comment_posted_from_the_box_is_on_the_task_and_the_box_empties()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));

        pane.Send("  Shipped on Friday  ");

        Assert.Equal("Shipped on Friday", presenter.CommentsOn("a")[^1].Content);
        Assert.Equal("Shipped on Friday", pane.Comments[^1].Body);
        Assert.Equal(string.Empty, pane.Draft);
    }

    [AppKitFact]
    public void Command_Return_in_the_box_posts_before_the_menu_can_take_it_as_Complete()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        window.MakeFirstResponder(pane.Box);
        pane.Box.InsertText(new NSString("Done"), new NSRange(NSRange.NotFound, 0));

        // ⌘↩ really is Complete in the Task menu, which is why the box has to get it first.
        var task = MainMenu.Build().Items.Single(i => i.Submenu?.Title == "Task").Submenu!;
        Assert.Contains(task.Items, i => i.KeyEquivalent == "\r" && i.KeyEquivalentModifierMask == NSEventModifierMask.CommandKeyMask);

        // Through the window, which asks its views before anything goes to the menus.
        Assert.True(window.PerformKeyEquivalent(Key(window, "\r", 36, NSEventModifierMask.CommandKeyMask)));

        Assert.Equal("Done", presenter.CommentsOn("a")[^1].Content);
        Assert.False(presenter.Rows.First(r => r.Id == "a").Completed);
    }

    [AppKitFact]
    public void A_comment_that_couldnt_be_posted_keeps_its_words_and_says_why()
    {
        var said = new List<string>();
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Say = said.Add;
        pane.Show(TaskSubject(presenter, "a"));

        // Gone on the web, say, before the pane heard.
        presenter.Delete("a");
        pane.Send("Too late");

        Assert.Equal("Too late", pane.Draft);
        Assert.Contains(said, s => s.StartsWith("The comment couldn't be saved", StringComparison.Ordinal));
    }

    [AppKitFact]
    public void Return_on_a_comment_loads_it_into_the_box_which_then_saves_it()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");
        window.MakeFirstResponder(pane.List);

        Press(pane.List, "\r", 36);

        Assert.Equal("n1", pane.Editing);
        Assert.Equal("First thought", pane.Draft);
        Assert.Same(pane.Box, window.FirstResponder);
        Assert.StartsWith("Editing", pane.Hint);

        pane.Send("Second thought");

        Assert.Equal("Second thought", presenter.CommentsOn("a").Single(c => c.Id == "n1").Content);
        Assert.Equal(2, presenter.CommentsOn("a").Count);
        Assert.Null(pane.Editing);
        Assert.Equal(string.Empty, pane.Draft);
    }

    [AppKitFact]
    public void Esc_gives_up_an_edit_and_leaves_the_comment_as_it_was()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");
        pane.BeginEdit();

        Press(pane.Box, Escape, 53);

        Assert.Null(pane.Editing);
        Assert.Equal(string.Empty, pane.Draft);
        Assert.Equal("First thought", presenter.CommentsOn("a").Single(c => c.Id == "n1").Content);
        Assert.Equal("⌘↩ to post", pane.Hint);
    }

    [AppKitFact]
    public void Esc_in_the_list_leaves_an_edit_in_the_box_alone()
    {
        // Only the box, where the edit's being typed, gives it up: from anywhere else it would go
        // without the user seeing it go.
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");
        pane.BeginEdit();
        pane.Box.InsertText(new NSString(", rewritten"), new NSRange(NSRange.NotFound, 0));

        Press(pane.List, Escape, 53);

        Assert.Equal("n1", pane.Editing);
        Assert.Equal("First thought, rewritten", pane.Draft);
    }

    [AppKitFact]
    public void A_reply_typed_on_one_task_stays_with_it_when_the_list_moves_on()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        pane.Box.Value = "For a only";

        pane.Show(TaskSubject(presenter, "c"));
        Assert.Equal(string.Empty, pane.Draft);
        pane.Send(pane.Draft);
        Assert.Empty(presenter.CommentsOn("c"));

        pane.Show(TaskSubject(presenter, "a"));
        Assert.Equal("For a only", pane.Draft);
    }

    [AppKitFact]
    public void Moving_to_another_task_gives_up_an_edit_rather_than_aiming_it_there()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");
        pane.BeginEdit();

        pane.Show(TaskSubject(presenter, "c"));

        Assert.Null(pane.Editing);
        Assert.Equal(string.Empty, pane.Draft);
    }

    [AppKitFact]
    public void Delete_asks_first_and_nothing_goes_until_it_is_agreed_to()
    {
        var asked = new List<(SidebarCommands.Question Question, Action Go)>();
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Confirm = (question, go) => asked.Add((question, go));
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");

        Press(pane.List, "\u007f", 51);

        var (question, agreed) = Assert.Single(asked);
        Assert.Equal("Delete this comment?", question.Title);
        Assert.Contains("no undelete", question.Detail);
        Assert.Equal(2, presenter.CommentsOn("a").Count);

        agreed();

        Assert.DoesNotContain(presenter.CommentsOn("a"), c => c.Id == "n1");
        Assert.DoesNotContain(pane.Comments, c => c.Id == "n1");
    }

    [AppKitFact]
    public async Task With_the_token_turned_away_the_conversation_is_read_only()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var asked = 0;
        pane.Confirm = (_, _) => asked++;

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));
        pane.Show(TaskSubject(presenter, "a"));
        pane.Select("n1");

        Assert.False(pane.CanComment);
        Press(pane.List, "\u007f", 51);
        Press(pane.List, "\r", 36);

        // And from the menu, which reaches the pane without the list's own check.
        pane.Delete("n1");
        Assert.Equal(0, asked);
        Assert.Null(pane.Editing);

        // Reading a file is still reading.
        pane.Select("n2");
        var menu = pane.OpenRowMenu()!;
        Assert.True(Item(menu, "Open Attachment").Enabled);
        Assert.False(Item(menu, "Edit Comment").Enabled);
        Assert.False(Item(menu, "Delete Comment…").Enabled);
        Assert.False(Item(menu, "Remove Attachment…").Enabled);
    }

    [AppKitFact]
    public void The_row_menu_offers_files_only_on_a_comment_with_one()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "a"));

        pane.Select("n1");
        var plain = pane.OpenRowMenu()!;
        Assert.True(Item(plain, "Open Attachment").Hidden);
        Assert.True(Item(plain, "Edit Comment").Enabled);

        pane.Select("n2");
        var filed = pane.OpenRowMenu()!;
        Assert.False(Item(filed, "Open Attachment").Hidden);
        Assert.True(Item(filed, "Save to Downloads").Enabled);
    }

    [AppKitFact]
    public void A_file_still_being_processed_cant_be_opened_yet()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        pane.Select("n5");

        var menu = pane.OpenRowMenu()!;

        Assert.False(Item(menu, "Open Attachment").Enabled);
        Assert.False(Item(menu, "Save to Downloads").Enabled);
    }

    // ---- Files ---------------------------------------------------------------------------------

    [AppKitFact]
    public async Task Opening_a_file_fetches_it_and_hands_it_on()
    {
        var api = new FakeApi { FileBytes = [1, 2, 3, 4] };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var opened = new List<string>();
        pane.OpenFile = path => { opened.Add(path); return true; };
        pane.Show(TaskSubject(presenter, "a"));

        await pane.OpenAttachmentAsync("n2");

        var path = Assert.Single(opened);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(path));
        Assert.Equal(["https://files.todoist.test/a.pdf"], api.Downloaded);
        Assert.False(pane.Transferring);
        Assert.Equal("⌘↩ to post", pane.Hint);
    }

    [AppKitFact]
    public async Task A_file_that_runs_something_is_asked_about_before_its_opened()
    {
        var api = new FakeApi { FileBytes = [1, 2, 3, 4] };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var opened = new List<string>();
        var asked = new List<(SidebarCommands.Question Question, Action Go)>();
        pane.OpenFile = path => { opened.Add(path); return true; };
        pane.Confirm = (question, go) => asked.Add((question, go));
        pane.Show(TaskSubject(presenter, "b"));

        await pane.OpenAttachmentAsync("n4");

        var (question, agreed) = Assert.Single(asked);
        Assert.Equal("Open “setup.pkg”?", question.Title);
        Assert.Empty(opened);

        agreed();
        Assert.Single(opened);
    }

    [AppKitFact]
    public async Task A_file_that_cant_be_had_says_so_rather_than_nothing()
    {
        // No bytes on the server: what being offline looks like from here.
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var told = new List<string>();
        var opened = 0;
        pane.Tell = (message, _) => told.Add(message);
        pane.OpenFile = _ => { opened++; return true; };
        pane.Show(TaskSubject(presenter, "a"));

        await pane.OpenAttachmentAsync("n2");

        Assert.Single(told);
        Assert.Equal(0, opened);
        Assert.False(pane.Transferring);
    }

    [AppKitFact]
    public async Task Saving_a_file_puts_a_copy_in_Downloads_and_has_Finder_show_it()
    {
        var api = new FakeApi { FileBytes = [9, 9] };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var downloads = Directory.CreateDirectory(Path.Combine(_folder, "Downloads")).FullName;
        var said = new List<string>();
        var shown = new List<string>();
        pane.DownloadsFolder = () => downloads;
        pane.Say = said.Add;
        pane.ShowInFinder = shown.Add;
        pane.Show(TaskSubject(presenter, "a"));

        await pane.SaveAttachmentAsync("n2");

        var copy = Path.Combine(downloads, "a.pdf");
        Assert.Equal([9, 9], File.ReadAllBytes(copy));
        Assert.Equal(["Saved a.pdf to Downloads."], said);
        Assert.Equal([copy], shown);
    }

    [AppKitFact]
    public async Task Finder_is_left_alone_when_the_setting_says_so()
    {
        var api = new FakeApi { FileBytes = [9, 9] };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var downloads = Directory.CreateDirectory(Path.Combine(_folder, "Downloads")).FullName;
        var shown = 0;
        pane.DownloadsFolder = () => downloads;
        pane.ShowAfterDownloading = () => false;
        pane.ShowInFinder = _ => shown++;
        pane.Show(TaskSubject(presenter, "a"));

        await pane.SaveAttachmentAsync("n2");

        Assert.True(File.Exists(Path.Combine(downloads, "a.pdf")));
        Assert.Equal(0, shown);
    }

    [AppKitFact]
    public async Task Attaching_a_file_posts_it_with_whats_in_the_box()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var file = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(file, "hello");
        pane.Show(TaskSubject(presenter, "c"));
        pane.Box.Value = "The notes";

        await pane.AttachAsync(file);

        var posted = presenter.CommentsOn("c").Single();
        Assert.Equal("The notes", posted.Content);
        Assert.Equal("notes.txt", posted.AttachmentName);
        Assert.Equal("hello"u8.ToArray(), Assert.Single(api.Uploaded));
        Assert.Equal(string.Empty, pane.Draft);
        Assert.True(pane.CanAttach);
    }

    [AppKitFact]
    public async Task A_file_over_the_plans_limit_is_turned_down_before_it_is_sent()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api, planLimits: """{"current":{"plan_name":"free","upload_limit_mb":1}}""");
        using var _ = window;
        var told = new List<string>();
        pane.Tell = (message, _) => told.Add(message);
        var file = Path.Combine(_folder, "big.bin");
        File.WriteAllBytes(file, new byte[2 * 1024 * 1024]);
        pane.Show(TaskSubject(presenter, "c"));

        await pane.AttachAsync(file);

        Assert.Empty(api.Uploaded);
        Assert.Equal(["big.bin is 2 MB, and this Todoist plan takes files up to 1 MB."], told);
        Assert.Empty(presenter.CommentsOn("c"));
    }

    [AppKitFact]
    public async Task A_file_for_a_workspaces_task_is_held_to_the_workspaces_limit()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(
            api,
            planLimits: """{"current":{"plan_name":"pro","upload_limit_mb":25}}""",
            more: store =>
            {
                store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Team","limits":{"current":{"upload_limit_mb":1}}}""");
                store.PutResource("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}""");
                store.PutResource("items", "w", """{"id":"w","content":"Plan it","project_id":"w1"}""");
            });
        using var _ = window;
        var told = new List<string>();
        pane.Tell = (message, _) => told.Add(message);
        var file = Path.Combine(_folder, "big.bin");
        File.WriteAllBytes(file, new byte[2 * 1024 * 1024]);
        pane.Show(TaskSubject(presenter, "w"));

        await pane.AttachAsync(file);

        Assert.Empty(api.Uploaded);
        Assert.Equal(["big.bin is 2 MB, and this project's workspace takes files up to 1 MB."], told);
    }

    [AppKitFact]
    public async Task An_upload_that_fails_posts_nothing_and_keeps_the_words()
    {
        var api = new FakeApi { TransferThrow = new TodoistNetworkException("no route") };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var told = new List<(string Message, string Detail)>();
        pane.Tell = (message, detail) => told.Add((message, detail));
        var file = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(file, "hello");
        pane.Show(TaskSubject(presenter, "c"));
        pane.Box.Value = "The notes";

        await pane.AttachAsync(file);

        Assert.Empty(presenter.CommentsOn("c"));
        Assert.Equal("The notes", pane.Draft);
        var (message, detail) = Assert.Single(told);
        Assert.StartsWith("notes.txt couldn't be uploaded", message);
        Assert.Equal("no route", detail);
        Assert.False(pane.Transferring);
    }

    [AppKitFact]
    public async Task While_a_file_goes_up_the_box_is_held_as_it_was()
    {
        var hold = new TaskCompletionSource();
        var api = new FakeApi { TransferHold = hold.Task };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var file = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(file, "hello");
        pane.Show(TaskSubject(presenter, "a"));
        pane.Box.Value = "The notes";

        var going = pane.AttachAsync(file);

        // ⌘↩ meanwhile would post the same words a second time, and an edit loaded now would be
        // cleared when the upload lands.
        Assert.False(pane.BoxEditable);
        pane.Send("The notes");
        pane.Select("n1");
        pane.BeginEdit();
        Assert.Null(pane.Editing);
        Assert.False(Item(pane.OpenRowMenu()!, "Edit Comment").Enabled);

        hold.SetResult();
        await going;

        Assert.Single(presenter.CommentsOn("a"), c => c.Content == "The notes");
        Assert.True(pane.BoxEditable);
        Assert.Equal(string.Empty, pane.Draft);
    }

    [AppKitFact]
    public async Task Words_posted_with_a_file_dont_come_back_after_moving_on_while_it_went_up()
    {
        var hold = new TaskCompletionSource();
        var api = new FakeApi { TransferHold = hold.Task };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var file = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(file, "hello");
        pane.Show(TaskSubject(presenter, "a"));
        pane.Box.Value = "The notes";

        var going = pane.AttachAsync(file);
        pane.Show(TaskSubject(presenter, "c"));
        hold.SetResult();
        await going;

        pane.Show(TaskSubject(presenter, "a"));

        Assert.Single(presenter.CommentsOn("a"), c => c.Content == "The notes");
        Assert.Equal(string.Empty, pane.Draft);
    }

    [AppKitFact]
    public async Task Removing_a_file_is_one_transfer_like_the_others()
    {
        var hold = new TaskCompletionSource();
        var api = new FakeApi { TransferHold = hold.Task, FileBytes = [1] };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var opened = 0;
        pane.OpenFile = _ => { opened++; return true; };
        pane.Show(TaskSubject(presenter, "b"));

        var removing = pane.DetachAsync("n4");

        Assert.True(pane.Transferring);
        Assert.StartsWith("Removing setup.pkg", pane.Hint);
        Assert.False(pane.CanAttach);
        await pane.OpenAttachmentAsync("n4");
        Assert.Equal(0, opened);

        hold.SetResult();
        await removing;

        Assert.False(pane.Transferring);
        Assert.True(pane.CanAttach);
    }

    [AppKitFact]
    public async Task A_file_agreed_to_go_after_the_token_was_turned_away_stays()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var asked = new List<Action>();
        pane.Confirm = (_, go) => asked.Add(go);
        pane.Show(TaskSubject(presenter, "a"));
        pane.Detach("n2");

        // Turned away while the question was up.
        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));
        var told = new List<string>();
        pane.Tell = (message, _) => told.Add(message);
        Assert.Single(asked)();
        Assert.True(pane.WaitForTransfers(TimeSpan.FromSeconds(5)));

        // Turned down here, quietly, as the pane goes read-only, rather than by the presenter.
        Assert.Empty(told);
        Assert.False(pane.CanComment);
        Assert.NotNull(presenter.CommentsOn("a").Single(c => c.Id == "n2").Attachment);
        Assert.Empty(api.DeletedUploads);
    }

    [AppKitFact]
    public void Stopping_the_pane_stops_a_file_being_taken_off_and_says_nothing_after()
    {
        // As the window goes, or the account's let go of: the upload's delete isn't carried across
        // to whatever comes next.
        var api = new FakeApi { TransferHold = new TaskCompletionSource().Task };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var told = new List<string>();
        pane.Tell = (message, _) => told.Add(message);
        pane.Confirm = (_, go) => go();
        pane.Show(TaskSubject(presenter, "a"));
        pane.Detach("n2");
        Assert.True(pane.Transferring);

        pane.Stop();

        Assert.True(pane.WaitForTransfers(TimeSpan.FromSeconds(5)));
        Assert.Empty(told);
    }

    [AppKitFact]
    public void Stopping_the_pane_calls_off_an_upload_and_nothing_is_posted()
    {
        var api = new FakeApi { TransferHold = new TaskCompletionSource().Task };
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var told = new List<string>();
        var file = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(file, "hello");
        pane.Tell = (message, _) => told.Add(message);
        pane.PickFile = picked => picked(file);
        pane.Show(TaskSubject(presenter, "c"));
        pane.Box.Value = "The notes";
        pane.Attach();
        Assert.True(pane.Transferring);

        pane.Stop();

        Assert.True(pane.WaitForTransfers(TimeSpan.FromSeconds(5)));
        Assert.Empty(presenter.CommentsOn("c"));
        Assert.Empty(told);
    }

    [AppKitFact]
    public async Task Removing_a_file_asks_then_takes_it_off_and_deletes_the_upload()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        var asked = new List<(SidebarCommands.Question Question, Action Go)>();
        pane.Confirm = (question, go) => asked.Add((question, go));
        pane.Show(TaskSubject(presenter, "a"));

        pane.Detach("n2");

        var (question, _) = Assert.Single(asked);
        Assert.Equal("Remove “a.pdf” from this comment?", question.Title);
        Assert.NotNull(presenter.CommentsOn("a").Single(c => c.Id == "n2").Attachment);

        await pane.DetachAsync("n2");

        var kept = presenter.CommentsOn("a").Single(c => c.Id == "n2");
        Assert.Null(kept.Attachment);
        Assert.Equal("see attached", kept.Content);
        Assert.Equal(["https://files.todoist.test/a.pdf"], api.DeletedUploads);
    }

    // ---- The inspector -------------------------------------------------------------------------

    [AppKitFact]
    public void The_switch_says_how_many_comments_there_are_and_nothing_for_none()
    {
        var (inspector, presenter, window) = Inspector();
        using var _ = window;

        inspector.Show(TaskSubject(presenter, "a"));
        Assert.Equal("Comments (2)", inspector.CommentsLabel);

        inspector.Show(TaskSubject(presenter, "c"));
        Assert.Equal("Comments", inspector.CommentsLabel);
    }

    [AppKitFact]
    public void Going_to_the_comments_saves_what_was_being_written_in_the_description()
    {
        var (inspector, presenter, window) = Inspector();
        using var _ = window;
        inspector.Show(TaskSubject(presenter, "c"));
        var description = inspector.DescriptionPane;
        description.BeginWriting();
        window.MakeFirstResponder(description.Editor);
        description.Editor.InsertText(new NSString("Plan it"), new NSRange(NSRange.NotFound, 0));

        inspector.ShowHalf(comments: true);

        Assert.Equal("Plan it", presenter.DescriptionOf(SubjectKind.Task, "c"));
        Assert.False(description.Writing);
        Assert.True(inspector.ShowingComments);
    }

    [AppKitFact]
    public void Coming_back_from_the_comments_finds_the_rendering_as_putting_the_inspector_away_does()
    {
        // Nothing written opens on the markdown without the keyboard, so nothing leaving it would
        // put the rendering back.
        var (inspector, presenter, window) = Inspector();
        using var _ = window;
        inspector.Show(TaskSubject(presenter, "c"));
        Assert.True(inspector.DescriptionPane.Writing);

        inspector.ShowHalf(comments: true);
        inspector.ShowHalf(comments: false);

        Assert.False(inspector.DescriptionPane.Writing);
        Assert.Equal("No description. Press Return to write one.", inspector.DescriptionPane.Note);
    }

    [AppKitFact]
    public void From_the_menu_the_keyboard_stays_in_the_list()
    {
        var (window, presenter) = Window();
        using var _ = window;
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        window.Window.MakeFirstResponder(window.ListFocusForTest);

        window.ViewHalf(comments: true, animate: false);

        Assert.True(window.DescriptionShown);
        Assert.True(window.Inspector.ShowingComments);
        Assert.Same(window.ListFocusForTest, window.Window.FirstResponder);

        window.ViewHalf(comments: false, animate: false);
        window.ToggleInspectorForTest();
    }

    [AppKitFact]
    public void The_keyboard_in_the_half_going_behind_goes_to_the_half_coming_forward()
    {
        var (window, presenter) = Window();
        using var _ = window;
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        window.ViewHalf(comments: false, animate: false);
        window.DescriptionPane.BeginWriting();
        Assert.Same(window.DescriptionPane.Editor, window.Window.FirstResponder);

        window.ViewHalf(comments: true, animate: false);

        Assert.Same(window.CommentsPane.FocusView, window.Window.FirstResponder);

        window.ViewHalf(comments: false, animate: false);
        window.ToggleInspectorForTest();
    }

    [AppKitFact]
    public void Clicking_the_switch_to_the_comments_takes_the_keyboard_to_the_box()
    {
        var (window, presenter) = Window();
        using var _ = window;
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        window.ViewHalf(comments: false, animate: false);
        window.Window.MakeFirstResponder(window.ListFocusForTest);

        window.ViewHalf(comments: true, clicked: true, animate: false);

        Assert.Same(window.CommentsPane.Box, window.Window.FirstResponder);

        window.ViewHalf(comments: false, animate: false);
        window.ToggleInspectorForTest();
    }

    [AppKitFact]
    public void Letting_go_of_the_account_waits_for_an_upload_to_have_stopped()
    {
        // Without the wait the upload's answer comes back after the account has gone, and posts on
        // whatever the engine holds by then.
        var api = new FakeApi { TransferHold = new TaskCompletionSource().Task };
        var (presenter, engine, secrets) = FakeAccount.Session(api, prepare: store => Prepare(store, null), attachments: Path.Combine(_folder, "cache"));
        var scheduler = new SyncScheduler(_ => Task.CompletedTask);
        using var window = new MainWindowController(presenter, scheduler, new AuthPresenter(api, secrets), new RecordingLog(), _ => { });
        var file = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(file, "hello");
        var pane = window.CommentsPane;
        pane.PickFile = picked => picked(file);
        _ = pane.View;
        pane.Showing = true;
        pane.Show(TaskSubject(presenter, "c"));
        pane.Attach();
        Assert.True(pane.Transferring);

        Assert.True(AccountChange.Stop(window, engine, scheduler, presenter, TimeSpan.FromSeconds(5)));

        Assert.False(pane.Transferring);
        Assert.Empty(presenter.CommentsOn("c"));
    }

    [AppKitFact]
    public void Dragging_the_inspector_shut_puts_it_away_as_the_menu_does()
    {
        var (window, presenter) = Window();
        using var _ = window;
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        window.ViewHalf(comments: false, animate: false);
        var description = window.DescriptionPane;
        description.BeginWriting();
        description.Editor.InsertText(new NSString("About work"), new NSRange(NSRange.NotFound, 0));

        window.DragInspectorShutForTest();

        Assert.Same(window.ListFocusForTest, window.Window.FirstResponder);
        Assert.Equal("About work", presenter.DescriptionOf(SubjectKind.Project, "p1"));
        Assert.False(description.Writing);
    }

    [AppKitFact]
    public void The_View_menu_has_the_inspectors_keys()
    {
        var view = MainMenu.Build().Items.Single(i => i.Submenu?.Title == "View").Submenu!;

        var toggle = view.Items.Single(i => i.Action?.Name == MainWindowController.ToggleInspector);
        var comments = view.Items.Single(i => i.Action?.Name == MainWindowController.ShowComments);

        Assert.Equal("i", toggle.KeyEquivalent);
        Assert.Equal("2", comments.KeyEquivalent);
        Assert.Equal(
            NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask | NSEventModifierMask.ControlKeyMask,
            comments.KeyEquivalentModifierMask);
    }

    [AppKitFact]
    public void The_View_menu_ticks_the_half_in_front_and_names_the_inspector_for_what_it_will_do()
    {
        var (window, presenter) = Window();
        using var _ = window;
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        var view = MainMenu.Build().Items.Single(i => i.Submenu?.Title == "View").Submenu!;
        var toggle = view.Items.Single(i => i.Action?.Name == MainWindowController.ToggleInspector);
        var description = view.Items.Single(i => i.Action?.Name == MainWindowController.ShowDescription);
        var comments = view.Items.Single(i => i.Action?.Name == MainWindowController.ShowComments);

        void Validate()
        {
            foreach (var item in new[] { toggle, description, comments })
                window.ValidateForTest(item);
        }

        // The split's layout is saved under its name and read by the next window, so one left open
        // by an earlier test is put away first.
        if (window.DescriptionShown)
            window.ToggleInspectorForTest();

        // Shut: nothing's in front.
        Validate();
        Assert.Equal("Show Inspector", toggle.Title);
        Assert.Equal(NSCellStateValue.Off, description.State);
        Assert.Equal(NSCellStateValue.Off, comments.State);

        window.ViewHalf(comments: true, animate: false);
        Validate();
        Assert.Equal("Hide Inspector", toggle.Title);
        Assert.Equal(NSCellStateValue.Off, description.State);
        Assert.Equal(NSCellStateValue.On, comments.State);

        window.ViewHalf(comments: false, animate: false);
        Validate();
        Assert.Equal(NSCellStateValue.On, description.State);
        Assert.Equal(NSCellStateValue.Off, comments.State);

        window.ToggleInspectorForTest();
    }

    [AppKitFact]
    public void Shut_the_inspector_neither_reads_the_comments_in_nor_loses_the_place()
    {
        var (window, presenter) = Window();
        using var _ = window;
        presenter.Select(ViewSelection.OfProject("p1"));
        presenter.AddComment("p1", "Second about it");
        window.RenderForTest();
        window.ViewHalf(comments: true, animate: false);
        var pane = window.CommentsPane;
        pane.Select("pn1");

        window.ToggleInspectorForTest();
        presenter.AddComment("p1", "Third about it");
        window.RenderForTest();
        Assert.Equal(2, pane.Comments.Count);

        window.ToggleInspectorForTest();

        Assert.Equal(3, pane.Comments.Count);
        Assert.Equal("pn1", pane.SelectedId);

        window.ViewHalf(comments: false, animate: false);
        window.ToggleInspectorForTest();
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private const string Escape = "\u001b";

    /// <summary>
    /// The fake account with comments: two on "a", the second with a file; a file still being
    /// processed and an installer on "b"; one on the project; none on "c". The pane in a window,
    /// showing.
    /// </summary>
    private (CommentsPane Pane, MainPresenter Presenter, NSWindow Window) Pane(FakeApi? api = null, string? planLimits = null, Action<InMemorySnapshotStore>? more = null)
    {
        var presenter = Presenter(api, planLimits, more);
        var pane = new CommentsPane(presenter, FakeAccount.Commands(presenter).Guarded);
        var window = new NSWindow(new CGRect(0, 0, 360, 480), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false)
        {
            ContentViewController = pane,
        };

        pane.Showing = true;
        return (pane, presenter, window);
    }

    private (DetailPane Inspector, MainPresenter Presenter, NSWindow Window) Inspector()
    {
        var presenter = Presenter(null, null);
        var inspector = new DetailPane(presenter, FakeAccount.Commands(presenter).Guarded);
        var window = new NSWindow(new CGRect(0, 0, 360, 480), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false)
        {
            ContentViewController = inspector,
        };

        return (inspector, presenter, window);
    }

    private (MainWindowController Window, MainPresenter Presenter) Window()
    {
        var presenter = Presenter(null, null);
        var window = new MainWindowController(
            presenter,
            new SyncScheduler(_ => Task.CompletedTask),
            new AuthPresenter(new FakeApi(), new FakeSecrets { Stored = "tok" }),
            new RecordingLog(),
            _ => { });

        return (window, presenter);
    }

    private MainPresenter Presenter(FakeApi? api, string? planLimits, Action<InMemorySnapshotStore>? more = null) => FakeAccount.Presenter(
        api,
        attachments: Path.Combine(_folder, "cache"),
        prepare: store =>
        {
            Prepare(store, planLimits);
            more?.Invoke(store);
        });

    private static void Prepare(InMemorySnapshotStore store, string? planLimits)
        {
            // Whose account it is, so a token taken back for it goes on with the cache.
            store.PutResource("user", "user", """{"id":"u1"}""");
            if (planLimits is not null)
                store.PutResource("user_plan_limits", "user_plan_limits", planLimits);

            store.PutResource("items", "c", """{"id":"c","content":"Plan the week","project_id":"p1","child_order":3}""");
            store.PutResource("notes", "n1", """{"id":"n1","item_id":"a","content":"First thought","posted_at":"2026-07-30T09:00:00Z"}""");
            store.PutResource("notes", "n2", """{"id":"n2","item_id":"a","content":"see attached","posted_at":"2026-07-30T10:00:00Z","file_attachment":{"file_name":"a.pdf","file_size":2048,"file_url":"https://files.todoist.test/a.pdf","upload_state":"completed"}}""");
            store.PutResource("notes", "n4", """{"id":"n4","item_id":"b","content":"","posted_at":"2026-07-30T11:00:00Z","file_attachment":{"file_name":"setup.pkg","file_size":4,"file_url":"https://files.todoist.test/setup.pkg","upload_state":"completed"}}""");
            store.PutResource("notes", "n5", """{"id":"n5","item_id":"b","content":"coming","posted_at":"2026-07-30T12:00:00Z","file_attachment":{"file_name":"movie.mov","file_url":"","upload_state":"pending"}}""");
            store.PutResource("project_notes", "pn1", """{"id":"pn1","project_id":"p1","content":"About the project","posted_at":"2026-07-29T09:00:00Z"}""");
        }

    private static PanelSubject TaskSubject(MainPresenter presenter, string id)
        => PanelSubject.Of(presenter.Rows.First(r => r.Id == id), null, 1);

    private static NSMenuItem Item(NSMenu menu, string title) => menu.Items.Single(i => i.Title == title);

    private static NSEvent Key(NSWindow window, string characters, ushort keyCode, NSEventModifierMask modifiers = 0)
        => NSEvent.KeyEvent(NSEventType.KeyDown, CGPoint.Empty, modifiers, 0, window.WindowNumber, null!, characters, characters, false, keyCode)!;

    /// <summary>Presses a key in a view, as the keyboard does, so it goes through the view's own handling.</summary>
    private static void Press(NSView view, string characters, ushort keyCode)
    {
        view.Window!.MakeFirstResponder(view);
        view.KeyDown(Key(view.Window, characters, keyCode));
    }
}
