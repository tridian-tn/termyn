using System.Globalization;
using Termyn.Core.Filters;
using Termyn.Core.Model;

namespace Termyn.Presentation;

/// <summary>
/// Everything the app can be asked to do. One enum rather than one per surface: the menu bar, the
/// right-click menu, the command palette and the keyboard all name the same actions, and three
/// spellings of "complete this task" is three chances for them to mean different things.
/// </summary>
public enum AppCommand
{
    /// <summary>Nothing of its own — an entry that only holds the ones beneath it.</summary>
    None,

    // ---- On the selected task ----
    ToggleComplete,
    Rename,
    NewSubtask,
    Due,
    DueToday,
    DueTomorrow,
    DueWeekend,
    DueNextWeek,
    DueNone,
    Deadline,
    Priority1,
    Priority2,
    Priority3,
    Priority4,
    Labels,
    Reminders,
    Indent,
    Outdent,
    MoveUp,
    MoveDown,
    MoveTo,
    ShowInProject,
    ShowInTodoist,
    Delete,

    // ---- On the selected sidebar row ----
    RenameSelection,
    DeleteSelection,
    ToggleFavourite,
    MoveSelectionUp,
    MoveSelectionDown,
    ShowSelectionInTodoist,

    // ---- Anywhere ----
    NewTask,
    NewProject,
    NewSection,
    QuickAdd,
    SyncNow,
    ToggleCompleted,
    ToggleSubtasks,
    GroupBySection,
    GroupByNone,
    GroupByPriority,
    GroupByProject,
    GroupByDue,
    GroupByDeadline,
    GroupByLabels,
    ColumnTask,
    ColumnPriority,
    ColumnProject,
    ColumnSection,
    ColumnDue,
    ColumnDeadline,
    ColumnLabels,
    ColumnCreated,
    ColumnCompleted,
    ResetColumns,
    History,
    SortDefault,
    ExpandAll,
    CollapseAll,
    ToggleDescription,
    ViewDescription,
    ViewComments,
    EditDescription,
    ZoomIn,
    ZoomOut,
    ZoomReset,
    Undo,
    Redo,
    Search,
    Palette,
    PreviousView,
    NextView,
    Settings,
    CheckForUpdates,
    About,
    Reconnect,
    SignOut,
    Exit,
}

/// <summary>
/// What a task can be made to do from where it currently sits, so a menu can grey out what would
/// only fail. Worked out by the engine, which owns the ordering these answers come from.
/// </summary>
/// <param name="CanMoveTo">
/// Whether it can be sent to another project or section. False for a completed task fetched out of
/// the archive, which the account no longer holds anywhere a move could reach
/// </param>
/// <param name="CanShowInTodoist">
/// Whether Todoist has a page for it. False for a task made here that a sync hasn't taken to the
/// server yet, which Todoist has never heard of
/// </param>
/// <param name="CanAddSubtask">
/// Whether a sub-task can be added under it: it's still open, and not already as deep as Todoist
/// goes. Its real depth, not its indent on screen, which is nought for a task whose parent isn't in
/// the view
/// </param>
/// <param name="Allowed">
/// What the account may do to it, going by its role in the project. Everything unless something
/// says otherwise, since most accounts are never limited
/// </param>
public sealed record TaskAbilities(
    bool CanIndent = false,
    bool CanOutdent = false,
    bool CanMoveUp = false,
    bool CanMoveDown = false,
    bool CanMoveTo = false,
    bool CanShowInTodoist = false,
    bool CanAddSubtask = false,
    ProjectActions Allowed = ProjectActions.All)
{
    /// <summary>No task in hand, so nothing is on offer.</summary>
    public static readonly TaskAbilities None = new();
}

/// <summary>
/// The days the Schedule menu's entries put a task on, worked out from today and the account.
/// </summary>
/// <remarks>
/// "This weekend" and "Next week" are the account's own settings rather than anything this client
/// decides, and each is always ahead of today: on the day itself, putting something off until then
/// has to move it. Todoist reads the same words the same way, so the menu and a typed "next week"
/// can't land on different days.
/// </remarks>
/// <param name="Today">Today in the account's timezone</param>
/// <param name="Weekend">The day "This weekend" puts a task on, or null when the account hasn't said</param>
/// <param name="NextWeek">The day "Next week" puts a task on, or null when the account hasn't said</param>
public sealed record ScheduleDays(DateOnly Today, DateOnly? Weekend, DateOnly? NextWeek)
{
    /// <summary>
    /// Works the days out from the account's settings.
    /// </summary>
    /// <param name="today">Today in the account's timezone</param>
    /// <param name="weekendStart">The day the account says a weekend starts, or null when it hasn't said</param>
    /// <param name="nextWeek">The day the account calls next week, or null when it hasn't said</param>
    /// <returns>The days</returns>
    public static ScheduleDays From(DateOnly today, DayOfWeek? weekendStart, DayOfWeek? nextWeek)
        => new(
            today,
            weekendStart is { } weekend ? FilterDay.After(today, weekend) : null,
            nextWeek is { } week ? FilterDay.After(today, week) : null);

    /// <summary>The day a Schedule entry puts a task on, or null when it puts it on none.</summary>
    /// <param name="command">The entry</param>
    /// <returns>The day</returns>
    public DateOnly? For(AppCommand command) => command switch
    {
        AppCommand.DueToday => Today,
        AppCommand.DueTomorrow => Today.AddDays(1),
        AppCommand.DueWeekend => Weekend,
        AppCommand.DueNextWeek => NextWeek,
        _ => null,
    };
}

/// <summary>
/// What the app has in hand when a menu opens. Everything a command's label or availability can
/// turn on, gathered once so a menu of thirty entries asks thirty questions of one snapshot rather
/// than of the model.
/// </summary>
/// <param name="Task">The task the outline is on, or null when it is on none.</param>
/// <param name="Abilities">What that task can be made to do.</param>
/// <param name="Selection">The sidebar row that is selected, or null.</param>
/// <param name="ShowingCompleted">Whether the outline is also showing completed tasks.</param>
/// <param name="CanUndo">Whether there is anything to take back.</param>
/// <param name="Sort">How the outline is currently ordered.</param>
/// <param name="ShowingDescription">Whether the description panel is open under the outline.</param>
/// <param name="WritingDescription">Whether that panel is showing the markdown rather than the rendering.</param>
/// <param name="ShowingComments">Whether that panel is showing the comments rather than the description.</param>
/// <param name="Zoomed">Whether that panel is scaled away from the size it rests at.</param>
/// <param name="NewTaskText">
/// What a new task started from the open view would begin with, or null when the view has nothing
/// to begin one with
/// </param>
/// <param name="ReconnectNeeded">
/// Whether Todoist has turned the token away, which greys everything that would change the account
/// </param>
/// <param name="Schedule">The days the Schedule menu's entries land on, or null when they aren't known</param>
/// <param name="Tasks">
/// Every task the outline has selected, when there's more than one. <paramref name="Task"/> is null
/// then, since nothing that acts on a single task has one to act on
/// </param>
/// <param name="GroupingBySection">Whether a project with sections is shown under a heading for each one</param>
/// <param name="CanGroupBySection">Whether the open view is a project with sections, which that setting changes</param>
/// <param name="CanWriteDescription">Whether the panel's description is one the account would take typing into</param>
/// <param name="CanRedo">
/// Whether there is an undo to do again. Last, rather than beside <paramref name="CanUndo"/>, so a
/// context built in order keeps every other answer where it was
/// </param>
/// <param name="GroupedBy">The column the open view is grouped by, or none</param>
/// <param name="Groupable">The columns the open view can be grouped by, or null for none of them</param>
/// <param name="ShownColumns">The outline's columns that are showing, or null where there's no outline to ask</param>
/// <param name="ProjectToShow">
/// The name of the project the task can be shown in, or null when there's none to go to or the open
/// view is already one project
/// </param>
/// <param name="ShowingSubtasks">Whether the open view shows the sub-tasks of the tasks it picks</param>
/// <param name="CanShowSubtasks">Whether the open view picks tasks by a date, a label or a query, which that setting changes</param>
/// <param name="OpenView">
/// The row of the view that's open, when the row selected is a heading or a folder, so that
/// something new goes in the view. Null when the row selected is the view
/// </param>
/// <param name="OpenViewAbilities">What can be done in <paramref name="OpenView"/></param>
public sealed record CommandContext(
    TaskRow? Task = null,
    TaskAbilities? Abilities = null,
    SidebarNode? Selection = null,
    bool ShowingCompleted = false,
    bool CanUndo = false,
    TaskSort? Sort = null,
    bool ShowingDescription = false,
    bool WritingDescription = false,
    bool ShowingComments = false,
    bool Zoomed = false,
    bool CanExpandAll = false,
    bool CanCollapseAll = false,
    TaskAbilities? SelectionAbilities = null,
    string? NewTaskText = null,
    bool ReconnectNeeded = false,
    ScheduleDays? Schedule = null,
    IReadOnlyList<TaskRow>? Tasks = null,
    bool GroupingBySection = false,
    bool CanGroupBySection = false,
    bool CanWriteDescription = false,
    bool CanRedo = false,
    TaskColumn GroupedBy = TaskColumn.None,
    IReadOnlyCollection<TaskColumn>? Groupable = null,
    IReadOnlyCollection<TaskColumn>? ShownColumns = null,
    string? ProjectToShow = null,
    bool ShowingSubtasks = false,
    bool CanShowSubtasks = false,
    SidebarNode? OpenView = null,
    TaskAbilities? OpenViewAbilities = null)
{
    /// <summary>Nothing selected anywhere — what a menu opened over an empty window would see.</summary>
    public static readonly CommandContext Empty = new();

    /// <summary>
    /// Every task the outline has selected: several, the one, or none.
    /// </summary>
    public IReadOnlyList<TaskRow> Selected
        => Tasks is { Count: > 0 } several ? several : Task is { } task ? [task] : [];

    /// <summary>What the selected tasks can do, or nothing at all when there are none.</summary>
    /// <remarks>
    /// For several, only a move to somewhere else, whatever <see cref="Abilities"/> says. The rest
    /// is about one task's place among its neighbours, which a batch hasn't got.
    /// </remarks>
    public TaskAbilities Can => Selected.Count switch
    {
        0 => TaskAbilities.None,
        1 => Abilities ?? TaskAbilities.None,
        _ => new TaskAbilities(CanMoveTo: Abilities?.CanMoveTo == true, Allowed: Abilities?.Allowed ?? ProjectActions.All),
    };

    /// <summary>
    /// What the sidebar row can do, or nothing at all when there is no row.
    /// </summary>
    /// <remarks>
    /// The same record the outline uses, since the question is the same one — is there anywhere
    /// left to go in that direction — and only two of its four answers apply here.
    /// </remarks>
    public TaskAbilities SelectionCan
        => Selection is null ? TaskAbilities.None : SelectionAbilities ?? TaskAbilities.None;
}

/// <summary>
/// How a command should currently be shown.
/// </summary>
/// <remarks>
/// A command that can be on or off says so through <see cref="Checked"/> and never by renaming
/// itself. The two are not interchangeable, and which one a surface leans on is the surface's own
/// business: a menu draws a tick beside the entry, the palette marks the row. Wording the state into
/// the label instead would make an entry read as a different entry each time you looked, and would
/// mean every surface had to be told separately how to spell it.
///
/// So a new toggle needs nothing of either surface — it sets <see cref="Checked"/> and both already
/// know what to do with it. A label that changes with what is <em>selected</em> is a different thing
/// and still fine: "Rename project" against "Rename label" names its object, not its state.
/// </remarks>
/// <param name="Label">What to call it, which some commands change with the thing they act on</param>
/// <param name="Enabled">False when running it now would do nothing</param>
/// <param name="Checked">Whether it is currently on, for the surface to show however it can</param>
/// <param name="Hint">
/// A word or two beside the label saying where it would take you, such as the day a Schedule entry
/// lands on, or null when it has none. A menu shows it where a shortcut would go
/// </param>
public sealed record CommandState(string Label, bool Enabled, bool Checked = false, string? Hint = null);

/// <summary>
/// The one place that says what each command is called and whether it can be run.
/// </summary>
/// <remarks>
/// Every surface reads from here: the menu bar, the task menu, and the palette. The wording itself
/// is in the catalogue. Labels are kept free of menu mnemonics so the palette can show them as they
/// are — the menus put the ampersands on their own headings, which are theirs and not shared.
/// </remarks>
public static class Commands
{
    /// <summary>The commands that act on whichever task the outline is on.</summary>
    public static bool IsTaskCommand(AppCommand command)
        => command is >= AppCommand.ToggleComplete and <= AppCommand.Delete;

    /// <summary>The commands that act on whichever row the sidebar is on.</summary>
    public static bool IsSelectionCommand(AppCommand command)
        => command is >= AppCommand.RenameSelection and <= AppCommand.ShowSelectionInTodoist;

    /// <summary>
    /// The task commands that can act on several tasks at once. Every other one needs a single task
    /// and is greyed while the outline has more than one selected.
    /// </summary>
    /// <remarks>
    /// Ticking off, deleting, a priority, a move, a due date and a deadline: things that mean the
    /// same done to each task in turn. Indenting or nudging a batch would turn on where each one
    /// sits among the others, and renaming one opens something that only has room for one task.
    /// </remarks>
    /// <param name="command">The command</param>
    /// <returns>True when it can be run over several tasks</returns>
    public static bool ActsOnSeveral(AppCommand command)
        => command is AppCommand.ToggleComplete or AppCommand.Delete or AppCommand.MoveTo
               or AppCommand.Due or AppCommand.DueToday or AppCommand.DueTomorrow or AppCommand.DueWeekend
               or AppCommand.DueNextWeek or AppCommand.DueNone or AppCommand.Deadline
           || PriorityOf(command) is not null;

    /// <summary>
    /// Whether ticking off the tasks would put them back instead, which it does only when every one
    /// of them is finished already.
    /// </summary>
    /// <remarks>
    /// A selection with some of each has its open ones ticked off. It's the one rule for the label
    /// and the action both, so the menu can't say Complete and then reopen.
    /// </remarks>
    /// <param name="tasks">The tasks selected</param>
    /// <returns>True when the command would reopen them</returns>
    public static bool Reopens(IReadOnlyList<TaskRow> tasks) => tasks.Count > 0 && tasks.All(t => t.Completed);

    /// <summary>The priority a command sets, or null when it sets none.</summary>
    public static Priority? PriorityOf(AppCommand command) => command switch
    {
        AppCommand.Priority1 => Priority.P1,
        AppCommand.Priority2 => Priority.P2,
        AppCommand.Priority3 => Priority.P3,
        AppCommand.Priority4 => Priority.P4,
        _ => null,
    };

    /// <summary>
    /// The commands that change the account, which are greyed while Todoist has turned the token
    /// away and the account is held read-only.
    /// </summary>
    /// <remarks>
    /// Show in Todoist only opens a page, for a task or a sidebar row alike, and showing a task in
    /// its project only opens a view. Undo is greyed by its own rule, since the engine says there's
    /// nothing to undo while it's waiting.
    /// </remarks>
    public static bool IsWrite(AppCommand command)
        => (IsTaskCommand(command) && command is not (AppCommand.ShowInProject or AppCommand.ShowInTodoist))
           || (IsSelectionCommand(command) && command is not AppCommand.ShowSelectionInTodoist)
           || command is AppCommand.NewTask or AppCommand.NewProject or AppCommand.NewSection or AppCommand.QuickAdd;

    /// <summary>
    /// What the account has to be allowed to do in a project before a command can be run there.
    /// </summary>
    /// <remarks>
    /// Every role can set reminders, so only a frozen project refuses those. Starring a project and
    /// moving one need nothing, being about the account's own list. Quick add names its project as it
    /// goes, so there's none to ask about until it's sent.
    /// </remarks>
    /// <param name="command">The command</param>
    /// <param name="selection">The kind of sidebar row it's for, which some of them turn on</param>
    /// <returns>What it takes, which is nothing for a command no project has a say in</returns>
    public static ProjectActions Needs(AppCommand command, SidebarKind? selection = null) => command switch
    {
        AppCommand.ToggleComplete => ProjectActions.CompleteTasks,
        AppCommand.Reminders => ProjectActions.Remind,
        AppCommand.ShowInProject or AppCommand.ShowInTodoist => ProjectActions.None,
        _ when IsTaskCommand(command) => ProjectActions.EditTasks,

        AppCommand.NewTask or AppCommand.NewSection => ProjectActions.EditTasks,

        AppCommand.RenameSelection or AppCommand.DeleteSelection or AppCommand.MoveSelectionUp or AppCommand.MoveSelectionDown
            when selection is SidebarKind.Section => ProjectActions.EditTasks,

        AppCommand.RenameSelection when selection is SidebarKind.Project => ProjectActions.Rename,
        AppCommand.DeleteSelection when selection is SidebarKind.Project => ProjectActions.Delete,

        _ => ProjectActions.None,
    };

    /// <summary>How a command should be shown, given what is currently selected.</summary>
    public static CommandState StateOf(AppCommand command, CommandContext context)
    {
        if (command is AppCommand.NewTask or AppCommand.NewSection && context.OpenView is { } view)
        {
            context = context with { Selection = view, SelectionAbilities = context.OpenViewAbilities };
        }

        var state = Unguarded(command, context);
        var allowed = IsTaskCommand(command) ? context.Can.Allowed : context.SelectionCan.Allowed;

        return (context.ReconnectNeeded && IsWrite(command)) || !allowed.HasFlag(Needs(command, context.Selection?.Kind))
            ? state with { Enabled = false }
            : state;
    }

    /// <summary>How a command would be shown if the account could be written to.</summary>
    private static CommandState Unguarded(AppCommand command, CommandContext context)
    {
        var task = context.Task;
        var selected = context.Selected;
        var can = context.Can;

        return command switch
        {
            // Ticking off a task that is already done means putting it back, so the one action
            // wears the label the row has earned.
            AppCommand.ToggleComplete => new CommandState(
                Reopens(selected) ? Strings.CommandReopen : Strings.CommandComplete,
                selected.Count > 0),

            // No ellipsis: the editor opens on the row itself rather than in a dialog.
            AppCommand.Rename => Task(Strings.CommandRename),

            AppCommand.Due => new CommandState(Strings.CommandDue, selected.Count > 0),

            // Ticked on the day the tasks are already due, the way Priority ticks the one they have,
            // and greyed where the account hasn't said which day the entry means.
            AppCommand.DueToday => Scheduled(Strings.CommandDueToday),
            AppCommand.DueTomorrow => Scheduled(Strings.CommandDueTomorrow),
            AppCommand.DueWeekend => Scheduled(Strings.CommandDueWeekend),
            AppCommand.DueNextWeek => Scheduled(Strings.CommandDueNextWeek),

            // Greyed when there's no due date among them to take away.
            AppCommand.DueNone => new CommandState(Strings.CommandDueNone, selected.Any(t => t.Due.Length > 0)),

            AppCommand.Deadline => new CommandState(Strings.CommandDeadline, selected.Count > 0),
            AppCommand.Labels => Task(Strings.CommandLabels),

            // Left offered on a plan without reminders: the dialog is where the user can see what
            // they'd be getting, and it refuses the save itself rather than being absent here.
            AppCommand.Reminders => Task(Strings.CommandReminders),

            // Ticked over several only when they all have it, since that's the one a press would
            // change nothing on.
            AppCommand.Priority1 or AppCommand.Priority2 or AppCommand.Priority3 or AppCommand.Priority4
                when PriorityOf(command) is { } priority
                => new CommandState(
                    PriorityLabel(priority),
                    selected.Count > 0,
                    selected.Count > 0 && selected.All(t => t.Priority == priority)),

            AppCommand.Indent => new CommandState(Strings.CommandIndent, can.CanIndent),
            AppCommand.Outdent => new CommandState(Strings.CommandOutdent, can.CanOutdent),
            AppCommand.MoveUp => new CommandState(Strings.CommandMoveUp, can.CanMoveUp),
            AppCommand.MoveDown => new CommandState(Strings.CommandMoveDown, can.CanMoveDown),
            AppCommand.MoveTo => new CommandState(Strings.CommandMoveTo, can.CanMoveTo),

            // Named for the project, so it says where it goes. Greyed in a view that's already one
            // project, and over several tasks, which needn't share one.
            AppCommand.ShowInProject => task is not null && context.ProjectToShow is { } project
                ? new CommandState(string.Format(CultureInfo.CurrentCulture, Strings.CommandShowInProject, project), true)
                : new CommandState(Strings.CommandShowInProjectNone, false),

            // No ellipsis: nothing opens here to ask anything, the browser just goes to the task.
            AppCommand.ShowInTodoist => new CommandState(Strings.CommandShowInTodoist, can.CanShowInTodoist),

            AppCommand.Delete => new CommandState(Strings.CommandDelete, selected.Count > 0),

            // Not on a task that is finished with — a sub-task of one would be work filed under
            // something already ticked off, where nothing on screen would ever show it as due — and
            // not on one already as deep as Todoist will hold. Asked of the model rather than the
            // row, whose indent is only how deep it sits in this view.
            AppCommand.NewSubtask => new CommandState(
                Strings.CommandNewSubtask,
                task is { Completed: false } && can.CanAddSubtask),

            // A folder can be renamed and nothing else, so it's only here that it's one of the kinds.
            AppCommand.RenameSelection when context.Selection?.Kind is SidebarKind.Folder
                => new CommandState(Strings.CommandRenameFolder, true),

            // Named for what is selected, because "Rename" over a sidebar holding projects,
            // sections and labels doesn't say which of the three is about to change.
            AppCommand.RenameSelection => Selection(
                Strings.CommandRenameProject,
                Strings.CommandRenameSection,
                Strings.CommandRenameLabel),

            AppCommand.DeleteSelection => Selection(
                Strings.CommandDeleteProject,
                Strings.CommandDeleteSection,
                Strings.CommandDeleteLabel),

            AppCommand.ToggleFavourite => Favourite(context.Selection),

            // Named for the thing rather than "Move up", which over a sidebar holding six kinds of
            // row doesn't say what is about to shift. Greyed at the ends of the list, and over
            // anything that isn't a project or a section, the same as the two above.
            AppCommand.MoveSelectionUp => new CommandState(
                Structure(Strings.CommandMoveProjectUp, Strings.CommandMoveSectionUp),
                context.SelectionCan.CanMoveUp),

            AppCommand.MoveSelectionDown => new CommandState(
                Structure(Strings.CommandMoveProjectDown, Strings.CommandMoveSectionDown),
                context.SelectionCan.CanMoveDown),

            // Named for the thing, like the entries above, so the palette can tell it from the
            // task's own. A project or a saved filter, which are the rows with a page of their own;
            // greyed and named for a project over anything else, and over a project that hasn't
            // synced yet.
            AppCommand.ShowSelectionInTodoist => new CommandState(
                context.Selection?.Kind is SidebarKind.Filter or SidebarKind.WorkspaceFilter
                    ? Strings.CommandShowFilterInTodoist
                    : Strings.CommandShowProjectInTodoist,
                context.SelectionCan.CanShowInTodoist),

            // Greyed where the view has nothing to start a task with — Upcoming, All, a saved filter
            // — which Quick add, starting from nothing, is still there for.
            AppCommand.NewTask => new CommandState(Strings.CommandNewTask, context.NewTaskText is not null),
            AppCommand.NewProject => Always(Strings.CommandNewProject),

            // A section belongs to a project, so there has to be one under the sidebar to put it in.
            AppCommand.NewSection => new CommandState(
                Strings.CommandNewSection,
                context.Selection?.Kind is SidebarKind.Project),

            AppCommand.QuickAdd => Always(Strings.CommandQuickAdd),
            AppCommand.SyncNow => Always(Strings.CommandSyncNow),

            // Always offered, empty or not: a window that says "nothing yet" answers the question,
            // and a greyed entry leaves the user wondering what would fill it.
            AppCommand.History => Always(Strings.CommandHistory),
            AppCommand.ToggleCompleted => new CommandState(
                Strings.CommandCompletedTasks,
                true,
                context.ShowingCompleted),

            // Ticked for the open view alone. Greyed in a project, the Inbox and the rest that have
            // every sub-task already, where there's nothing for it to bring in.
            AppCommand.ToggleSubtasks => new CommandState(
                Strings.CommandSubtasks,
                context.CanShowSubtasks,
                context.ShowingSubtasks),

            // Ticked for the setting, which holds for every project, and greyed where the open view
            // isn't a project with sections, since flipping it there would change nothing on screen.
            AppCommand.GroupBySection => new CommandState(
                Strings.CommandGroupBySection,
                context.CanGroupBySection,
                context.GroupingBySection),

            // One of these is ticked for the open view, None when it isn't grouped by a column.
            // Each column's is greyed where the view can't be grouped by it, Due in Upcoming say.
            AppCommand.GroupByNone => new CommandState(
                Strings.CommandGroupByNone,
                context.Groupable is { Count: > 0 },
                context.GroupedBy == TaskColumn.None),
            AppCommand.GroupByPriority => GroupBy(Strings.CommandGroupByPriority, TaskColumn.Priority),
            AppCommand.GroupByProject => GroupBy(Strings.CommandGroupByProject, TaskColumn.Project),
            AppCommand.GroupByDue => GroupBy(Strings.CommandGroupByDue, TaskColumn.Due),
            AppCommand.GroupByDeadline => GroupBy(Strings.CommandGroupByDeadline, TaskColumn.Deadline),
            AppCommand.GroupByLabels => GroupBy(Strings.CommandGroupByLabels, TaskColumn.Labels),

            // Ticked for each column that's showing. The task's own is always ticked and always
            // greyed: it's listed so the menu names every column, but it can't be taken away.
            AppCommand.ColumnTask => Column(Strings.CommandColumnTask, TaskColumn.Content),
            AppCommand.ColumnPriority => Column(Strings.CommandColumnPriority, TaskColumn.Priority),
            AppCommand.ColumnProject => Column(Strings.CommandColumnProject, TaskColumn.Project),
            AppCommand.ColumnSection => Column(Strings.CommandColumnSection, TaskColumn.Section),
            AppCommand.ColumnDue => Column(Strings.CommandColumnDue, TaskColumn.Due),
            AppCommand.ColumnDeadline => Column(Strings.CommandColumnDeadline, TaskColumn.Deadline),
            AppCommand.ColumnLabels => Column(Strings.CommandColumnLabels, TaskColumn.Labels),
            AppCommand.ColumnCreated => Column(Strings.CommandColumnCreated, TaskColumn.Created),
            AppCommand.ColumnCompleted => Column(Strings.CommandColumnCompleted, TaskColumn.Completed),

            // Always offered while there's an outline. It puts the widths back as well as which
            // columns show, and the widths aren't something the menu is told.
            AppCommand.ResetColumns => new CommandState(Strings.CommandResetColumns, context.ShownColumns is not null),

            // Folding the whole view at once, which the expander on a row does one task at a time.
            // Each is greyed when there is nothing left for it to do, which is also how the pair
            // says which way the outline currently stands.
            AppCommand.ExpandAll => new CommandState(Strings.CommandExpandAll, context.CanExpandAll),
            AppCommand.CollapseAll => new CommandState(Strings.CommandCollapseAll, context.CanCollapseAll),

            // The way back from a sorted outline. Greyed when it is already in the account's own
            // order, which is also how the entry says which of the two you are looking at.
            AppCommand.SortDefault => new CommandState(
                Strings.CommandDefaultOrder,
                !(context.Sort ?? TaskSort.Default).IsDefault),

            // One name, with the tick saying whether the panel is open. An entry that renames itself
            // is a different entry each time you look, and the tick is already there to say it.
            //
            // "Details" and not "Description": the panel carries the comments as well now, on a tab
            // of their own, and nothing narrower would still be true of it.
            AppCommand.ToggleDescription => new CommandState(
                Strings.CommandDetails,
                true,
                context.ShowingDescription),

            // The two tabs the panel holds, each named for what it puts in front. Neither is a
            // toggle and neither carries a tick: they say where to go rather than what is on.
            //
            // Greyed on the tab already in front, which is the rule every other entry here is
            // greyed by — running it now would do nothing. A shut panel greys neither, since from
            // there both have somewhere to take you.
            AppCommand.ViewDescription => new CommandState(
                Strings.CommandViewDescription,
                !context.ShowingDescription || context.ShowingComments),

            AppCommand.ViewComments => new CommandState(
                Strings.CommandViewComments,
                !context.ShowingDescription || !context.ShowingComments),

            // An action, like Rename, and not a switch: it opens the description's markdown, from
            // wherever the keyboard is, and Escape is the way out. So no tick, and greyed while the
            // markdown is already in front, where running it would do nothing. Greyed too where
            // nothing typed would be kept.
            AppCommand.EditDescription => new CommandState(
                Strings.CommandEditDescription,
                context.CanWriteDescription
                    && !(context.ShowingDescription && !context.ShowingComments && context.WritingDescription)),

            // The description panel already zooms to the wheel; these are the same thing said out
            // loud, for anybody who doesn't know the wheel does it. Offered on the same terms as
            // editing, because the comments the pane also shows aren't text it can scale.
            AppCommand.ZoomIn => new CommandState(Strings.CommandZoomIn, Scalable(context)),
            AppCommand.ZoomOut => new CommandState(Strings.CommandZoomOut, Scalable(context)),

            // The way back, greyed while there is nothing to come back from — which is also how the
            // entry says whether the panel is at its own size, the same as Default order above.
            AppCommand.ZoomReset => new CommandState(Strings.CommandZoomReset, Scalable(context) && context.Zoomed),

            AppCommand.Undo => new CommandState(Strings.CommandUndo, context.CanUndo),
            AppCommand.Redo => new CommandState(Strings.CommandRedo, context.CanRedo),
            AppCommand.Search => Always(Strings.CommandSearch),
            AppCommand.Palette => Always(Strings.CommandPalette),
            AppCommand.PreviousView => Always(Strings.CommandPreviousView),
            AppCommand.NextView => Always(Strings.CommandNextView),
            AppCommand.Settings => Always(Strings.CommandSettings),
            AppCommand.CheckForUpdates => Always(Strings.CommandCheckForUpdates),
            AppCommand.About => Always(Strings.CommandAbout),

            // Only while there's a token to replace. The ellipsis is for the dialog it opens.
            AppCommand.Reconnect => new CommandState(Strings.CommandReconnect, context.ReconnectNeeded),

            // The ellipsis is for the question it asks first, about what signing out takes with it.
            AppCommand.SignOut => Always(Strings.CommandSignOut),

            AppCommand.Exit => Always(Strings.CommandExit),

            _ => new CommandState(string.Empty, false),
        };

        CommandState Task(string label) => new(label, task is not null);

        CommandState Always(string label) => new(label, true);

        CommandState GroupBy(string label, TaskColumn column)
            => new(label, context.Groupable?.Contains(column) == true, context.GroupedBy == column);

        CommandState Column(string label, TaskColumn column)
            => new(
                label,
                context.ShownColumns is not null && OutlineColumns.CanHide(column),
                context.ShownColumns?.Contains(column) == true || column == TaskColumn.Content);

        // The day beside the label, the way Todoist's scheduler shows it: the weekday alone for the
        // next two days, and the date with it further out, where the weekday alone could be either
        // of two.
        CommandState Scheduled(string label)
        {
            if (context.Schedule?.For(command) is not { } day)
                return new(label, false);

            var near = day <= context.Schedule.Today.AddDays(1);
            var hint = near
                ? DisplayDates.Weekday(day, CultureInfo.CurrentCulture)
                : DisplayDates.WeekdayDayMonth(day, CultureInfo.CurrentCulture);

            return new(label, selected.Count > 0, selected.Count > 0 && selected.All(t => t.DueOn == day), hint);
        }

        // The panel has something in it that can be scaled: the description, either way round. The
        // comments it also shows are drawn rather than set in text, so there is nothing to scale.
        static bool Scalable(CommandContext at) => at.ShowingDescription && !at.ShowingComments;

        // The two kinds that have an order of their own. A label is sorted by the account and a
        // smart view is in a list nobody chose, so neither is something to move.
        string Structure(string project, string section)
            => context.Selection?.Kind is SidebarKind.Section ? section : project;

        // Only the three kinds the sidebar lets you rename and delete; a smart view or a saved
        // filter is not ours to change from here.
        //
        // Greyed over one of those, and named for a project while it is. "Rename item" left the
        // reader to work out which item, and over Today the answer was none — so the greyed entry
        // read as a thing that should have worked. Naming the commonest of the three says what the
        // entry is for at the same time as saying it can't be used on this.
        //
        // A whole phrase for each kind rather than one with the noun dropped in, since a language
        // that changes the noun's ending or article with the verb couldn't translate the pattern.
        //
        // Not over the Inbox either, which Todoist won't rename or delete: offered, the delete took
        // every Inbox task off the list until the server's refusal put them back.
        CommandState Selection(string project, string section, string label) => context.Selection?.Kind switch
        {
            SidebarKind.Project => new(project, context.Selection is not { IsInbox: true }),
            SidebarKind.Section => new(section, true),
            SidebarKind.Label => new(label, true),
            _ => new(project, false),
        };
    }

    /// <summary>
    /// The favourite toggle, which says which way it would go. Only projects and labels: a section
    /// has no star of its own, and a saved filter's belongs to the account rather than to us.
    /// </summary>
    private static CommandState Favourite(SidebarNode? node)
    {
        var eligible = node?.Kind is SidebarKind.Project or SidebarKind.Label;
        return new CommandState(
            node is { IsFavorite: true } ? Strings.CommandRemoveFromFavourites : Strings.CommandAddToFavourites,
            eligible);
    }

    /// <summary>
    /// A priority written out, the way the Priority menu names it.
    /// </summary>
    /// <remarks>
    /// The one place a priority's words are chosen, so the menu and anything else that names a
    /// priority can't come to disagree.
    /// </remarks>
    /// <param name="priority">The priority to name</param>
    /// <returns>Its name in the user's language</returns>
    public static string PriorityLabel(Priority priority) => priority switch
    {
        Priority.P1 => Strings.CommandPriority1,
        Priority.P2 => Strings.CommandPriority2,
        Priority.P3 => Strings.CommandPriority3,
        _ => Strings.CommandPriority4,
    };

    /// <summary>The column a Group By command groups by.</summary>
    /// <param name="command">The command</param>
    /// <returns>The column, <see cref="TaskColumn.None"/> for the one that stops grouping, or null for any other command</returns>
    public static TaskColumn? GroupColumnOf(AppCommand command) => command switch
    {
        AppCommand.GroupByNone => TaskColumn.None,
        AppCommand.GroupByPriority => TaskColumn.Priority,
        AppCommand.GroupByProject => TaskColumn.Project,
        AppCommand.GroupByDue => TaskColumn.Due,
        AppCommand.GroupByDeadline => TaskColumn.Deadline,
        AppCommand.GroupByLabels => TaskColumn.Labels,
        _ => null,
    };

    /// <summary>The Group By command for a column.</summary>
    /// <param name="column">The column</param>
    /// <returns>The command, or <see cref="AppCommand.None"/> for a column that can't be grouped by</returns>
    public static AppCommand GroupCommandFor(TaskColumn column) => column switch
    {
        TaskColumn.Priority => AppCommand.GroupByPriority,
        TaskColumn.Project => AppCommand.GroupByProject,
        TaskColumn.Due => AppCommand.GroupByDue,
        TaskColumn.Deadline => AppCommand.GroupByDeadline,
        TaskColumn.Labels => AppCommand.GroupByLabels,
        _ => AppCommand.None,
    };

    /// <summary>The column a Columns command shows or hides.</summary>
    /// <param name="command">The command</param>
    /// <returns>The column, or null for any other command</returns>
    public static TaskColumn? ShownColumnOf(AppCommand command) => command switch
    {
        AppCommand.ColumnTask => TaskColumn.Content,
        AppCommand.ColumnPriority => TaskColumn.Priority,
        AppCommand.ColumnProject => TaskColumn.Project,
        AppCommand.ColumnSection => TaskColumn.Section,
        AppCommand.ColumnDue => TaskColumn.Due,
        AppCommand.ColumnDeadline => TaskColumn.Deadline,
        AppCommand.ColumnLabels => TaskColumn.Labels,
        AppCommand.ColumnCreated => TaskColumn.Created,
        AppCommand.ColumnCompleted => TaskColumn.Completed,
        _ => null,
    };

    /// <summary>The Columns command that shows or hides a column.</summary>
    /// <param name="column">The column</param>
    /// <returns>The command, or <see cref="AppCommand.None"/> for no column</returns>
    public static AppCommand ShowCommandFor(TaskColumn column) => column switch
    {
        TaskColumn.Content => AppCommand.ColumnTask,
        TaskColumn.Priority => AppCommand.ColumnPriority,
        TaskColumn.Project => AppCommand.ColumnProject,
        TaskColumn.Section => AppCommand.ColumnSection,
        TaskColumn.Due => AppCommand.ColumnDue,
        TaskColumn.Deadline => AppCommand.ColumnDeadline,
        TaskColumn.Labels => AppCommand.ColumnLabels,
        TaskColumn.Created => AppCommand.ColumnCreated,
        TaskColumn.Completed => AppCommand.ColumnCompleted,
        _ => AppCommand.None,
    };

    /// <summary>A column's name as the Columns menus list it, without the word "column" the palette needs.</summary>
    /// <param name="column">The column</param>
    /// <returns>Its name in the user's language</returns>
    public static string ColumnName(TaskColumn column) => column switch
    {
        TaskColumn.Content => Strings.ColumnNameTask,
        TaskColumn.Priority => Strings.ColumnNamePriority,
        TaskColumn.Project => Strings.ColumnNameProject,
        TaskColumn.Section => Strings.ColumnNameSection,
        TaskColumn.Due => Strings.ColumnNameDue,
        TaskColumn.Deadline => Strings.ColumnNameDeadline,
        TaskColumn.Labels => Strings.ColumnNameLabels,
        TaskColumn.Created => Strings.ColumnNameCreated,
        TaskColumn.Completed => Strings.ColumnNameCompleted,
        _ => string.Empty,
    };
}
