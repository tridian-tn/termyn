using CoreGraphics;
using Termyn.Core.Api;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// The description pane: how a description is drawn and typed, which task or project it follows,
/// and when what's typed is written — and when a sync may not replace it.
/// </summary>
public class DescriptionPaneTests
{
    // ---- Drawing -------------------------------------------------------------------------------

    [AppKitFact]
    public void The_rendering_reads_as_written_with_bold_and_a_link_that_goes_somewhere()
    {
        var text = MarkdownText.Rendered(MarkdownRendering.Of("Call **now** at [Todoist](https://todoist.com)"), inert: false);

        Assert.StartsWith("Call now at Todoist", text.Value);

        var bold = (NSFont)text.GetAttribute(NSStringAttributeKey.Font, text.Value!.IndexOf("now", StringComparison.Ordinal), out _)!;
        Assert.True(bold.FontDescriptor!.SymbolicTraits.HasFlag(NSFontSymbolicTraits.BoldTrait));

        var link = text.GetAttribute(NSStringAttributeKey.Link, text.Value!.IndexOf("Todoist", StringComparison.Ordinal), out _);
        Assert.Equal("https://todoist.com", (link as NSUrl)?.AbsoluteString?.TrimEnd('/'));
    }

    [AppKitFact]
    public void A_heading_being_typed_is_larger_and_its_hash_is_quiet()
    {
        var storage = new NSTextStorage("# Plan\nbody");

        MarkdownText.Highlight(storage);

        var heading = (NSFont)storage.GetAttribute(NSStringAttributeKey.Font, 2, out _)!;
        var body = (NSFont)storage.GetAttribute(NSStringAttributeKey.Font, 8, out _)!;
        Assert.True(heading.PointSize > body.PointSize);
        Assert.Equal(NSColor.SecondaryLabel, storage.GetAttribute(NSStringAttributeKey.ForegroundColor, 0, out _));
        Assert.Equal("# Plan\nbody", storage.Value);
    }

    // ---- What it's on --------------------------------------------------------------------------

    [AppKitFact]
    public void A_task_with_a_description_opens_on_its_rendering_headed_with_its_name()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;

        pane.Show(TaskSubject(presenter, "c"));

        Assert.False(pane.Writing);
        Assert.StartsWith("Plan the week ahead", pane.Reading);
        Assert.Equal("Task: Plan the week", pane.Heading);
        Assert.Equal(string.Empty, pane.Note);
    }

    [AppKitFact]
    public void A_task_with_nothing_written_opens_ready_to_write()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;

        pane.Show(TaskSubject(presenter, "b"));

        Assert.True(pane.Writing);
        Assert.Equal(string.Empty, pane.Markdown);
    }

    [AppKitFact]
    public void Nothing_selected_says_what_to_select()
    {
        var (pane, _, window) = Pane();
        using var __ = window;

        pane.Show(PanelSubject.None);

        Assert.Equal("Select a task or a project to see its description.", pane.Note);
        Assert.False(pane.Editor.Editable);
    }

    [AppKitFact]
    public void The_inbox_says_Todoist_keeps_nothing_there_and_takes_no_typing()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        var inbox = presenter.Sidebar.First(n => n.Kind == SidebarKind.Project && n.Id == "in");

        pane.Show(PanelSubject.Of(null, inbox));

        Assert.Equal("Todoist keeps no description on the Inbox.", pane.Note);
        Assert.False(pane.Editor.Editable);
    }

    // ---- Writing -------------------------------------------------------------------------------

    [AppKitFact]
    public void Return_over_the_rendering_opens_the_markdown_where_the_reading_was()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "c"));

        // "week" in the rendering is after "Plan the ", and after "**Plan** the " in the markdown.
        pane.BeginWriting("Plan the ".Length);

        Assert.True(pane.Writing);
        Assert.Equal("**Plan** the ".Length, (int)pane.Editor.SelectedRange.Location);
    }

    [AppKitFact]
    public void What_is_typed_is_written_when_Esc_puts_the_rendering_back()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));

        Type(pane, window, "Check the **boiler**");
        Press(pane.Editor, Escape, keyCode: 53);

        Assert.False(pane.Writing);
        Assert.Equal("Check the **boiler**", presenter.DescriptionOf(SubjectKind.Task, "b"));
        Assert.StartsWith("Check the boiler", pane.Reading);
    }

    [AppKitFact]
    public void Moving_to_another_task_writes_what_was_typed_into_the_last()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        Type(pane, window, "Half a thought");

        pane.Show(TaskSubject(presenter, "c"));

        Assert.Equal("Half a thought", presenter.DescriptionOf(SubjectKind.Task, "b"));
        Assert.StartsWith("Plan the week ahead", pane.Reading);
    }

    [AppKitFact]
    public void Opening_another_description_leaves_nothing_of_the_last_to_undo()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        Type(pane, window, "Typed here");

        pane.Show(TaskSubject(presenter, "c"));

        Assert.False(pane.Undo.CanUndo);
    }

    [AppKitFact]
    public void What_an_input_method_is_composing_is_left_unstyled_until_it_is_committed()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        pane.BeginWriting();
        window.MakeFirstResponder(pane.Editor);
        var before = pane.Highlights;

        pane.Editor.SetMarkedText(new NSString("かん"), new NSRange(2, 0));

        // Said as an input method's typing says it, which marking from here doesn't on its own.
        NSNotificationCenter.DefaultCenter.PostNotificationName(NSText.DidChangeNotification, pane.Editor);

        Assert.True(pane.Editor.HasMarkedText);
        Assert.Equal(before, pane.Highlights);

        pane.Editor.InsertText(new NSString("漢"), new NSRange(NSRange.NotFound, 0));

        Assert.False(pane.Editor.HasMarkedText);
        Assert.Equal(before + 1, pane.Highlights);
    }

    [AppKitFact]
    public void Esc_on_an_empty_description_says_how_to_start_one()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));

        pane.EndWriting();

        Assert.Equal("No description. Press Return to write one.", pane.Note);
    }

    [AppKitFact]
    public void Another_description_opens_at_its_top()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "c"));
        pane.Editor.SelectedRange = new NSRange(pane.Editor.Value.Length, 0);

        pane.Show(TaskSubject(presenter, "b"));
        pane.Show(TaskSubject(presenter, "c"));

        Assert.Equal(0, (int)pane.Editor.SelectedRange.Location);
    }

    [AppKitFact]
    public void Clicking_away_puts_the_rendering_back_and_writes_what_was_typed()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        Type(pane, window, "Left by clicking away");

        window.MakeFirstResponder(null);

        Assert.False(pane.Writing);
        Assert.Equal("Left by clicking away", presenter.DescriptionOf(SubjectKind.Task, "b"));
    }

    // ---- What a sync may and mayn't do ---------------------------------------------------------

    [AppKitFact]
    public void A_change_made_elsewhere_is_shown_while_nothing_is_being_typed()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "c"));

        presenter.SetDescription(SubjectKind.Task, "c", "Changed on the web");
        pane.Show(TaskSubject(presenter, "c"));

        Assert.StartsWith("Changed on the web", pane.Reading);
    }

    [AppKitFact]
    public void A_change_made_elsewhere_doesnt_land_on_top_of_what_is_being_typed()
    {
        var (pane, presenter, window) = Pane();
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        Type(pane, window, "Mine, not saved yet");

        presenter.SetDescription(SubjectKind.Task, "b", "Changed on the web");
        pane.Show(TaskSubject(presenter, "b"));

        Assert.Equal("Mine, not saved yet", pane.Markdown);
    }

    [AppKitFact]
    public async Task With_the_token_turned_away_nothing_is_written_and_nothing_can_be_typed()
    {
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        Type(pane, window, "Before it went");

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));
        pane.Show(TaskSubject(presenter, "b"));
        pane.Save();

        Assert.False(pane.Editor.Editable);
        Assert.Equal(string.Empty, presenter.DescriptionOf(SubjectKind.Task, "b"));
        Assert.Equal("Before it went", pane.Markdown);
    }

    [AppKitFact]
    public async Task What_was_typed_before_the_token_went_is_written_once_it_comes_back()
    {
        // Nothing else would write it: the markdown went off the screen when it turned read-only.
        var api = new FakeApi();
        var (pane, presenter, window) = Pane(api);
        using var _ = window;
        pane.Show(TaskSubject(presenter, "b"));
        Type(pane, window, "Typed before it went");

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));
        pane.Show(TaskSubject(presenter, "b"));
        api.Throw = null;

        presenter.Reconnect("new", "u1");
        pane.Show(TaskSubject(presenter, "b"));

        Assert.Equal("Typed before it went", presenter.DescriptionOf(SubjectKind.Task, "b"));
    }

    [AppKitFact]
    public async Task What_was_being_typed_when_the_role_dropped_is_kept_and_written_if_it_comes_back()
    {
        var api = new FakeApi();
        var presenter = FakeAccount.Presenter(api, prepare: store =>
        {
            store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
            store.PutResource("projects", "w", """{"id":"w","name":"Team","workspace_id":"ws","role":"EDIT_ONLY"}""");
            store.PutResource("items", "t", """{"id":"t","content":"Theirs","project_id":"w","child_order":1}""");
        });
        var said = new List<string>();
        var pane = new DescriptionPane(presenter, new TaskCommands(presenter, new RecordingLog(), said.Add).Guarded);
        using var window = new NSWindow(new CGRect(0, 0, 360, 480), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false)
        {
            ContentViewController = pane,
        };
        pane.Show(TaskSubject(presenter, "t"));
        Type(pane, window, "Half a sentence");

        await Become("COMPLETE_ONLY");
        pane.Show(TaskSubject(presenter, "t"));
        Assert.False(pane.Editor.Editable);
        pane.Save();
        pane.Show(TaskSubject(presenter, "t"));

        Assert.Contains("Your role in Team doesn't let you change its tasks or sections.", said);
        Assert.Equal("Half a sentence", pane.Markdown);

        pane.Show(TaskSubject(presenter, "a"));
        Assert.Equal(string.Empty, pane.Markdown);
        pane.Show(TaskSubject(presenter, "t"));
        Assert.Equal("Half a sentence", pane.Markdown);
        Assert.Equal(string.Empty, presenter.DescriptionOf(SubjectKind.Task, "t"));

        await Become("EDIT_ONLY");
        pane.Show(TaskSubject(presenter, "t"));
        Assert.Equal("Half a sentence", presenter.DescriptionOf(SubjectKind.Task, "t"));

        async Task Become(string role)
        {
            api.Next = FakeApi.Naming(
                new Dictionary<string, string>(),
                new ResourceChange("projects", "w", false, Json.Object($$"""{"id":"w","name":"Team","workspace_id":"ws","role":"{{role}}"}""")));
            await presenter.SyncAsync(TestContext.Current.CancellationToken);
        }
    }

    // ---- The window ----------------------------------------------------------------------------

    [AppKitFact]
    public void Hiding_the_pane_while_writing_hands_the_keyboard_back_to_the_list()
    {
        var presenter = Presenter();
        using var window = new MainWindowController(
            presenter,
            new SyncScheduler(_ => Task.CompletedTask),
            new AuthPresenter(new FakeApi(), new FakeSecrets { Stored = "tok" }),
            new RecordingLog(),
            _ => { });
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        window.ToggleInspectorForTest();
        window.DescriptionPane.BeginWriting();
        Assert.Same(window.DescriptionPane.Editor, window.Window.FirstResponder);

        window.ToggleInspectorForTest();

        Assert.False(window.DescriptionShown);
        Assert.Same(window.ListFocusForTest, window.Window.FirstResponder);

        // Opened again, it's on the rendering rather than the markdown it was put away in.
        window.ToggleInspectorForTest();
        Assert.False(window.DescriptionPane.Writing);

        // Put away again: the split's layout is saved under its name, and the next window reads it.
        window.ToggleInspectorForTest();
    }

    [AppKitFact]
    public void The_window_puts_the_pane_on_the_task_the_list_is_on()
    {
        var presenter = Presenter();
        using var window = new MainWindowController(
            presenter,
            new SyncScheduler(_ => Task.CompletedTask),
            new AuthPresenter(new FakeApi(), new FakeSecrets { Stored = "tok" }),
            new RecordingLog(),
            _ => { });
        presenter.Select(ViewSelection.OfProject("p1"));

        window.RenderForTest();

        // Nothing picked out in the list yet, so it's about the project the sidebar is on.
        Assert.StartsWith("Project: Work", window.DescriptionPane.Heading);
    }

    [AppKitFact]
    public void Put_away_while_open_on_markdown_it_comes_back_on_the_rendering()
    {
        // The project has no description, so the pane opens on the markdown without the keyboard
        // in it, and there's no leaving it to put the rendering back.
        var presenter = Presenter();
        using var window = new MainWindowController(
            presenter,
            new SyncScheduler(_ => Task.CompletedTask),
            new AuthPresenter(new FakeApi(), new FakeSecrets { Stored = "tok" }),
            new RecordingLog(),
            _ => { });
        presenter.Select(ViewSelection.OfProject("p1"));
        window.RenderForTest();
        window.ToggleInspectorForTest();
        Assert.True(window.DescriptionPane.Writing);

        window.ToggleInspectorForTest();
        window.ToggleInspectorForTest();

        Assert.False(window.DescriptionPane.Writing);
        window.ToggleInspectorForTest();
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>
    /// The fake account, with a description on "c" and none on "b", and an Inbox; the pane in a
    /// window of its own, as it is in the app.
    /// </summary>
    private static (DescriptionPane Pane, MainPresenter Presenter, NSWindow Window) Pane(FakeApi? api = null)
    {
        var presenter = Presenter(api);
        var pane = new DescriptionPane(presenter, FakeAccount.Commands(presenter).Guarded);
        var window = new NSWindow(new CGRect(0, 0, 360, 480), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false)
        {
            ContentViewController = pane,
        };

        return (pane, presenter, window);
    }

    private static MainPresenter Presenter(FakeApi? api = null) => FakeAccount.Presenter(api, prepare: store =>
    {
        // Whose account it is, so a token taken back for it goes on with the cache.
        store.PutResource("user", "user", """{"id":"u1"}""");
        store.PutResource("projects", "in", """{"id":"in","name":"Inbox","is_inbox_project":true,"child_order":0}""");
        store.PutResource("items", "c", """{"id":"c","content":"Plan the week","project_id":"p1","child_order":3,"description":"**Plan** the week ahead"}""");
    });

    private static PanelSubject TaskSubject(MainPresenter presenter, string id)
        => PanelSubject.Of(presenter.Rows.First(r => r.Id == id), null, 1);

    private const string Escape = "\u001b";

    /// <summary>Presses a key in a view, as the keyboard does, so it goes through the view's own handling.</summary>
    private static void Press(NSView view, string characters, ushort keyCode)
    {
        var press = NSEvent.KeyEvent(
            NSEventType.KeyDown,
            CGPoint.Empty,
            0,
            0,
            view.Window!.WindowNumber,
            null!,
            characters,
            characters,
            false,
            keyCode)!;
        view.KeyDown(press);
    }

    /// <summary>Types at the end of the markdown, as keys do, with the keyboard in it.</summary>
    private static void Type(DescriptionPane pane, NSWindow window, string text)
    {
        pane.BeginWriting();
        window.MakeFirstResponder(pane.Editor);
        pane.Editor.SelectedRange = new NSRange(pane.Editor.Value.Length, 0);
        pane.Editor.InsertText(new NSString(text), new NSRange(NSRange.NotFound, 0));
    }
}
