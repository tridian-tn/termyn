using ObjCRuntime;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The right-click menus on a sidebar row and on the sidebar's empty space, built from the same
/// portable lists as the Windows ones, so the two can't come to disagree about what sits where.
/// </summary>
/// <remarks>
/// New Section heads a row's menu, the way New Folder heads a Finder window's: it's what a
/// right-click on a project is most often for, and it's greyed over anything else. Every item sends
/// <see cref="Action"/> with its command in the tag to the sidebar, which validates it before the
/// menu shows. Commands the sidebar doesn't offer yet are left out, with any rule that strands.
/// </remarks>
internal static class SidebarMenu
{
    /// <summary>The action every item sends. The sidebar answers it.</summary>
    public const string Action = "runSidebarCommand:";

    /// <summary>Builds a row's menu, its items sent to <paramref name="target"/>.</summary>
    /// <param name="target">What answers the items: the sidebar, whichever view has the focus</param>
    public static NSMenu Build(NSObject? target) => Build(Entries, target);

    /// <summary>Builds the menu for the empty space below the last row.</summary>
    /// <param name="target">What answers the items, as for a row's menu</param>
    public static NSMenu BuildForSpace(NSObject? target) => Build(Menus.SidebarSpaceContext, target);

    private static NSMenu Build(IEnumerable<MenuEntry> entries, NSObject? target)
    {
        var menu = new NSMenu(string.Empty) { AutoEnablesItems = true };
        var rule = false;

        foreach (var entry in entries)
        {
            rule |= entry.SeparatorBefore;
            if (!SidebarCommands.Offered.Contains(entry.Command))
                continue;

            // A rule only between two things that are both there.
            if (rule && menu.Count > 0)
                menu.AddItem(NSMenuItem.SeparatorItem);
            rule = false;

            // The title is filled in when the menu's validated; this one is only until then.
            menu.AddItem(new NSMenuItem(entry.Command.ToString(), new Selector(Action), string.Empty)
            {
                Tag = (int)entry.Command,
                Target = target,
            });
        }

        return menu;
    }

    /// <summary>The command an item runs, from its tag.</summary>
    public static AppCommand CommandOf(NSMenuItem item) => (AppCommand)(int)item.Tag;

    /// <summary>New Section, then the portable list after a rule.</summary>
    private static IEnumerable<MenuEntry> Entries
        => Menus.SidebarContext.Select((entry, i) => i == 0 ? entry with { SeparatorBefore = true } : entry)
            .Prepend(MenuEntry.Of(AppCommand.NewSection));
}
