using Termyn.Presentation;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// The right-click menu on a sidebar row, and where a row dragged between two others goes.
/// </summary>
public class SidebarMenuTests
{
    [AppKitFact]
    public void The_menu_is_new_section_then_the_portable_list_in_its_order()
    {
        var menu = SidebarMenu.Build(null);

        var commands = menu.Items.Where(i => !i.IsSeparatorItem).Select(SidebarMenu.CommandOf).ToList();

        Assert.Equal(AppCommand.NewSection, commands[0]);
        Assert.Equal(Menus.Commands(Menus.SidebarContext).Where(SidebarCommands.Offered.Contains), commands.Skip(1));
        Assert.True(menu.Items[1].IsSeparatorItem);
    }

    [AppKitFact]
    public void Every_item_goes_to_the_sidebar_whatever_has_the_focus()
    {
        var target = new NSObject();
        var menu = SidebarMenu.Build(target);

        Assert.All(menu.Items.Where(i => !i.IsSeparatorItem), item =>
        {
            Assert.Same(target, item.Target);
            Assert.Equal(SidebarMenu.Action, item.Action?.Name);
        });
    }

    [AppKitFact]
    public void No_two_rules_meet_and_none_starts_or_ends_the_menu()
    {
        var items = SidebarMenu.Build(null).Items;

        Assert.False(items[0].IsSeparatorItem);
        Assert.False(items[^1].IsSeparatorItem);
        Assert.DoesNotContain(items.Zip(items.Skip(1)), pair => pair.First.IsSeparatorItem && pair.Second.IsSeparatorItem);
    }

    // ---- Where a dragged row goes --------------------------------------------------------------

    private static readonly SidebarNode[] Three = [Project("a"), Project("b"), Project("c")];

    [AppKitFact]
    public void Let_go_in_a_gap_it_goes_before_the_row_below_the_gap()
    {
        Assert.Equal((Three[0], false), SidebarController.PlaceAt(Three, 0));
        Assert.Equal((Three[2], false), SidebarController.PlaceAt(Three, 2));
    }

    [AppKitFact]
    public void Let_go_after_the_last_row_it_goes_after_it()
        => Assert.Equal((Three[2], true), SidebarController.PlaceAt(Three, 3));

    [AppKitFact]
    public void Let_go_on_a_row_or_where_there_are_none_it_goes_nowhere()
    {
        Assert.Null(SidebarController.PlaceAt(Three, -1));
        Assert.Null(SidebarController.PlaceAt([], 0));
    }

    private static SidebarNode Project(string id) => new(SidebarKind.Project, id, id, 0, SidebarKeys.For(SidebarKind.Project, id));
}
