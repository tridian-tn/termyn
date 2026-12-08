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
    public void The_empty_spaces_menu_is_new_project_sent_to_the_sidebar()
    {
        var target = new NSObject();

        var item = Assert.Single(SidebarMenu.BuildForSpace(target).Items);

        Assert.Equal(AppCommand.NewProject, SidebarMenu.CommandOf(item));
        Assert.Equal(SidebarMenu.Action, item.Action?.Name);
        Assert.Same(target, item.Target);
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
        Assert.Equal((Three[0], false), SidebarController.PlaceAt(Three, 0, SidebarKind.Project));
        Assert.Equal((Three[2], false), SidebarController.PlaceAt(Three, 2, SidebarKind.Project));
    }

    [AppKitFact]
    public void Let_go_after_the_last_row_it_goes_after_it()
        => Assert.Equal((Three[2], true), SidebarController.PlaceAt(Three, 3, SidebarKind.Project));

    [AppKitFact]
    public void Let_go_on_a_row_or_where_there_are_none_it_goes_nowhere()
    {
        Assert.Null(SidebarController.PlaceAt(Three, -1, SidebarKind.Project));
        Assert.Null(SidebarController.PlaceAt([], 0, SidebarKind.Project));
    }

    // A project's sections come first at its level, and its sub-projects after them.
    private static readonly SidebarNode[] Mixed = [Section("s1"), Section("s2"), Project("c1"), Project("c2")];

    [AppKitFact]
    public void A_section_let_go_after_the_last_section_goes_after_it_not_beside_a_sub_project()
        => Assert.Equal((Mixed[1], true), SidebarController.PlaceAt(Mixed, 2, SidebarKind.Section));

    [AppKitFact]
    public void A_sub_project_let_go_among_the_sections_goes_before_the_first_sub_project()
        => Assert.Equal((Mixed[2], false), SidebarController.PlaceAt(Mixed, 1, SidebarKind.Project));

    [AppKitFact]
    public void Between_rows_of_its_own_kind_it_goes_before_the_one_below()
    {
        Assert.Equal((Mixed[1], false), SidebarController.PlaceAt(Mixed, 1, SidebarKind.Section));
        Assert.Equal((Mixed[3], false), SidebarController.PlaceAt(Mixed, 3, SidebarKind.Project));
        Assert.Equal((Mixed[3], true), SidebarController.PlaceAt(Mixed, 4, SidebarKind.Project));
    }

    [AppKitFact]
    public void A_level_with_none_of_its_kind_has_nowhere_for_it()
        => Assert.Null(SidebarController.PlaceAt([Project("c1")], 0, SidebarKind.Section));

    private static SidebarNode Project(string id) => new(SidebarKind.Project, id, id, 0, SidebarKeys.For(SidebarKind.Project, id));

    private static SidebarNode Section(string id) => new(SidebarKind.Section, id, id, 1, SidebarKeys.For(SidebarKind.Section, id));
}
