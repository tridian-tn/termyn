using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// Where the keyboard goes as popovers come and go. In the real window, kept invisible, with the
/// waits a popover's animation takes.
/// </summary>
public class MainWindowControllerTests
{
    [AppKitFact]
    public async Task A_popover_replacing_another_keeps_the_keyboard()
    {
        var (window, scheduler) = Open();
        await Settle(0.3);

        window.RunOnTask(AppCommand.Labels, "a");
        await Settle(0.5);
        window.RunOnTask(AppCommand.Deadline, "a");
        await Settle(1.2);

        Assert.NotNull(Field(window.LastPopover!.ContentViewController!.View).CurrentEditor);

        await Close(window, scheduler);
    }

    [AppKitFact]
    public async Task A_popover_gone_gives_the_list_the_keyboard_back()
    {
        var (window, scheduler) = Open();
        await Settle(0.3);

        window.RunOnTask(AppCommand.Deadline, "a");
        await Settle(0.5);
        window.LastPopover!.Close();
        await Settle(1.0);

        Assert.IsAssignableFrom<NSTableView>(window.Window!.FirstResponder);

        await Close(window, scheduler);
    }

    [AppKitFact]
    public async Task A_popover_gone_leaves_the_keyboard_where_a_click_put_it()
    {
        var (window, scheduler) = Open();
        await Settle(0.3);
        var sidebar = Outline(window.Window!.ContentView!)!;

        window.RunOnTask(AppCommand.Deadline, "a");
        await Settle(0.5);
        window.Window.MakeFirstResponder(sidebar);
        window.LastPopover!.Close();
        await Settle(1.0);

        Assert.Same(sidebar, window.Window.FirstResponder);

        await Close(window, scheduler);
    }

    [AppKitFact]
    public async Task Showing_a_task_in_its_project_selects_it_there_with_the_keyboard_in_the_list()
    {
        var presenter = FakeAccount.Presenter(plan: ("pro", true));
        var (window, scheduler) = Open(presenter);
        await Settle(0.3);

        presenter.Select(ViewSelection.OfLabel("home"));
        await Settle(0.3);
        window.Window!.MakeFirstResponder(Outline(window.Window.ContentView!)!);

        window.RunOnTask(AppCommand.ShowInProject, "a");
        await Settle(0.3);

        Assert.Equal("project:p1", presenter.SelectedKey);
        Assert.Equal("a", window.SelectedTaskForTest);
        Assert.Same(window.ListFocusForTest, window.Window.FirstResponder);

        await Close(window, scheduler);
    }

    [AppKitFact]
    public async Task A_task_shown_in_its_project_is_scrolled_to_even_on_the_same_row()
    {
        // The first row in both views, with the list scrolled to the bottom of the first of them.
        var presenter = FakeAccount.Presenter(plan: ("pro", true), prepare: store =>
        {
            for (var i = 10; i < 110; i++)
            {
                store.PutResource("items", $"t{i}", $$"""{"id":"t{{i}}","content":"Task {{i}}","project_id":"p1","child_order":{{i}},"labels":["home"]}""");
            }
        });
        var (window, scheduler) = Open(presenter);
        await Settle(0.3);
        presenter.Select(ViewSelection.OfLabel("home"));
        await Settle(0.3);

        var list = Assert.IsAssignableFrom<NSTableView>(window.ListFocusForTest);
        list.SelectRow(0, byExtendingSelection: false);
        list.ScrollRowToVisible(list.RowCount - 1);
        Assert.Equal("a", window.SelectedTaskForTest);
        Assert.True(list.RowsInRect(list.VisibleRect()).Location > 0);

        window.RunOnTask(AppCommand.ShowInProject, "a");
        await Settle(0.3);

        Assert.Equal("a", window.SelectedTaskForTest);
        Assert.Equal(0, (int)list.SelectedRow);
        Assert.Equal(0, (int)list.RowsInRect(list.VisibleRect()).Location);

        await Close(window, scheduler);
    }

    private static (MainWindowController Window, SyncScheduler Scheduler) Open(MainPresenter? presenter = null)
    {
        presenter ??= FakeAccount.Presenter(plan: ("pro", true));
        var scheduler = new SyncScheduler(ct => presenter.SyncAsync(ct));
        var window = new MainWindowController(presenter, scheduler, new AuthPresenter(new FakeApi(), new FakeSecrets { Stored = "tok" }), new RecordingLog(), _ => { });
        window.Window!.AlphaValue = 0;
        window.ShowWindow(null);
        window.Start(null);
        return (window, scheduler);
    }

    private static async Task Close(MainWindowController window, SyncScheduler scheduler)
    {
        window.Stop();
        window.Close();
        await scheduler.DisposeAsync();
    }

    private static Task Settle(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

    private static NSOutlineView? Outline(NSView view)
        => view as NSOutlineView ?? view.Subviews.Select(Outline).FirstOrDefault(found => found is not null);

    private static NSTextField Field(NSView view) => view.Subviews.OfType<NSTextField>().Single(f => f.Editable);
}
