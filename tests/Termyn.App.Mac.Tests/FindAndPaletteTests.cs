using Termyn.Presentation;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// Finding things and changing what the list shows: the menu items and keys for them, and what the
/// command palette lists on a Mac.
/// </summary>
public class FindAndPaletteTests
{
    // ---- The palette -----------------------------------------------------------------------------

    [AppKitFact]
    public void The_palette_lists_every_place_and_only_the_actions_this_window_can_do()
    {
        var presenter = FakeAccount.Presenter();

        var listed = PaletteController.Listed(presenter.Palette(string.Empty));

        Assert.Contains(listed, e => e.Kind == PaletteKind.SmartView);
        Assert.Contains(listed, e => e.Kind == PaletteKind.Project && e.Label == "Work");
        Assert.Contains(listed, e => e.Command == AppCommand.ToggleCompleted);
        Assert.DoesNotContain(listed, e => e.Command is AppCommand.Settings or AppCommand.CheckForUpdates or AppCommand.SignOut);
    }

    [AppKitFact]
    public void Every_action_the_presenter_offers_is_either_run_here_or_left_out_on_purpose()
    {
        // The presenter adding an action shouldn't quietly leave the Mac's palette short of it: it
        // has to be listed as one the window runs, or as one it doesn't have yet.
        AppCommand[] notOnTheMacYet = [AppCommand.Settings, AppCommand.CheckForUpdates, AppCommand.SignOut];
        var actions = FakeAccount.Presenter().Palette(string.Empty)
            .Where(e => e.Kind == PaletteKind.Action)
            .Select(e => e.Command)
            .ToHashSet();

        Assert.Equal(actions.Order(), PaletteController.Offered.Concat(notOnTheMacYet).Order());
    }

    [AppKitFact]
    public void What_is_typed_narrows_the_list()
    {
        var presenter = FakeAccount.Presenter();

        var listed = PaletteController.Listed(presenter.Palette("work"));

        Assert.Equal("Work", listed[0].Label);
    }

    // ---- The menus -------------------------------------------------------------------------------

    [AppKitFact]
    public void Find_is_command_F_under_Edit_Find()
    {
        var find = Item(MainMenu.Find);

        Assert.Equal("f", find.KeyEquivalent);
        Assert.Equal(NSEventModifierMask.CommandKeyMask, find.KeyEquivalentModifierMask);
        Assert.Equal("Find", find.Menu?.Title);
    }

    [AppKitFact]
    public void The_palette_is_command_K()
    {
        var palette = Item(MainMenu.Palette);

        Assert.Equal("k", palette.KeyEquivalent);
        Assert.Equal(NSEventModifierMask.CommandKeyMask, palette.KeyEquivalentModifierMask);
    }

    [AppKitFact]
    public void Show_completed_is_shift_command_H_and_previous_and_next_view_are_control_command_arrows()
    {
        var completed = Item(MainMenu.ShowCompleted);
        Assert.Equal("h", completed.KeyEquivalent);
        Assert.Equal(NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask, completed.KeyEquivalentModifierMask);

        var previous = Item(MainMenu.PreviousView);
        var next = Item(MainMenu.NextView);
        Assert.Equal("", previous.KeyEquivalent);
        Assert.Equal("", next.KeyEquivalent);
        Assert.Equal(NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask, previous.KeyEquivalentModifierMask);
    }

    [AppKitFact]
    public void New_project_is_option_command_N_since_shift_command_N_is_new_sub_task()
    {
        var project = Item(MainMenu.NewProject);

        Assert.Equal("n", project.KeyEquivalent);
        Assert.Equal(NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask, project.KeyEquivalentModifierMask);
    }

    [AppKitFact]
    public void No_two_items_in_the_menu_bar_or_the_task_menu_answer_to_the_same_key()
    {
        // The task menu's keys are app-wide too: one the menu bar also took would fire only one of
        // the two, whichever AppKit happened to find first.
        var keys = Items(MainMenu.Build())
            .Where(i => i.KeyEquivalent.Length > 0)
            .Select(i => (Key: i.KeyEquivalent.ToLowerInvariant(), Shift: i.KeyEquivalent != i.KeyEquivalent.ToLowerInvariant(), i.KeyEquivalentModifierMask, i.Title))
            .Select(k => (k.Key, Mask: k.Shift ? k.KeyEquivalentModifierMask | NSEventModifierMask.ShiftKeyMask : k.KeyEquivalentModifierMask, k.Title))
            .ToList();

        var clashes = keys.GroupBy(k => (k.Key, k.Mask)).Where(g => g.Count() > 1).Select(g => string.Join(" / ", g.Select(k => k.Title))).ToList();

        Assert.Equal([], clashes);
    }

    private static NSMenuItem Item(string action) => Items(MainMenu.Build()).Single(i => i.Action?.Name == action);

    private static IEnumerable<NSMenuItem> Items(NSMenu menu)
    {
        foreach (var item in menu.Items)
        {
            yield return item;

            if (item.Submenu is { } sub)
            {
                foreach (var inner in Items(sub))
                    yield return inner;
            }
        }
    }
}
