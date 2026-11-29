using CoreGraphics;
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

    private static (SidebarController Sidebar, SidebarCommands Edits, MainPresenter Presenter) Sidebar()
    {
        var presenter = FakeAccount.Presenter();
        var commands = FakeAccount.Commands(presenter);
        var edits = new SidebarCommands(presenter, commands, _ => { });
        return (new SidebarController(key => presenter.SelectByKey(key), commands, edits), edits, presenter);
    }

    private static SidebarNode Project(MainPresenter presenter)
        => presenter.Sidebar.First(n => n.Kind == SidebarKind.Project && n.Key == SidebarKeys.For(n.Kind, n.Id));
}
