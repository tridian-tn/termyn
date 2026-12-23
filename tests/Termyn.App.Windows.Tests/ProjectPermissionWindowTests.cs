using Termyn.Core.Api;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// The window over a project the account's role limits: that a command reached without a menu says
/// why on the status bar, and opens nothing first.
/// </summary>
public class ProjectPermissionWindowTests
{
    private const string Refusal = "Your role in Team doesn't let you change its tasks or sections.";

    [WinFormsFact]
    public void A_command_the_role_doesnt_allow_says_why_and_asks_nothing()
    {
        using var window = Window("permission-command.json", out var presenter, "mine");
        var asked = false;
        window.AskForDue = (_, _) =>
        {
            asked = true;
            return null;
        };

        window.Run(AppCommand.Due);
        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
        Assert.False(asked);

        TestWindow.StatusLine(window).Text = string.Empty;
        window.Run(AppCommand.Delete);
        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
        Assert.Contains(presenter.Rows, r => r.Id == "mine");
    }

    [WinFormsFact]
    public void Ticking_off_goes_through_for_the_accounts_own_task_and_says_why_for_another()
    {
        using var window = Window("permission-tick.json", out var presenter, "theirs");

        window.Run(AppCommand.ToggleComplete);
        Assert.Equal("In Team you can only complete tasks assigned to you.", TestWindow.StatusLine(window).Text);
        Assert.False(presenter.Rows.Single(r => r.Id == "theirs").Completed);

        var outline = TestWindow.Find<OutlineView>(window);
        outline.SelectedIndices.Clear();
        outline.SelectedIndices.Add(outline.RowOf("mine"));

        window.Run(AppCommand.ToggleComplete);
        Assert.True(presenter.Rows.Single(r => r.Id == "mine").Completed);
    }

    [WinFormsFact]
    public void A_command_over_several_with_one_it_cant_change_says_why_and_changes_none()
    {
        using var window = Window("permission-several.json", out var presenter, "own", "mine");

        window.Run(AppCommand.Priority1);

        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
        Assert.All(presenter.Rows, r => Assert.Equal(Priority.P4, r.Priority));

        // One that asks for something first is refused before it has.
        var asked = false;
        window.AskForDueOfSeveral = (_, _) =>
        {
            asked = true;
            return null;
        };

        TestWindow.StatusLine(window).Text = string.Empty;
        window.Run(AppCommand.Due);
        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
        Assert.False(asked);
    }

    [WinFormsFact]
    public void The_rename_box_doesnt_open_over_a_task_that_cant_be_renamed()
    {
        using var window = Window("permission-rename.json", out _, "mine");
        var outline = TestWindow.Find<OutlineView>(window);

        // As the list's own F2 does it, without going through the command.
        outline.Items[outline.RowOf("mine")].BeginEdit();
        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);

        TestWindow.StatusLine(window).Text = string.Empty;
        outline.Items[outline.RowOf("own")].BeginEdit();
        Assert.Equal(string.Empty, TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void The_menus_grey_what_the_role_doesnt_allow()
    {
        using var window = Window("permission-menus.json", out _, "mine");
        var context = window.NewContext(new SidebarNode(SidebarKind.Project, "w", "Team", 1, "project:w"));

        Assert.False(Commands.StateOf(AppCommand.Rename, context).Enabled);
        Assert.True(Commands.StateOf(AppCommand.ToggleComplete, context).Enabled);
        Assert.False(Commands.StateOf(AppCommand.RenameSelection, context).Enabled);
        Assert.False(Commands.StateOf(AppCommand.NewSection, context).Enabled);
    }

    [WinFormsFact]
    public void A_refusal_is_said_in_its_own_words_and_kept_out_of_the_log()
    {
        var log = new RecordingLog();
        using var window = TestWindow.WithSecrets("permission-log.json", Account(), new FakeSecrets { Stored = "tok" }, log, out var presenter);
        Show(window, presenter);

        // The box on the row, which goes straight to the presenter.
        TestWindow.ClickBoxOf(window, "theirs");

        Assert.Equal("In Team you can only complete tasks assigned to you.", TestWindow.StatusLine(window).Text);
        Assert.DoesNotContain(log.Lines, l => l.StartsWith("ERROR", StringComparison.Ordinal));
    }

    [WinFormsFact]
    public void New_task_over_a_project_that_cant_be_added_to_says_why_and_opens_no_box()
    {
        using var window = Window("permission-new-task.json", out _);

        TestWindow.Click(window, "project:w");
        window.Run(AppCommand.NewTask);
        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
        Assert.False(window.QuickAdd.Visible);

        TestWindow.Click(window, "section:s1");
        TestWindow.StatusLine(window).Text = string.Empty;
        window.Run(AppCommand.NewTask);
        Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
        Assert.False(window.QuickAdd.Visible);
    }

    [WinFormsFact]
    public async Task A_description_being_typed_when_the_role_drops_is_kept_and_written_if_it_comes_back()
    {
        var api = new FakeApi();
        await WithRoles(api, "EDIT_ONLY", async (window, presenter) =>
        {
            window.ShowPanelTab(comments: false);
            var outline = TestWindow.Find<OutlineView>(window);
            var editor = TestWindow.Find<MarkdownEditor>(window);
            outline.SelectId("mine");
            editor.Text = "Half a sentence";

            await Become(presenter, api, "COMPLETE_ONLY");
            Assert.True(editor.ReadOnly);
            Assert.Equal("Half a sentence", editor.Text);

            // Leaving it tries to save it, is refused, and says so. The next refresh doesn't put the
            // account's copy over it.
            TestWindow.StatusLine(window).Text = string.Empty;
            window.ShowPanelTab(comments: true);
            Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
            window.ShowPanelTab(comments: false);
            await presenter.SyncAsync();
            Assert.Equal("Half a sentence", editor.Text);

            outline.SelectId("own");
            Assert.Equal(string.Empty, editor.Text);
            outline.SelectId("mine");
            Assert.Equal("Half a sentence", editor.Text);
            Assert.Equal(string.Empty, presenter.DescriptionOf(SubjectKind.Task, "mine"));

            // Still on it when the role comes back, so nothing's left the box to save it.
            await Become(presenter, api, "EDIT_ONLY");
            Assert.Equal("Half a sentence", presenter.DescriptionOf(SubjectKind.Task, "mine"));
        });
    }

    [WinFormsFact]
    public async Task An_undo_that_leaves_some_of_it_says_why()
    {
        var api = new FakeApi();
        await WithRoles(api, "EDIT_ONLY", async (window, presenter) =>
        {
            var outline = TestWindow.Find<OutlineView>(window);
            outline.SelectedIndices.Add(outline.RowOf("own"));
            outline.SelectedIndices.Add(outline.RowOf("mine"));
            window.Run(AppCommand.Priority1);
            await Become(presenter, api, "COMPLETE_ONLY");

            window.Run(AppCommand.Undo);

            Assert.Equal(Refusal, TestWindow.StatusLine(window).Text);
            Assert.Equal(Priority.P4, presenter.Rows.Single(r => r.Id == "own").Priority);
            Assert.Equal(Priority.P1, presenter.Rows.Single(r => r.Id == "mine").Priority);

            window.Run(AppCommand.Undo);
            Assert.Equal("Nothing to undo.", TestWindow.StatusLine(window).Text);
        });
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>Runs a test over a window whose server it can answer for, starting with a role in Team.</summary>
    private static async Task WithRoles(FakeApi api, string role, Func<MainForm, MainPresenter, Task> test)
    {
        var settings = Path.Combine(Path.GetTempPath(), $"permission-roles-{Guid.NewGuid():N}.json");
        try
        {
            using var window = TestWindow.Start(settings, Account(role), api, out var presenter);
            Show(window, presenter);
            await test(window, presenter);
        }
        finally
        {
            File.Delete(settings);
        }
    }

    /// <summary>Has a sync bring word of another role in Team.</summary>
    private static async Task Become(MainPresenter presenter, FakeApi api, string role)
    {
        api.Next = FakeApi.Naming(
            new Dictionary<string, string>(),
            new ResourceChange("projects", "w", false, Json.Object($$"""{"id":"w","name":"Team","workspace_id":"ws","role":"{{role}}"}""")));

        await presenter.SyncAsync();
        Application.DoEvents();
        api.Next = null;
    }

    private static MainForm Window(string name, out MainPresenter presenter, params string[] selected)
    {
        var window = TestWindow.Build(name, Account(), out _, out presenter);
        Show(window, presenter);

        var outline = TestWindow.Find<OutlineView>(window);
        foreach (var id in selected)
        {
            outline.SelectedIndices.Add(outline.RowOf(id));
        }

        return window;
    }

    private static void Show(MainForm window, MainPresenter presenter)
    {
        TestWindow.ShowOffScreen(window);

        // The first sync waits for the window to be painted, and says it's synced when it's back. It
        // runs here, so it can't land on top of what a test is reading off the status line.
        Application.DoEvents();
        presenter.Select(ViewSelection.Of(SmartView.All));
    }

    /// <summary>
    /// "Home", the account's own, and "Team" in a workspace, where the account can only complete
    /// what's assigned to it: "mine" is, and "theirs" isn't.
    /// </summary>
    /// <param name="role">The account's role in Team, for a test that wants another</param>
    private static InMemorySnapshotStore Account(string role = "COMPLETE_ONLY")
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("user", "user", """{"id":"u"}""");
        store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
        store.PutResource("projects", "p", """{"id":"p","name":"Home","child_order":1}""");
        store.PutResource("projects", "w", $$"""{"id":"w","name":"Team","workspace_id":"ws","role":"{{role}}"}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"First","project_id":"w","section_order":1}""");
        store.PutResource("items", "own", """{"id":"own","content":"Own","project_id":"p","child_order":1}""");
        store.PutResource("items", "mine", """{"id":"mine","content":"Mine","project_id":"w","responsible_uid":"u","child_order":1}""");
        store.PutResource("items", "theirs", """{"id":"theirs","content":"Theirs","project_id":"w","responsible_uid":"v","child_order":2}""");
        return store;
    }
}
