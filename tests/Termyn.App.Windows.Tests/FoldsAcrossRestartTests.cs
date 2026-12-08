using Termyn.Core.Model;
using Termyn.Core.Platform;
using Termyn.Core.Settings;
using Termyn.Core.Sync;
using Termyn.Core.Update;
using Termyn.Core.Capture;
using Termyn.Core.Logging;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// That a folded task is still folded after a restart, and a project grouped by section still
/// grouped.
/// </summary>
/// <remarks>
/// The middle of it, which neither end can see. The presenter can be asked to fold a task and the
/// settings file can be asked to hold a list of ids, and both answer correctly whether or not the
/// window ever carries one to the other — so a wiring that was never done would pass every test on
/// either side and the folds would come back open every morning.
///
/// So these build the window, which is the only thing that reads the state in and writes it back
/// out.
/// </remarks>
public class FoldsAcrossRestartTests : IDisposable
{
    private readonly string _config = Path.Combine(
        Path.GetTempPath(),
        $"termyn-folds-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_config))
            File.Delete(_config);

        GC.SuppressFinalize(this);
    }

    /// <summary>A parent with a child under it, so there is something a fold can hide.</summary>
    private static InMemorySnapshotStore Store()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"Parent","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"Child","project_id":"p","parent_id":"a","child_order":1}""");
        return store;
    }

    [WinFormsFact]
    public void A_fold_is_written_out_when_the_window_closes()
    {
        using (var window = Window(out var presenter))
        {
            presenter.Select(ViewSelection.Of(SmartView.All));
            presenter.SetCollapsed("a", true);

            window.Close();
        }

        Assert.Contains("\"a\"", Saved());
    }

    [WinFormsFact]
    public void A_fold_is_read_back_in_on_the_next_start()
    {
        // Written by hand rather than by the run above, so this stands on its own: what a fresh
        // window does with a file that says a task was folded.
        File.WriteAllText(_config, """{"view":{"collapsedTasks":["a"]}}""");

        using var window = Window(out var presenter);
        presenter.Select(ViewSelection.Of(SmartView.All));

        Assert.True(presenter.IsCollapsed("a"));
        Assert.Equal(new[] { "Parent" }, presenter.Rows.Select(r => r.Content).ToArray());
    }

    [WinFormsFact]
    public void A_fold_survives_the_round_trip_it_is_there_for()
    {
        // Both halves at once, which is the thing the user asked for: fold it, quit, come back.
        using (var window = Window(out var first))
        {
            first.Select(ViewSelection.Of(SmartView.All));
            first.SetCollapsed("a", true);
            window.Close();
        }

        using var second = Window(out var presenter);
        presenter.Select(ViewSelection.Of(SmartView.All));

        Assert.Equal(new[] { "Parent" }, presenter.Rows.Select(r => r.Content).ToArray());
    }

    [WinFormsFact]
    public void Folding_the_whole_view_survives_the_restart_too()
    {
        // The menu entry goes through the same set as an expander does, so it is saved the same
        // way — but the thing asked for was that it come back, and only this says it does.
        using (var window = Window(out var first))
        {
            first.Select(ViewSelection.Of(SmartView.All));
            first.FoldAll(collapsed: true);
            window.Close();
        }

        using var second = Window(out var presenter);
        presenter.Select(ViewSelection.Of(SmartView.All));

        Assert.Equal(new[] { "Parent" }, presenter.Rows.Select(r => r.Content).ToArray());
        Assert.True(presenter.CanExpandAll);
    }

    [WinFormsFact]
    public void A_window_that_was_never_folded_writes_none()
    {
        using (var window = Window(out var presenter))
        {
            presenter.Select(ViewSelection.Of(SmartView.All));
            window.Close();
        }

        // The key may be absent or empty; what matters is that nothing was invented to put in it.
        var saved = Saved();
        Assert.True(
            !saved.Contains("collapsedTasks") || saved.Contains("\"collapsedTasks\": []"),
            $"nothing was folded, so nothing should have been written: {saved}");
    }

    [WinFormsFact]
    public void A_file_that_says_nothing_about_folds_opens_everything()
    {
        File.WriteAllText(_config, """{"view":{"sidebarWidth":240}}""");

        using var window = Window(out var presenter);
        presenter.Select(ViewSelection.Of(SmartView.All));

        Assert.Equal(new[] { "Parent", "Child" }, presenter.Rows.Select(r => r.Content).ToArray());
    }

    // ---- Grouping by section, saved alongside the folds -----------------------------------------

    /// <summary>A project with a task in no section and one in a section.</summary>
    private static InMemorySnapshotStore Sectioned()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p", """{"id":"p","name":"Work","child_order":1}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"Admin","project_id":"p","section_order":1}""");
        store.PutResource("items", "a", """{"id":"a","content":"Loose","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"Filed","project_id":"p","section_id":"s1","child_order":2}""");
        return store;
    }

    [WinFormsFact]
    public void Grouping_by_section_survives_a_restart()
    {
        using (var window = Window(out var first, Sectioned()))
        {
            first.Select(ViewSelection.OfProject("p"));
            window.Run(AppCommand.GroupBySection);
            window.Close();
        }

        Assert.Contains("\"groupBySection\": true", Saved());

        using var second = Window(out var presenter, Sectioned());
        presenter.Select(ViewSelection.OfProject("p"));

        Assert.True(presenter.GroupBySection);
        Assert.Equal(new[] { "Loose", "Admin", "Filed" }, presenter.Rows.Select(r => r.Content).ToArray());
    }

    [WinFormsFact]
    public void Ctrl_G_where_there_is_nothing_to_group_leaves_the_setting_alone()
    {
        using var window = Window(out var presenter, Sectioned());
        presenter.Select(ViewSelection.Of(SmartView.All));

        Assert.Equal(AppCommand.GroupBySection, MainForm.CommandFor(Keys.Control | Keys.G, Presentation.ShortcutScope.Window));
        window.Run(AppCommand.GroupBySection);
        Assert.False(presenter.GroupBySection);

        presenter.Select(ViewSelection.OfProject("p"));
        window.Run(AppCommand.GroupBySection);
        Assert.True(presenter.GroupBySection);
    }

    [WinFormsFact]
    public void A_file_that_says_nothing_about_grouping_leaves_a_project_flat()
    {
        File.WriteAllText(_config, """{"view":{"sidebarWidth":240}}""");

        using var window = Window(out var presenter, Sectioned());
        presenter.Select(ViewSelection.OfProject("p"));

        Assert.False(presenter.GroupBySection);
        Assert.Equal(new[] { "Loose", "Filed" }, presenter.Rows.Select(r => r.Content).ToArray());
    }

    // ---- Showing sub-tasks, saved alongside them -------------------------------------------------

    /// <summary>A task wearing a label, with one under it that isn't.</summary>
    private static InMemorySnapshotStore Labelled()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p", """{"id":"p","name":"Work","child_order":1}""");
        store.PutResource("labels", "l", """{"id":"l","name":"fun","item_order":1}""");
        store.PutResource("items", "a", """{"id":"a","content":"Parent","project_id":"p","child_order":1,"labels":["fun"]}""");
        store.PutResource("items", "b", """{"id":"b","content":"Child","project_id":"p","parent_id":"a","child_order":1}""");
        return store;
    }

    [WinFormsFact]
    public void A_view_showing_sub_tasks_still_shows_them_after_a_restart()
    {
        using (var window = Window(out var first, Labelled()))
        {
            first.Select(ViewSelection.OfLabel("fun"));
            Assert.False(window.NewContext(null).ShowingSubtasks);
            Assert.True(window.NewContext(null).CanShowSubtasks);

            window.Run(AppCommand.ToggleSubtasks);

            Assert.True(window.NewContext(null).ShowingSubtasks);
            window.Close();
        }

        using var second = Window(out var presenter, Labelled());
        presenter.Select(ViewSelection.OfLabel("fun"));

        Assert.Equal(new[] { "Parent", "Child" }, presenter.Rows.Select(r => r.Content).ToArray());

        second.Run(AppCommand.ToggleSubtasks);

        Assert.Equal(new[] { "Parent" }, presenter.Rows.Select(r => r.Content).ToArray());
    }

    // ---- Where the selection goes with them -----------------------------------------------------

    /// <summary>The task above given a second label, so it's listed twice grouped by label.</summary>
    private static InMemorySnapshotStore LabelledTwice()
    {
        var store = Labelled();
        store.PutResource("labels", "m", """{"id":"m","name":"money","item_order":2}""");
        store.PutResource("items", "a", """{"id":"a","content":"Parent","project_id":"p","child_order":1,"labels":["fun","money"]}""");
        return store;
    }

    [WinFormsFact]
    public void Turning_sub_tasks_off_takes_the_selection_to_the_task_that_brought_it()
    {
        using var window = Window(out var presenter, Labelled());
        var outline = TestWindow.Find<OutlineView>(window);
        presenter.Select(ViewSelection.OfLabel("fun"));
        window.Run(AppCommand.ToggleSubtasks);
        outline.SelectId("b");
        Assert.Equal("b", outline.SelectedId);

        window.Run(AppCommand.ToggleSubtasks);

        Assert.Equal("a", outline.SelectedId);
    }

    [WinFormsFact]
    public void Folding_the_second_copy_of_a_task_stays_on_it_and_can_be_undone()
    {
        using var window = Window(out var presenter, LabelledTwice());
        var outline = TestWindow.Find<OutlineView>(window);
        presenter.Select(ViewSelection.OfLabel("fun"));
        window.Run(AppCommand.ToggleSubtasks);
        window.Run(AppCommand.GroupByLabels);
        Assert.Equal(new[] { "fun", "Parent", "Child", "money", "Parent", "Child" }, presenter.Rows.Select(r => r.Content).ToArray());
        outline.SelectId("a", copy: 1);

        Assert.True(outline.Fold(Keys.Left));

        Assert.Equal(new[] { "fun", "Parent", "money", "Parent" }, presenter.Rows.Select(r => r.Content).ToArray());
        Assert.Equal(new[] { 3 }, outline.SelectedIndices.Cast<int>().ToArray());

        Assert.True(outline.Fold(Keys.Right));

        Assert.Equal(new[] { 4 }, outline.SelectedIndices.Cast<int>().ToArray());
    }

    [WinFormsFact]
    public void Folding_over_the_selection_goes_to_the_copy_it_was_under()
    {
        using var window = Window(out var presenter, LabelledTwice());
        var outline = TestWindow.Find<OutlineView>(window);
        presenter.Select(ViewSelection.OfLabel("fun"));
        window.Run(AppCommand.ToggleSubtasks);
        window.Run(AppCommand.GroupByLabels);
        outline.SelectId("b", copy: 1);

        window.Run(AppCommand.CollapseAll);

        Assert.Equal(new[] { 3 }, outline.SelectedIndices.Cast<int>().ToArray());
    }

    private string Saved() => File.Exists(_config) ? File.ReadAllText(_config) : string.Empty;

    /// <summary>One for the run. Nothing here reaches the network; the check just wants a client.</summary>
    private static readonly HttpClient Http = new();

    private MainForm Window(out MainPresenter presenter, InMemorySnapshotStore? snapshot = null)
    {
        var engine = new SyncEngine(new FakeApi(), snapshot ?? Store(), new FakeSecrets { Stored = "tok" });
        engine.Load();

        var clock = new SystemClock();
        presenter = new MainPresenter(engine, new QuickAddParser(clock), clock);
        var scheduler = new SyncScheduler(presenter.SyncAsync, SyncCadence.Default);

        var store = new SettingsStore(_config);
        var shell = new Shell(
            new Paths(),
            store,
            store.Load(),
            new Hotkey(),
            new AutoStart(),
            new Notifier(),
            new Instance(),
            new GitHubReleaseCheck(Http),
            new RecordingLog());

        var window = new MainForm(presenter, scheduler, shell);

        // Shown, and off the screen while it is. A form that was never displayed doesn't raise its
        // closing event, and that event is where the view state is written — so a window that only
        // realised its handle could never be asked the question these are asking.
        TestWindow.ShowOffScreen(window);
        return window;
    }

    // ---- The shell, stood in for --------------------------------------------------------------

    private sealed class Paths : IAppPaths
    {
        public string ConfigDirectory => Path.GetTempPath();
        public string CacheDirectory => Path.GetTempPath();
        public string LogDirectory => Path.GetTempPath();
        public string AttachmentDirectory => Path.GetTempPath();
        public string DownloadsDirectory => Path.GetTempPath();
    }

    private sealed class Hotkey : IGlobalHotkey
    {
        public event Action? Pressed { add { } remove { } }

        public HotkeyBinding? Current => null;
        public bool Register(HotkeyBinding binding) => true;
        public void Unregister() { }
        public void Dispose() { }
    }

    private sealed class AutoStart : IAutoStartService
    {
        public bool IsEnabled => false;
        public bool SetEnabled(bool enabled) => true;
    }

    private sealed class Notifier : INotifier
    {
        public event Action? Activated { add { } remove { } }
        public event Action? MenuOpening { add { } remove { } }

        public bool Visible { get; set; }
        public void SetStatus(string tooltip, int dueToday) { }
        public void SetCommands(IReadOnlyList<NotifierCommand> commands) { }
        public void Dispose() { }
    }

    private sealed class Instance : ISingleInstance
    {
        public event Action<string>? SignalReceived { add { } remove { } }

        public bool TryAcquire() => true;
        public bool TrySignal(string message) => true;
        public void Dispose() { }
    }
}
