namespace Termyn.Presentation;

/// <summary>
/// One entry of a menu. What it says and whether it can be run come from <see cref="Commands"/>;
/// all that is held here is the shape — what sits where, and what is ruled off from what.
/// </summary>
/// <param name="Command">What running it asks for, or None for a heading.</param>
/// <param name="Heading">
/// A heading's own text, which is the only wording a menu owns. Carries the mnemonic ampersand,
/// which is why it's a catalogue entry of its own rather than a command's label: the palette shows
/// the same commands and has no use for one.
/// </param>
/// <param name="SeparatorBefore">Opens a new group, so related entries read together.</param>
/// <param name="Children">The entries beneath a heading.</param>
/// <param name="Label">
/// What an entry that runs a command says, where one menu words it differently from the rest: a
/// header's "Stop grouping" is the View menu's None. Null for the command's own label
/// </param>
public sealed record MenuEntry(
    AppCommand Command,
    string? Heading = null,
    bool SeparatorBefore = false,
    IReadOnlyList<MenuEntry>? Children = null,
    string? Label = null)
{
    /// <summary>A heading with entries under it, which does nothing itself.</summary>
    public static MenuEntry Group(string heading, params MenuEntry[] children)
        => new(AppCommand.None, heading, Children: children);

    /// <summary>An entry that runs a command.</summary>
    public static MenuEntry Of(AppCommand command) => new(command);

    /// <summary>An entry that runs a command, opening a new group.</summary>
    public static MenuEntry AfterRule(AppCommand command) => new(command, SeparatorBefore: true);
}

/// <summary>
/// Where every command sits — the menu bar, and the right-click menu on a task.
/// </summary>
/// <remarks>
/// The two share the task entries rather than listing them twice, so an action added to one is in
/// the other by the time it is written down. Framework-free, so the shape can be read in a test and
/// so a second platform builds the same menus from the same list.
/// </remarks>
public static class Menus
{
    /// <summary>
    /// What can be done to a task. The Task menu and the right-click menu are this same list.
    /// </summary>
    private static readonly MenuEntry[] TaskEntries =
    [
        MenuEntry.Of(AppCommand.ToggleComplete),
        MenuEntry.Of(AppCommand.Rename),

        // Beside Rename, which is the same kind of thing: opening part of the task for typing.
        MenuEntry.Of(AppCommand.EditDescription),

        // With those above it: what this task is, before what it is due or where it sits.
        MenuEntry.Of(AppCommand.NewSubtask),

        MenuEntry.AfterRule(AppCommand.Due),

        // The days Todoist's own scheduler offers at a click, under the entry that asks for any
        // day, so the quick way and the full one sit together.
        MenuEntry.Group(
            Strings.MenuSchedule,
            MenuEntry.Of(AppCommand.DueToday),
            MenuEntry.Of(AppCommand.DueTomorrow),
            MenuEntry.Of(AppCommand.DueWeekend),
            MenuEntry.Of(AppCommand.DueNextWeek),
            MenuEntry.AfterRule(AppCommand.DueNone)),

        // Next to the due date, since the two are asked the same way and are told apart by sitting
        // together rather than by their names.
        MenuEntry.Of(AppCommand.Deadline),
        MenuEntry.Group(
            Strings.MenuPriority,
            MenuEntry.Of(AppCommand.Priority1),
            MenuEntry.Of(AppCommand.Priority2),
            MenuEntry.Of(AppCommand.Priority3),
            MenuEntry.Of(AppCommand.Priority4)),
        MenuEntry.Of(AppCommand.Labels),
        MenuEntry.Of(AppCommand.Reminders),

        MenuEntry.AfterRule(AppCommand.Indent),
        MenuEntry.Of(AppCommand.Outdent),
        MenuEntry.Of(AppCommand.MoveUp),
        MenuEntry.Of(AppCommand.MoveDown),
        MenuEntry.Of(AppCommand.MoveTo),

        // Somewhere else to see the task rather than a change to it, so they're ruled off from the
        // edits above.
        MenuEntry.AfterRule(AppCommand.ShowInProject),
        MenuEntry.Of(AppCommand.ShowInTodoist),

        // Its own group at the bottom, away from anything the user meant to click.
        MenuEntry.AfterRule(AppCommand.Delete),
    ];

    /// <summary>The right-click menu on a task.</summary>
    public static IReadOnlyList<MenuEntry> TaskContext => TaskEntries;

    /// <summary>The right-click menu on the task list's empty space, where there's no task for it to be about.</summary>
    public static IReadOnlyList<MenuEntry> TaskSpaceContext { get; } = [MenuEntry.Of(AppCommand.NewTask)];

    /// <summary>
    /// What can be done to a sidebar row. The Organise menu and the sidebar's right-click menu are
    /// this same list.
    /// </summary>
    private static readonly MenuEntry[] SelectionEntries =
    [
        MenuEntry.Of(AppCommand.RenameSelection),
        MenuEntry.Of(AppCommand.DeleteSelection),
        MenuEntry.AfterRule(AppCommand.ToggleFavourite),

        // Their own group. Moving a project is a rare and deliberate thing, and it has no business
        // sitting next to the entry that renames one.
        MenuEntry.AfterRule(AppCommand.MoveSelectionUp),
        MenuEntry.Of(AppCommand.MoveSelectionDown),

        // Out of the app rather than a change to the row, ruled off as the task's own is.
        MenuEntry.AfterRule(AppCommand.ShowSelectionInTodoist),
    ];

    /// <summary>The right-click menu on a sidebar row.</summary>
    public static IReadOnlyList<MenuEntry> SidebarContext => SelectionEntries;

    /// <summary>The right-click menu on the sidebar's empty space, below its last row.</summary>
    public static IReadOnlyList<MenuEntry> SidebarSpaceContext { get; } = [MenuEntry.Of(AppCommand.NewProject)];

    /// <summary>
    /// Every column with a tick for the ones showing, then the way back to how they started. The
    /// View menu's Columns and the bottom of a header's right-click menu are this same list.
    /// </summary>
    /// <remarks>
    /// Each is listed by its name alone, as Directory Opus lists its own. The palette names them as
    /// columns, since it has no heading over them to say so.
    /// </remarks>
    private static readonly MenuEntry[] ColumnEntries =
    [
        .. OutlineColumns.All.Select(c => new MenuEntry(Presentation.Commands.ShowCommandFor(c), Label: Presentation.Commands.ColumnName(c))),
        MenuEntry.AfterRule(AppCommand.ResetColumns),
    ];

    /// <summary>
    /// The right-click menu on a column's header: group by that column, stop grouping while the
    /// view is grouped by any column, and which columns are showing.
    /// </summary>
    /// <remarks>
    /// Laid out as Directory Opus lays out its own. The column's entry is ticked while the view is
    /// grouped by it, and Stop grouping sits under it only while there's a grouping to stop. The
    /// task's own column can't be grouped by, nor can Section, Created and Completed, nor the part
    /// of the header past the last column, so their menus have no Group by entry. Stop grouping
    /// is still there while the view is grouped.
    /// </remarks>
    /// <param name="column">The column whose header was clicked, or none for the header past the last one</param>
    /// <param name="grouped">Whether the open view is grouped by a column</param>
    /// <returns>The entries to show</returns>
    public static IReadOnlyList<MenuEntry> HeaderContext(TaskColumn column, bool grouped)
    {
        var entries = new List<MenuEntry>();

        if (Presentation.Commands.GroupCommandFor(column) is var command and not AppCommand.None) entries.Add(MenuEntry.Of(command));
        if (grouped) entries.Add(new MenuEntry(AppCommand.GroupByNone, Label: Strings.CommandStopGrouping));

        entries.Add(ColumnEntries[0] with { SeparatorBefore = true });
        entries.AddRange(ColumnEntries.Skip(1));

        return entries;
    }

    /// <summary>The menu bar, in the order its headings are laid out.</summary>
    public static IReadOnlyList<MenuEntry> Bar { get; } =
    [
        MenuEntry.Group(
            Strings.MenuFile,
            MenuEntry.Of(AppCommand.NewTask),
            MenuEntry.Of(AppCommand.NewProject),
            MenuEntry.Of(AppCommand.NewSection),
            MenuEntry.AfterRule(AppCommand.QuickAdd),
            MenuEntry.AfterRule(AppCommand.SyncNow),
            MenuEntry.AfterRule(AppCommand.Settings),

            // The two ways out, together at the bottom, with the way back in above them. It's
            // only lit while the token's been turned away.
            MenuEntry.AfterRule(AppCommand.Reconnect),
            MenuEntry.Of(AppCommand.SignOut),
            MenuEntry.Of(AppCommand.Exit)),

        MenuEntry.Group(
            Strings.MenuEdit,
            MenuEntry.Of(AppCommand.Undo),
            MenuEntry.Of(AppCommand.Redo),
            MenuEntry.AfterRule(AppCommand.Search),
            MenuEntry.Of(AppCommand.Palette)),

        MenuEntry.Group(
            Strings.MenuView,
            MenuEntry.Of(AppCommand.PreviousView),
            MenuEntry.Of(AppCommand.NextView),
            MenuEntry.AfterRule(AppCommand.ToggleCompleted),

            // Remembered for each view, unlike the one above it.
            MenuEntry.Of(AppCommand.ToggleSubtasks),
            MenuEntry.Of(AppCommand.GroupBySection),

            // Remembered for each view, and also on a right-click on a column's header.
            MenuEntry.Group(
                Strings.MenuGroupBy,
                MenuEntry.Of(AppCommand.GroupByNone),
                MenuEntry.AfterRule(AppCommand.GroupByPriority),
                MenuEntry.Of(AppCommand.GroupByProject),
                MenuEntry.Of(AppCommand.GroupByDue),
                MenuEntry.Of(AppCommand.GroupByDeadline),
                MenuEntry.Of(AppCommand.GroupByLabels)),

            // Also on a right-click on a column's header, and here so the keyboard can reach them.
            new MenuEntry(AppCommand.None, Strings.MenuColumns, Children: ColumnEntries),
            MenuEntry.AfterRule(AppCommand.ToggleDescription),
            MenuEntry.Of(AppCommand.ViewDescription),
            MenuEntry.Of(AppCommand.ViewComments),
            MenuEntry.Of(AppCommand.History),

            // The description panel's own size, which the wheel has always changed and nothing has
            // ever said so.
            MenuEntry.AfterRule(AppCommand.ZoomIn),
            MenuEntry.Of(AppCommand.ZoomOut),
            MenuEntry.Of(AppCommand.ZoomReset),

            // The whole outline at once. A row's own expander does one task; these do the view,
            // and there is nowhere else to reach them from.
            MenuEntry.AfterRule(AppCommand.ExpandAll),
            MenuEntry.Of(AppCommand.CollapseAll),

            // Sorting is done by clicking a column header; this is the way back from it, and the
            // only part of it that needs somewhere to live.
            MenuEntry.AfterRule(AppCommand.SortDefault)),

        // The same entries the right-click menu shows, so neither can gain an action the other
        // hasn't got.
        new MenuEntry(AppCommand.None, Strings.MenuTask, Children: TaskEntries),

        // Everything the sidebar's own keys do, which had no home outside the sidebar before. The
        // same entries its right-click menu shows, as the Task menu is the task's.
        new MenuEntry(AppCommand.None, Strings.MenuOrganise, Children: SelectionEntries),

        MenuEntry.Group(
            Strings.MenuHelp,
            MenuEntry.Of(AppCommand.CheckForUpdates),
            MenuEntry.Of(AppCommand.About)),
    ];

    /// <summary>
    /// The buttons on the line above the outline, beside the name of the view.
    /// </summary>
    /// <remarks>
    /// Commands about the whole view, within reach of it rather than two clicks into the View menu.
    /// They're the menu's own entries, so they read and grey exactly as the menu does.
    /// </remarks>
    public static IReadOnlyList<MenuEntry> ViewTools { get; } =
    [
        MenuEntry.Of(AppCommand.ExpandAll),
        MenuEntry.Of(AppCommand.CollapseAll),
    ];

    /// <summary>Every command an entry list can raise, including the ones nested under a heading.</summary>
    public static IEnumerable<AppCommand> Commands(IEnumerable<MenuEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Command != AppCommand.None)
                yield return entry.Command;

            foreach (var child in Commands(entry.Children ?? []))
                yield return child;
        }
    }
}
