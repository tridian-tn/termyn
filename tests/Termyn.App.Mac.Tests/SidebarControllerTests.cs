using CoreGraphics;
using Termyn.Core.Sync;
using Termyn.Presentation;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// Renaming a sidebar row where it stands: that it doesn't open the row's view, and that a rename
/// that can't start doesn't leave the sidebar waiting for it.
/// </summary>
public class SidebarControllerTests
{
    [AppKitFact]
    public void A_rename_that_cant_start_doesnt_hold_the_sidebar_back()
    {
        // Not in a window, so there's no cell to type in: the rename never starts. Left waiting
        // for it, the sidebar would have held back every render after.
        var (sidebar, edits, presenter) = Sidebar();
        _ = sidebar.View;
        sidebar.Render(presenter.Sidebar, presenter.SelectedKey);

        edits.Run(AppCommand.RenameSelection, Project(presenter));
        sidebar.Render(presenter.Sidebar, Project(presenter).Key);

        Assert.Equal(Project(presenter).Key, sidebar.SelectedNode?.Key);
    }

    [AppKitFact]
    public void A_rename_from_the_menu_stays_on_the_view_that_was_open()
    {
        var (sidebar, edits, presenter) = Sidebar();
        using var window = new NSWindow(new CGRect(0, 0, 300, 600), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false);
        window.ContentView = sidebar.View;
        sidebar.Render(presenter.Sidebar, presenter.SelectedKey);
        var before = presenter.SelectedKey;

        edits.Run(AppCommand.RenameSelection, Project(presenter));

        Assert.Equal(before, presenter.SelectedKey);
        Assert.NotEqual(Project(presenter).Key, sidebar.SelectedNode?.Key);
    }

    [AppKitFact]
    public void A_right_click_below_the_last_row_offers_a_new_project()
    {
        var (sidebar, _, presenter) = Sidebar();
        using var window = new NSWindow(new CGRect(0, 0, 300, 900), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false);
        window.ContentView = sidebar.View;
        sidebar.Render(presenter.Sidebar, presenter.SelectedKey);
        sidebar.View.LayoutSubtreeIfNeeded();

        var outline = (NSOutlineView)((NSScrollView)sidebar.View).DocumentView!;
        var below = new CGPoint(20, outline.Bounds.Bottom - 2);
        Assert.Equal(-1, (int)outline.GetRow(below));

        var click = NSEvent.MouseEvent(
            NSEventType.RightMouseDown, outline.ConvertPointToView(below, null), 0, 0, window.WindowNumber, null, 0, 1, 1);
        var menu = outline.MenuForEvent(click);

        Assert.Equal(AppCommand.NewProject, SidebarMenu.CommandOf(Assert.Single(menu!.Items)));
    }

    [AppKitFact]
    public void A_right_click_on_a_heading_opens_no_menu()
    {
        var (sidebar, _, presenter) = Sidebar();
        using var window = new NSWindow(new CGRect(0, 0, 300, 900), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false);
        window.ContentView = sidebar.View;
        sidebar.Render(presenter.Sidebar, presenter.SelectedKey);
        sidebar.View.LayoutSubtreeIfNeeded();

        var outline = (NSOutlineView)((NSScrollView)sidebar.View).DocumentView!;
        var heading = presenter.Sidebar.ToList().FindIndex(n => n.Kind == SidebarKind.Header);
        Assert.True(heading >= 0);

        var bounds = outline.RectForRow(heading);
        var on = new CGPoint(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2));
        Assert.Equal(heading, (int)outline.GetRow(on));

        var click = NSEvent.MouseEvent(
            NSEventType.RightMouseDown, outline.ConvertPointToView(on, null), 0, 0, window.WindowNumber, null, 0, 1, 1);

        Assert.Null(outline.MenuForEvent(click));
    }

    [AppKitFact]
    public void The_delete_key_over_a_project_the_role_wont_let_go_says_why()
    {
        var said = new List<string>();
        var (sidebar, _, presenter) = Sidebar(said.Add, store =>
        {
            store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
            store.PutResource("projects", "w", """{"id":"w","name":"Team","workspace_id":"ws","role":"EDIT_ONLY"}""");
        });
        using var window = new NSWindow(new CGRect(0, 0, 300, 900), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false);
        window.ContentView = sidebar.View;
        presenter.SelectByKey("project:w");
        sidebar.Render(presenter.Sidebar, presenter.SelectedKey);
        Assert.Equal("w", sidebar.SelectedNode?.Id);

        const string delete = "\u007f";
        var outline = (NSOutlineView)((NSScrollView)sidebar.View).DocumentView!;
        outline.KeyDown(NSEvent.KeyEvent(
            NSEventType.KeyDown, CGPoint.Empty, 0, 0, window.WindowNumber, null!, delete, delete, false, 51)!);

        Assert.Equal(["Your role in Team doesn't let you delete the project."], said);
    }

    private static (SidebarController Sidebar, SidebarCommands Edits, MainPresenter Presenter) Sidebar(
        Action<string>? say = null,
        Action<InMemorySnapshotStore>? prepare = null)
    {
        var presenter = FakeAccount.Presenter(prepare: prepare);
        var commands = FakeAccount.Commands(presenter);
        var edits = new SidebarCommands(presenter, commands, say ?? (_ => { }));
        return (new SidebarController(key => presenter.SelectByKey(key), commands, edits), edits, presenter);
    }

    private static SidebarNode Project(MainPresenter presenter)
        => presenter.Sidebar.First(n => n.Kind == SidebarKind.Project && n.Key == SidebarKeys.For(n.Kind, n.Id));
}
