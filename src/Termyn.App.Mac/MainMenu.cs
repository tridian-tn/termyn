using ObjCRuntime;

namespace Termyn.App.Mac;

/// <summary>
/// The menu bar, laid out the way the Human Interface Guidelines lay out a Mac app's.
/// </summary>
/// <remarks>
/// Every item names an action rather than a target, so it goes down the responder chain: the
/// standard ones land on AppKit's own handlers, and AppKit enables and disables them as the front
/// window can or can't take them. The window controller answers the app's own — the views and
/// Sync Now — and while no window is open they're disabled the same way.
/// </remarks>
internal static class MainMenu
{
    public const string ShowToday = "showToday:";
    public const string ShowUpcoming = "showUpcoming:";
    public const string ShowInbox = "showInbox:";
    public const string SyncNow = "syncNow:";
    public const string OpenProjectPage = "openProjectPage:";
    public const string Reconnect = "reconnect:";
    public const string NewProject = "newProject:";
    public const string NewSection = "newSection:";
    public const string Find = "findTasks:";
    public const string Palette = "openPalette:";
    public const string ShowCompleted = "showCompleted:";
    public const string PreviousView = "previousView:";
    public const string NextView = "nextView:";
    public const string ShowSettings = "showSettings:";
    public const string CheckForUpdates = "checkForUpdates:";
    public const string SignOut = "signOut:";
    public const string ShowHistory = "showHistory:";

    /// <summary>The ↑ and ↓ keys as a menu item's key equivalent spells them.</summary>
    private const string Up = "\uF700";
    private const string Down = "\uF701";

    public static NSMenu Build()
    {
        var app = NSApplication.SharedApplication;
        var bar = new NSMenu();

        var services = new NSMenu(Strings.MenuServices);
        app.ServicesMenu = services;

        // The first menu is titled with the app's name by macOS, whatever it's given here.
        Add(bar, "Termyn",
            Item(Strings.MenuAbout, "orderFrontStandardAboutPanel:"),

            // Under About, where Mac apps that check for themselves put it.
            Item(Strings.MenuCheckForUpdates, CheckForUpdates),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuSettings, ShowSettings, ","),

            // Account matters sit with Settings, as they do in Mail. Reconnect is enabled only
            // while Todoist has turned the token away.
            Item(Strings.MenuReconnect, Reconnect),
            Item(Strings.MenuSignOut, SignOut),
            NSMenuItem.SeparatorItem,
            new NSMenuItem(Strings.MenuServices) { Submenu = services },
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuHide, "hide:", "h"),
            Item(Strings.MenuHideOthers, "hideOtherApplications:", "h", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            Item(Strings.MenuShowAll, "unhideAllApplications:"),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuQuit, "terminate:", "q"));

        // New Task runs through the same path as the Task menu, so it's validated the same way:
        // greyed while Todoist has turned the token away.
        var newTask = Item(Strings.MenuNewTask, TaskMenu.Action, "n");
        newTask.Tag = (int)Presentation.AppCommand.NewTask;

        // ⌥⌘N for a project. ⇧⌘N, Reminders' key for a new list, is New Sub-task's here: it was
        // the Task menu's first. A section has no key; it's on the sidebar's menu.
        Add(bar, Strings.MenuFile,
            newTask,
            Item(Strings.MenuNewProject, NewProject, "n", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            Item(Strings.MenuNewSection, NewSection),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuClose, "performClose:", "w"));

        Add(bar, Strings.MenuEdit,
            Item(Strings.MenuUndo, "undo:", "z"),
            Item(Strings.MenuRedo, "redo:", "Z"),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuCut, "cut:", "x"),
            Item(Strings.MenuCopy, "copy:", "c"),
            Item(Strings.MenuPaste, "paste:", "v"),
            Item(Strings.MenuSelectAll, "selectAll:", "a"),
            NSMenuItem.SeparatorItem,
            new NSMenuItem(Strings.MenuFind) { Submenu = FindMenu() },

            // ⌘K, as the command menus of Slack, Linear and Raycast have it. ⇧⌘P, the other one
            // such palettes take, is Page Setup on a Mac.
            Item(Strings.MenuCommandPalette, Palette, "k"));

        // ⌘1–3 for the views, as Mail and Reminders number theirs, and ⌃⌘S for the sidebar, which
        // is the shortcut every sidebar on macOS answers to. AppKit retitles the sidebar item Hide
        // Sidebar while the sidebar is showing, and adds Enter Full Screen to this menu itself.
        //
        // As List and as Table are Finder's words for the same choice. Finder has ⌘1–4 for its view
        // styles, which here are the views themselves, so they take ⌃⌘ — the sidebar's modifiers.
        // Group by Section takes ⌃⌘0 beside them, which is Finder's key for Use Groups. ⌘G would
        // have matched Windows' Ctrl+G, but on a Mac it's Find Next.
        // Expand All and Collapse All have no keys: → and ← do a task at a time, as in Finder.
        Add(bar, Strings.MenuView,
            Item(Strings.MenuToday, ShowToday, "1"),
            Item(Strings.MenuUpcoming, ShowUpcoming, "2"),
            Item(Strings.MenuInbox, ShowInbox, "3"),

            // The sidebar's rows a step at a time, under the three it numbers. ⌃⌘ for the
            // sidebar's modifiers, as As List and As Table have: ⌥⌘↑ and ⌥⌘↓ move a task, and ⌘[
            // and ⌘] indent one.
            Item(Strings.MenuPreviousView, PreviousView, Up, NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),
            Item(Strings.MenuNextView, NextView, Down, NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuAsList, ViewMenus.ShowAsList, "1", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),
            Item(Strings.MenuAsTable, ViewMenus.ShowAsTable, "2", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),
            NSMenuItem.SeparatorItem,
            new NSMenuItem(Strings.MenuSortBy) { Submenu = ViewMenus.SortByMenu(Strings.MenuSortBy) },
            new NSMenuItem(Strings.MenuColumns) { Submenu = ViewMenus.ColumnsMenu(Strings.MenuColumns) },
            new NSMenuItem(Strings.MenuGroupBy) { Submenu = ViewMenus.GroupByMenu(Strings.MenuGroupBy) },
            Item(Strings.MenuGroupBySection, ViewMenus.GroupBySection, "0", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),

            // ⇧⌘H, Reminders' key for its own Show Completed. ⌘H alone hides the app.
            Item(Strings.MenuShowCompleted, ShowCompleted, "h", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask),
            Item(Strings.MenuShowSubtasks, ViewMenus.Subtasks),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuExpandAll, ViewMenus.ExpandAll),
            Item(Strings.MenuCollapseAll, ViewMenus.CollapseAll),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuSyncNow, SyncNow, "r"),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuShowSidebar, "toggleSidebar:", "s", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),

            // ⌥⌘I, the key Mac apps give an inspector. Titled Show or Hide as it's validated. The
            // two halves under it are ⌃⌥⌘1 and 2, numbered as Xcode numbers its inspector's, with ⌃
            // added because ⌥⌘1–4 are the priorities.
            Item(Strings.MenuShowInspector, MainWindowController.ToggleInspector, "i", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            Item(Strings.MenuDescription, MainWindowController.ShowDescription, "1", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask | NSEventModifierMask.ControlKeyMask),
            Item(Strings.MenuComments, MainWindowController.ShowComments, "2", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask | NSEventModifierMask.ControlKeyMask));

        // What can be done to the selected task, between View and Window as an app's own menus are.
        var task = TaskMenu.Build(Strings.MenuTask);
        bar.AddItem(new NSMenuItem(task.Title) { Submenu = task });

        var window = Add(bar, Strings.MenuWindow,
            Item(Strings.MenuMinimize, "performMiniaturize:", "m"),
            Item(Strings.MenuZoom, "performZoom:"),
            NSMenuItem.SeparatorItem,

            // A window of its own, so it's opened from here. ⌘Y, as Safari's history is.
            Item(Strings.MenuHistory, ShowHistory, "y"),
            NSMenuItem.SeparatorItem,
            Item(Strings.MenuBringAllToFront, "arrangeInFront:"));
        app.WindowsMenu = window;

        // Named as the Help menu so macOS adds its search field to the top of it.
        var help = Add(bar, Strings.MenuHelp,
            Item(Strings.MenuProjectPage, OpenProjectPage));
        app.HelpMenu = help;

        return bar;
    }

    private static NSMenu Add(NSMenu bar, string title, params NSMenuItem[] items)
    {
        var menu = new NSMenu(title);
        foreach (var item in items)
            menu.AddItem(item);

        bar.AddItem(new NSMenuItem(title) { Submenu = menu });
        return menu;
    }

    /// <summary>Edit ▸ Find, as every Mac app has it, with only the one thing in it so far.</summary>
    private static NSMenu FindMenu()
    {
        var menu = new NSMenu(Strings.MenuFind);
        menu.AddItem(Item(Strings.MenuFindEllipsis, Find, "f"));
        return menu;
    }

    private static NSMenuItem Item(
        string title,
        string action,
        string key = "",
        NSEventModifierMask modifiers = NSEventModifierMask.CommandKeyMask)
        => new(title, new Selector(action), key) { KeyEquivalentModifierMask = modifiers };
}
