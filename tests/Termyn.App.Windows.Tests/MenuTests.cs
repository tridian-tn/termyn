using System.Runtime.InteropServices;
using Termyn.Core.Model;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// The menus as they are actually built — the strips that go on screen, rather than the lists they
/// are built from.
/// </summary>
public class MenuTests
{
    private static TaskRow Row(Priority priority = Priority.P4, bool completed = false, int depth = 0)
        => new("i1", "Write it up", priority, "Work", string.Empty, [], depth, Completed: completed);

    /// <summary>Days for the Schedule entries, as the window always has once the account has synced.</summary>
    private static readonly ScheduleDays Days = ScheduleDays.From(new DateOnly(2026, 10, 27), DayOfWeek.Saturday, DayOfWeek.Monday);

    private static CommandContext OnTask(
        TaskRow? row = null,
        TaskAbilities? can = null,
        bool completed = false,
        int depth = 0)
        => new(
            row ?? Row(completed: completed, depth: depth),
            can ?? new TaskAbilities(true, true, true, true, true, true, true),
            Schedule: Days,
            CanWriteDescription: true);

    private static SidebarNode Node(SidebarKind kind, bool favourite = false)
        => new(kind, "id", "Work", 1, "key", IsFavorite: favourite);

    /// <summary>A built menu and the commands its items have raised so far.</summary>
    private sealed record Built(ContextMenuStrip Menu, List<AppCommand> Ran) : IDisposable
    {
        public void Dispose() => Menu.Dispose();
    }

    private static Built Build(IReadOnlyList<MenuEntry> entries, CommandContext context)
    {
        var ran = new List<AppCommand>();
        var menu = new ContextMenuStrip();
        MainForm.FillMenu(menu.Items, entries, context, Shortcuts.ShortcutFor, ran.Add);
        return new Built(menu, ran);
    }

    private static Built BuildTaskMenu(CommandContext context) => Build(Menus.TaskContext, context);

    private static IEnumerable<ToolStripMenuItem> Every(ToolStripItemCollection items)
    {
        foreach (var item in items.OfType<ToolStripMenuItem>())
        {
            yield return item;
            foreach (var child in Every(item.DropDownItems))
                yield return child;
        }
    }

    private static ToolStripMenuItem Find(Built built, string label)
        => Every(built.Menu.Items).Single(i => i.Text == label);

    // ---- What is offered -----------------------------------------------------------------------

    [WinFormsFact]
    public void The_Task_menu_and_the_right_click_menu_hold_the_same_actions()
    {
        // Requirement, not coincidence: they are the same list, so an action can't be added to one
        // and forgotten in the other.
        var bar = Menus.Bar.Single(e => e.Heading == "&Task");

        Assert.Equal(
            Menus.Commands(Menus.TaskContext).ToArray(),
            Menus.Commands(bar.Children ?? []).ToArray());
    }

    [WinFormsFact]
    public void Every_action_the_outline_takes_on_a_task_is_in_the_task_menu()
    {
        Assert.Equal(
            [
                AppCommand.ToggleComplete,
                AppCommand.Rename,
                AppCommand.EditDescription,
                AppCommand.NewSubtask,
                AppCommand.Due,
                AppCommand.DueToday,
                AppCommand.DueTomorrow,
                AppCommand.DueWeekend,
                AppCommand.DueNextWeek,
                AppCommand.DueNone,
                AppCommand.Deadline,
                AppCommand.Priority1,
                AppCommand.Priority2,
                AppCommand.Priority3,
                AppCommand.Priority4,
                AppCommand.Labels,
                AppCommand.Reminders,
                AppCommand.Indent,
                AppCommand.Outdent,
                AppCommand.MoveUp,
                AppCommand.MoveDown,
                AppCommand.MoveTo,
                AppCommand.ShowInProject,
                AppCommand.ShowInTodoist,
                AppCommand.Delete,
            ],
            Menus.Commands(Menus.TaskContext).ToArray());
    }

    [WinFormsFact]
    public void Showing_a_task_elsewhere_is_in_both_task_menus_in_a_group_of_its_own()
    {
        // Asked for on the right-click as well as in the Task menu, which are one list. Ruled off
        // from the moves above, since neither changes anything, and from Delete below, which keeps
        // to itself.
        var bar = Menus.Bar.Single(e => e.Heading == "&Task");

        Assert.Contains(AppCommand.ShowInTodoist, Menus.Commands(Menus.TaskContext));
        Assert.Contains(AppCommand.ShowInTodoist, Menus.Commands(bar.Children ?? []));

        using var built = BuildTaskMenu(OnTask());
        var items = built.Menu.Items.Cast<ToolStripItem>().ToList();
        var show = items.IndexOf(Find(built, "Show in Todoist"));

        Assert.Equal("Show in project", items[show - 1].Text);
        Assert.IsType<ToolStripSeparator>(items[show - 2]);
        Assert.Equal("Move to…", items[show - 3].Text);
        Assert.IsType<ToolStripSeparator>(items[show + 1]);
        Assert.Equal("Delete", items[show + 2].Text);
    }

    [WinFormsFact]
    public void Moving_a_task_elsewhere_sits_with_the_moves_in_both_task_menus()
    {
        // Asked for in the Task menu and on the right-click, which are one list — so checking both
        // here is checking that stays true rather than checking two things.
        var bar = Menus.Bar.Single(e => e.Heading == "&Task");

        Assert.Contains(AppCommand.MoveTo, Menus.Commands(Menus.TaskContext));
        Assert.Contains(AppCommand.MoveTo, Menus.Commands(bar.Children ?? []));

        using var built = BuildTaskMenu(OnTask());
        var items = built.Menu.Items.Cast<ToolStripItem>().ToList();
        var move = items.IndexOf(Find(built, "Move to…"));

        // In the group that says where a task sits, and not ruled off from it.
        Assert.Equal("Move down", items[move - 1].Text);
        Assert.IsType<ToolStripSeparator>(items[move + 1]);
    }

    [WinFormsFact]
    public void The_menu_bar_is_laid_out_in_the_expected_order()
        => Assert.Equal(
            ["&File", "&Edit", "&View", "&Task", "&Organise", "&Help"],
            Menus.Bar.Select(e => e.Heading ?? string.Empty).ToArray());

    [WinFormsFact]
    public void Every_command_the_app_can_run_is_somewhere_in_the_menu_bar()
    {
        // The bar is meant to be the whole of what the app does, so that nothing is reachable only
        // by a keystroke nobody has been told about. Quick-add is the exception in reverse: it has
        // no place in a list of the app's own commands beyond File, where it already is.
        var inTheBar = Menus.Commands(Menus.Bar).ToHashSet();

        var missing = Enum.GetValues<AppCommand>()
            .Where(c => c != AppCommand.None)
            .Where(c => !inTheBar.Contains(c))
            .ToList();

        Assert.Empty(missing);
    }

    // ---- Naming and ticking --------------------------------------------------------------------

    [WinFormsFact]
    public void A_task_still_to_do_is_offered_completion()
    {
        using var built = BuildTaskMenu(OnTask());

        Assert.Contains(Every(built.Menu.Items), i => i.Text == "Complete");
    }

    [WinFormsFact]
    public void A_task_already_done_is_offered_reopening_instead()
    {
        using var built = BuildTaskMenu(OnTask(Row(completed: true)));

        var labels = Every(built.Menu.Items).Select(i => i.Text).ToList();

        Assert.Contains("Reopen", labels);
        Assert.DoesNotContain("Complete", labels);
    }

    [WinFormsFact]
    public void The_Schedule_submenu_sits_directly_under_the_due_date()
    {
        using var built = BuildTaskMenu(OnTask());

        var items = built.Menu.Items.Cast<ToolStripItem>().ToList();
        var schedule = Assert.IsType<ToolStripMenuItem>(items[items.IndexOf(Find(built, "Due date…")) + 1]);

        Assert.Equal("&Schedule", schedule.Text);
        Assert.Equal(
            ["Today", "Tomorrow", "This weekend", "Next week", "No date"],
            schedule.DropDownItems.OfType<ToolStripMenuItem>().Select(i => i.Text).ToArray());

        // No date is ruled off from the four that set one.
        Assert.IsType<ToolStripSeparator>(schedule.DropDownItems[4]);
    }

    [WinFormsFact]
    public void A_Schedule_entry_shows_its_day_where_a_shortcut_would_go()
    {
        using var _ = new CultureScope("en-GB");
        using var built = BuildTaskMenu(OnTask());

        Assert.Equal("Wed", Find(built, "Tomorrow").ShortcutKeyDisplayString);

        Find(built, "Next week").PerformClick();
        Assert.Equal([AppCommand.DueNextWeek], built.Ran);
    }

    [WinFormsFact]
    public void The_priority_the_task_is_on_is_ticked()
    {
        using var built = BuildTaskMenu(OnTask(Row(Priority.P2)));

        Assert.Equal("Priority 2 — high", Assert.Single(Every(built.Menu.Items), i => i.Checked).Text);
    }

    [WinFormsFact]
    public void The_sidebar_actions_are_named_for_what_is_selected()
    {
        using var project = Build(Organise, new CommandContext(Selection: Node(SidebarKind.Project)));
        using var label = Build(Organise, new CommandContext(Selection: Node(SidebarKind.Label)));

        // "Rename" alone over a sidebar holding projects, sections and labels doesn't say which of
        // the three is about to change.
        Assert.Contains(Every(project.Menu.Items), i => i.Text == "Rename project");
        Assert.Contains(Every(label.Menu.Items), i => i.Text == "Delete label");
    }

    [WinFormsFact]
    public void Moving_a_row_is_in_the_Organise_menu_and_nowhere_else()
    {
        // It belongs with the sidebar's own actions, in a group of its own at the end — moving a
        // project has no business sitting next to the entry that renames one.
        var moves = new[] { AppCommand.MoveSelectionUp, AppCommand.MoveSelectionDown };

        Assert.All(moves, c => Assert.Contains(c, Menus.Commands(Organise)));
        Assert.All(moves, c => Assert.DoesNotContain(c, Menus.Commands(Menus.TaskContext)));
    }

    [WinFormsFact]
    public void Signing_out_sits_with_exit_at_the_bottom_of_the_File_menu()
    {
        // The two ways out, together and ruled off from everything else with the way back in above
        // them, and Exit last where a File menu always keeps it.
        var file = Menus.Bar.Single(e => e.Heading == "&File");
        using var built = Build(file.Children ?? [], CommandContext.Empty);
        var items = built.Menu.Items.Cast<ToolStripItem>().ToList();
        var signOut = items.IndexOf(Find(built, "Sign out…"));

        Assert.Equal("Reconnect…", items[signOut - 1].Text);
        Assert.IsType<ToolStripSeparator>(items[signOut - 2]);
        Assert.Equal("Exit", items[signOut + 1].Text);
        Assert.Equal(items.Count - 1, signOut + 1);
        Assert.True(items[signOut].Enabled);
    }

    [WinFormsFact]
    public void Reconnecting_is_offered_only_once_the_token_has_been_turned_away()
    {
        var file = Menus.Bar.Single(e => e.Heading == "&File");

        using var signedIn = Build(file.Children ?? [], CommandContext.Empty);
        using var turnedAway = Build(file.Children ?? [], new CommandContext(ReconnectNeeded: true));

        Assert.False(Find(signedIn, "Reconnect…").Enabled);
        Assert.True(Find(turnedAway, "Reconnect…").Enabled);
    }

    [WinFormsFact]
    public void The_favourite_entry_says_which_way_it_would_go()
    {
        using var plain = Build(Organise, new CommandContext(Selection: Node(SidebarKind.Project)));
        using var starred = Build(Organise, new CommandContext(Selection: Node(SidebarKind.Project, favourite: true)));

        Assert.Contains(Every(plain.Menu.Items), i => i.Text == "Add to favourites");
        Assert.Contains(Every(starred.Menu.Items), i => i.Text == "Remove from favourites");
    }

    // ---- What is greyed ------------------------------------------------------------------------

    [WinFormsFact]
    public void With_no_task_selected_nothing_in_the_task_menu_can_be_run()
    {
        using var built = BuildTaskMenu(CommandContext.Empty);

        var runnable = Every(built.Menu.Items).Where(i => i.DropDownItems.Count == 0);

        Assert.All(runnable, i => Assert.False(i.Enabled, $"{i.Text} was offered with no task selected"));
    }

    [WinFormsFact]
    public void A_submenu_with_nothing_runnable_in_it_is_greyed_too()
    {
        using var built = BuildTaskMenu(CommandContext.Empty);

        // Left enabled it would open onto four greyed priorities, which is a longer way of saying
        // the same thing.
        Assert.False(Find(built, "&Priority").Enabled);
    }

    [WinFormsFact]
    public void A_task_at_the_bottom_of_its_list_is_not_offered_a_move_down()
    {
        using var built = BuildTaskMenu(OnTask(can: new TaskAbilities(CanMoveUp: true, CanMoveDown: false)));

        Assert.True(Find(built, "Move up").Enabled);
        Assert.False(Find(built, "Move down").Enabled);
    }

    [WinFormsFact]
    public void A_task_as_deep_as_Todoist_holds_is_not_offered_another_level()
    {
        // Four levels below a top-level task is what Todoist takes, so a task already at four can
        // hold nothing further. Greyed rather than offered and refused, since the refusal would
        // come back from the server long after the click. The model says how deep it is: the row's
        // indent is only its depth in this view, nought for one whose parent isn't in it.
        using var shallow = BuildTaskMenu(OnTask(depth: 3, can: new TaskAbilities(CanAddSubtask: true)));
        using var deepest = BuildTaskMenu(OnTask(depth: 0, can: new TaskAbilities(CanAddSubtask: false)));

        Assert.True(Find(shallow, "New sub-task…").Enabled);
        Assert.False(Find(deepest, "New sub-task…").Enabled);
    }

    [WinFormsFact]
    public void A_task_already_done_is_not_offered_a_sub_task()
    {
        // Work filed under something ticked off, which nothing on screen would ever show as due.
        using var built = BuildTaskMenu(OnTask(completed: true));

        Assert.False(Find(built, "New sub-task…").Enabled);
    }

    [WinFormsFact]
    public void The_view_menu_offers_folding_the_whole_outline()
    {
        // The only way to reach these: a row's expander does one task, and nothing else in the
        // window does the lot.
        using var built = Build(Menus.Bar, new CommandContext(CanExpandAll: true, CanCollapseAll: true));

        Assert.True(Find(built, "Expand all").Enabled);
        Assert.True(Find(built, "Collapse all").Enabled);
    }

    [WinFormsFact]
    public void Neither_folding_entry_is_offered_when_it_would_do_nothing()
    {
        // Greyed both ways, which between them is also how the pair says which way the outline
        // currently stands: an all-folded view offers only the opening of it.
        using var folded = Build(Menus.Bar, new CommandContext(CanExpandAll: true, CanCollapseAll: false));

        Assert.True(Find(folded, "Expand all").Enabled);
        Assert.False(Find(folded, "Collapse all").Enabled);

        // And a view with no sub-tasks in it at all offers neither.
        using var flat = Build(Menus.Bar, CommandContext.Empty);

        Assert.False(Find(flat, "Expand all").Enabled);
        Assert.False(Find(flat, "Collapse all").Enabled);
    }

    [WinFormsFact]
    public void A_task_at_the_top_level_is_not_offered_an_outdent()
    {
        using var built = BuildTaskMenu(OnTask(can: new TaskAbilities(CanIndent: true, CanOutdent: false)));

        Assert.True(Find(built, "Indent").Enabled);
        Assert.False(Find(built, "Outdent").Enabled);
    }

    [WinFormsFact]
    public void What_can_be_done_to_a_task_does_not_grey_what_is_always_possible()
    {
        // A task that can't move anywhere can still be renamed, dated and deleted.
        using var built = BuildTaskMenu(OnTask(can: new TaskAbilities()));

        Assert.True(Find(built, "Complete").Enabled);
        Assert.True(Find(built, "Rename").Enabled);
        Assert.True(Find(built, "Due date…").Enabled);
        Assert.True(Find(built, "Delete").Enabled);
        Assert.False(Find(built, "Move up").Enabled);
    }

    [WinFormsFact]
    public void A_task_the_account_no_longer_holds_is_not_offered_somewhere_else_to_go()
    {
        using var archived = BuildTaskMenu(OnTask(can: new TaskAbilities()));
        using var held = BuildTaskMenu(OnTask(can: new TaskAbilities(CanMoveTo: true)));

        Assert.False(Find(archived, "Move to…").Enabled);
        Assert.True(Find(held, "Move to…").Enabled);
    }

    [WinFormsFact]
    public void A_task_todoist_has_not_got_yet_is_not_offered_its_page()
    {
        using var unsynced = BuildTaskMenu(OnTask(can: new TaskAbilities(CanMoveTo: true)));
        using var synced = BuildTaskMenu(OnTask(can: new TaskAbilities(CanShowInTodoist: true)));

        Assert.False(Find(unsynced, "Show in Todoist").Enabled);
        Assert.True(Find(synced, "Show in Todoist").Enabled);
    }

    [WinFormsFact]
    public void Clicking_show_in_todoist_asks_for_it()
    {
        using var built = BuildTaskMenu(OnTask(can: new TaskAbilities(CanShowInTodoist: true)));

        Find(built, "Show in Todoist").PerformClick();

        Assert.Equal([AppCommand.ShowInTodoist], built.Ran);
    }

    [WinFormsFact]
    public void A_projects_ampersand_is_shown_rather_than_read_as_a_mnemonic()
    {
        using var built = BuildTaskMenu(OnTask() with { ProjectToShow = "R&D" });

        Assert.True(Find(built, "Show in R&&D").Enabled);
    }

    [WinFormsTheory]
    [InlineData("ship", "Show in Work", "project:p1")]
    [InlineData("deep", "Show in Work", "project:p1")]
    [InlineData("post", "Show in Inbox", "Inbox")]
    public void Showing_a_task_in_its_project_selects_both(string task, string entry, string row)
    {
        // One of them is under a folded task, so it has no row in the project until that's unfolded.
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "in", """{"id":"in","name":"Inbox","child_order":0,"is_inbox_project":true}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("labels", "l1", """{"id":"l1","name":"urgent","item_order":1}""");
        store.PutResource("items", "top", """{"id":"top","content":"Plan it","project_id":"p1","child_order":1}""");
        store.PutResource("items", "deep", """{"id":"deep","content":"Draft it","project_id":"p1","parent_id":"top","child_order":1,"labels":["urgent"]}""");
        store.PutResource("items", "ship", """{"id":"ship","content":"Ship it","project_id":"p1","child_order":2,"labels":["urgent"]}""");
        store.PutResource("items", "post", """{"id":"post","content":"Post it","project_id":"in","child_order":1,"labels":["urgent"]}""");

        using var window = TestWindow.Build("termyn-show-in-project.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.SetCollapsed("top", true);
        TestWindow.Click(window, "label:urgent");

        var outline = TestWindow.Find<OutlineView>(window);
        outline.SelectId(task);
        Assert.True(window.OpenTaskMenu());
        Every(outline.ContextMenuStrip!.Items).Single(i => i.Text == entry).PerformClick();

        Assert.Equal(row, TestWindow.Highlighted(window));
        Assert.Equal(row, presenter.SelectedKey);
        Assert.Equal(task, outline.SelectedId);

        // There already, so there's nowhere left for it to go.
        Assert.True(window.OpenTaskMenu());
        Assert.False(Every(outline.ContextMenuStrip!.Items).Single(i => i.Text == "Show in project").Enabled);
    }

    [WinFormsFact]
    public void The_key_for_showing_a_task_in_its_project_says_when_its_there_already()
    {
        // From a section, the key would otherwise leave it for the whole project, which the menu
        // doesn't offer there.
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"Next","project_id":"p1","section_order":1}""");
        store.PutResource("items", "ship", """{"id":"ship","content":"Ship it","project_id":"p1","section_id":"s1","child_order":1}""");

        using var window = TestWindow.Build("termyn-show-in-project-already.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        TestWindow.Click(window, "section:s1");
        TestWindow.Find<OutlineView>(window).SelectId("ship");

        window.Run(MainForm.CommandFor(Keys.Control | Keys.Shift | Keys.O, ShortcutScope.Outline));

        Assert.Equal("section:s1", presenter.SelectedKey);
        Assert.Equal("This task is already shown in its project.", TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void A_task_whose_project_has_gone_stays_where_it_is_and_says_so()
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("labels", "l1", """{"id":"l1","name":"urgent","item_order":1}""");
        store.PutResource("items", "ship", """{"id":"ship","content":"Ship it","project_id":"gone","child_order":1,"labels":["urgent"]}""");

        using var window = TestWindow.Build("termyn-show-in-project-gone.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        TestWindow.Click(window, "label:urgent");
        var outline = TestWindow.Find<OutlineView>(window);
        outline.SelectId("ship");

        window.Run(AppCommand.ShowInProject);

        Assert.Equal("label:urgent", presenter.SelectedKey);
        Assert.Equal("label:urgent", TestWindow.Highlighted(window));
        Assert.Equal("ship", outline.SelectedId);
        Assert.Equal("The task or its project is no longer there.", TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void Undo_is_greyed_when_there_is_nothing_to_take_back()
    {
        using var nothing = Build(Edit, CommandContext.Empty);
        using var something = Build(Edit, new CommandContext(CanUndo: true));

        Assert.False(Find(nothing, "Undo").Enabled);
        Assert.True(Find(something, "Undo").Enabled);
    }

    [WinFormsFact]
    public void Redo_is_greyed_when_there_is_nothing_to_do_again()
    {
        using var nothing = Build(Edit, new CommandContext(CanUndo: true));
        using var something = Build(Edit, new CommandContext(CanRedo: true));

        Assert.False(Find(nothing, "Redo").Enabled);
        Assert.True(Find(something, "Redo").Enabled);
    }

    [WinFormsFact]
    public void A_new_section_needs_a_project_to_put_it_in()
    {
        using var nowhere = Build(File, CommandContext.Empty);
        using var project = Build(File, new CommandContext(Selection: Node(SidebarKind.Project)));

        Assert.False(Find(nowhere, "New section").Enabled);
        Assert.True(Find(project, "New section").Enabled);
    }

    [WinFormsFact]
    public void A_section_has_no_star_to_take_off()
    {
        using var built = Build(Organise, new CommandContext(Selection: Node(SidebarKind.Section)));

        // Renameable and deletable, but Todoist gives it no favourite of its own.
        Assert.True(Find(built, "Rename section").Enabled);
        Assert.False(Find(built, "Add to favourites").Enabled);
    }

    [WinFormsTheory]
    [InlineData(SidebarKind.SmartView)]
    [InlineData(SidebarKind.Filter)]
    [InlineData(SidebarKind.Header)]
    [InlineData(null)]
    public void Over_something_it_cannot_rename_the_entry_still_names_a_project(SidebarKind? kind)
    {
        // "Rename item" left the reader to work out which item, and over Today the answer was none
        // — so the greyed entry read as something that ought to have worked. Naming the commonest
        // of the three kinds says what the entry is for while saying it can't be used on this.
        var context = kind is null
            ? CommandContext.Empty
            : new CommandContext(Selection: Node(kind.Value));

        using var built = Build(Organise, context);

        Assert.False(Find(built, "Rename project").Enabled);
        Assert.False(Find(built, "Delete project").Enabled);
    }

    [WinFormsFact]
    public void Nothing_in_the_sidebar_menu_is_offered_over_a_smart_view()
    {
        using var built = Build(Organise, new CommandContext(Selection: Node(SidebarKind.SmartView)));

        Assert.All(Every(built.Menu.Items), i => Assert.False(i.Enabled, $"{i.Text} was offered over Today"));
    }

    [WinFormsFact]
    public void The_way_back_to_the_default_order_is_offered_only_once_there_is_one()
    {
        using var unsorted = Build(View, CommandContext.Empty);
        using var sorted = Build(View, new CommandContext(Sort: new TaskSort(TaskColumn.Due)));

        // Greyed until a column has been clicked, which is also how the entry says which of the
        // two orders you are currently looking at.
        Assert.False(Find(unsorted, "Default order").Enabled);
        Assert.True(Find(sorted, "Default order").Enabled);
    }

    [WinFormsFact]
    public void The_panel_entry_keeps_one_name_and_is_ticked_while_the_panel_is_open()
    {
        // It used to read "Show description" and then "Hide description", which is a different
        // entry each time you look. The tick was already saying which state you were in.
        //
        // "Details" since the panel took the comments onto a tab of their own: it is no longer a
        // description that is being shown and hidden, it is the pair of them.
        using var closed = Build(View, CommandContext.Empty);
        using var open = Build(View, new CommandContext(ShowingDescription: true));

        Assert.False(Find(closed, "Details").Checked);
        Assert.True(Find(open, "Details").Checked);
    }

    [WinFormsFact]
    public void Each_tab_entry_is_greyed_on_the_tab_it_names()
    {
        // The rule every other entry here is greyed by: running it now would do nothing. And it is
        // what says which of the two is in front, now that neither carries a tick.
        using var reading = Build(View, new CommandContext(ShowingDescription: true));
        using var comments = Build(View, new CommandContext(ShowingDescription: true, ShowingComments: true));

        Assert.False(Find(reading, "View description").Enabled);
        Assert.True(Find(reading, "View comments").Enabled);

        Assert.True(Find(comments, "View description").Enabled);
        Assert.False(Find(comments, "View comments").Enabled);
    }

    [WinFormsFact]
    public void A_shut_panel_greys_neither_of_them()
    {
        // From there both have somewhere to take you, so greying either would be refusing a move
        // that works.
        using var closed = Build(View, CommandContext.Empty);

        Assert.True(Find(closed, "View description").Enabled);
        Assert.True(Find(closed, "View comments").Enabled);
    }

    [WinFormsFact]
    public void Writing_in_the_description_is_still_the_description_tab()
    {
        // The markdown and its rendering are two faces of one tab, not a third thing. Typing into
        // it mustn't make "View description" offer to take you somewhere you already are.
        using var writing = Build(View, new CommandContext(ShowingDescription: true, WritingDescription: true));

        Assert.False(Find(writing, "View description").Enabled);
        Assert.True(Find(writing, "View comments").Enabled);
    }

    [WinFormsFact]
    public void Neither_tab_entry_carries_a_tick()
    {
        // The greying says which is in front. A tick as well would be the same fact kept in two
        // places, and two ways of saying it are two things that can disagree.
        using var description = Build(View, new CommandContext(ShowingDescription: true));
        using var comments = Build(View, new CommandContext(ShowingDescription: true, ShowingComments: true));

        Assert.False(Find(description, "View description").Checked);
        Assert.False(Find(description, "View comments").Checked);
        Assert.False(Find(comments, "View description").Checked);
        Assert.False(Find(comments, "View comments").Checked);
    }

    [WinFormsFact]
    public void The_panel_itself_still_says_whether_it_is_open()
    {
        // Details is the toggle of the three and keeps its tick: it is the only one of them that
        // is on or off rather than naming somewhere to go.
        using var closed = Build(View, CommandContext.Empty);
        using var open = Build(View, new CommandContext(ShowingDescription: true));

        Assert.False(Find(closed, "Details").Checked);
        Assert.True(Find(open, "Details").Checked);
    }

    [WinFormsFact]
    public void Zooming_sits_in_the_View_menu_and_follows_the_panel()
    {
        // The wheel has always zoomed the panel and nothing said so. These are that, written down.
        using var closed = Build(View, CommandContext.Empty);
        using var open = Build(View, new CommandContext(ShowingDescription: true));

        Assert.False(Find(closed, "Zoom in").Enabled);
        Assert.False(Find(closed, "Zoom out").Enabled);
        Assert.True(Find(open, "Zoom in").Enabled);
        Assert.True(Find(open, "Zoom out").Enabled);
    }

    [WinFormsFact]
    public void Nothing_in_the_menus_offers_a_projects_comments_any_more()
    {
        // They were an entry of their own — Organise / Comments on project — because the pane could
        // only be aimed at a task. It follows the selection now, so the entry would be a second way
        // to say what standing on a project already says.
        using var bar = Build(Menus.Bar, new CommandContext(Selection: Node(SidebarKind.Project)));

        Assert.DoesNotContain(
            Every(bar.Menu.Items),
            item => item.Text is { } text && text.StartsWith("Comments on", StringComparison.Ordinal));
    }

    [WinFormsFact]
    public void Completed_tasks_keeps_one_name_and_is_ticked_while_they_are_showing()
    {
        // A menu has a tick, so the entry has no reason to rename itself and every reason not to.
        using var hidden = Build(View, CommandContext.Empty);
        using var shown = Build(View, new CommandContext(ShowingCompleted: true));

        Assert.False(Find(hidden, "Completed tasks").Checked);
        Assert.True(Find(shown, "Completed tasks").Checked);
    }

    // ---- Shortcuts and wiring ------------------------------------------------------------------

    [WinFormsFact]
    public void The_shortcuts_shown_are_the_ones_the_outline_answers_to()
    {
        using var built = BuildTaskMenu(OnTask());

        var shown = Every(built.Menu.Items)
            .Where(i => i.DropDownItems.Count == 0)
            .ToDictionary(i => i.Text!, i => i.ShortcutKeyDisplayString);

        Assert.Equal("Space", shown["Complete"]);
        Assert.Equal("F2", shown["Rename"]);
        Assert.Equal("Ctrl+D", shown["Due date…"]);
        Assert.Equal("Ctrl+Shift+D", shown["Deadline…"]);
        Assert.Equal("Ctrl+L", shown["Labels…"]);
        Assert.Equal("Ctrl+R", shown["Reminders…"]);
        Assert.Equal("Ctrl+→", shown["Indent"]);
        Assert.Equal("Ctrl+←", shown["Outdent"]);
        Assert.Equal("Ctrl+↑", shown["Move up"]);
        Assert.Equal("Ctrl+↓", shown["Move down"]);
        Assert.Equal("Ctrl+M", shown["Move to…"]);
        Assert.Equal("Del", shown["Delete"]);
    }

    [WinFormsFact]
    public void No_shortcut_is_bound_to_a_menu_item_itself()
    {
        using var built = BuildTaskMenu(OnTask());

        // Bound here as well as on the control, the two would both answer and only one of them
        // would be ours to reason about. A menu prints the keystroke; it does not claim it.
        Assert.All(Every(built.Menu.Items), i => Assert.Equal(Keys.None, i.ShortcutKeys));
    }

    [WinFormsFact]
    public void Clicking_an_entry_runs_that_entry_and_not_the_last_one_built()
    {
        // Due on a day, so No date has one to take away, and with a project to be shown in, so both
        // are lit with the rest.
        using var built = BuildTaskMenu(OnTask(Row() with { Due = "2 Nov" }) with { ProjectToShow = "Work" });

        // Every item, not one: with a single item "runs its own command" and "runs the command the
        // loop finished on" are the same thing, and the bug this guards against would walk past.
        foreach (var item in Every(built.Menu.Items).Where(i => i.DropDownItems.Count == 0))
            item.PerformClick();

        Assert.Equal(Menus.Commands(Menus.TaskContext).ToArray(), built.Ran.ToArray());
    }

    [WinFormsFact]
    public void Clicking_a_heading_runs_nothing()
    {
        using var built = BuildTaskMenu(OnTask());

        foreach (var heading in Every(built.Menu.Items).Where(i => i.DropDownItems.Count > 0))
            heading.PerformClick();

        Assert.Empty(built.Ran);
    }

    // ---- Layout --------------------------------------------------------------------------------

    [WinFormsFact]
    public void The_groups_are_ruled_off_from_one_another()
    {
        using var built = BuildTaskMenu(OnTask());

        // Four rules: what the task is, what it carries, where it sits, showing it in Todoist, and
        // then delete on its own. None at the top or the bottom, where a rule has nothing to divide.
        Assert.Equal(4, built.Menu.Items.OfType<ToolStripSeparator>().Count());
        Assert.IsNotType<ToolStripSeparator>(built.Menu.Items[0]);
        Assert.IsNotType<ToolStripSeparator>(built.Menu.Items[^1]);
    }

    [WinFormsFact]
    public void The_priorities_are_a_submenu_rather_than_four_more_rows()
    {
        using var built = BuildTaskMenu(OnTask());

        var priorities = built.Menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "&Priority");

        Assert.Equal(4, priorities.DropDownItems.Count);
    }

    [WinFormsFact]
    public void No_menu_opens_on_a_separator()
    {
        // A leading rule draws itself against the top edge of the menu.
        foreach (var group in Menus.Bar)
        {
            using var built = Build(group.Children ?? [], CommandContext.Empty);
            Assert.IsNotType<ToolStripSeparator>(built.Menu.Items[0]);
        }
    }

    [WinFormsFact]
    public void Every_entry_in_every_menu_is_labelled()
    {
        foreach (var group in Menus.Bar)
        {
            using var built = Build(group.Children ?? [], OnTask());
            Assert.All(Every(built.Menu.Items), i => Assert.False(string.IsNullOrWhiteSpace(i.Text)));
        }
    }

    [WinFormsFact]
    public void The_first_right_click_on_a_task_shows_its_menu()
    {
        // The menu is empty until it opens, and WinForms raises the opening of an empty strip
        // already cancelled — so filling it there without saying so again showed nothing at all.
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("items", "a", """{"id":"a","content":"Ship it","project_id":"p1","child_order":1}""");

        using var window = TestWindow.Build("termyn-task-menu.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.Of(SmartView.All));
        TestWindow.Find<OutlineView>(window).SelectId("a");

        Assert.True(window.OpenTaskMenu());
    }

    [WinFormsFact]
    public void The_sidebars_menu_is_the_organise_menu()
    {
        // One list for both, as the task menu and the Task menu are, so neither can gain an
        // entry the other hasn't got.
        Assert.Equal(Menus.Commands(Organise), Menus.Commands(Menus.SidebarContext));
        Assert.Contains(AppCommand.ShowSelectionInTodoist, Menus.Commands(Menus.SidebarContext));
    }

    [WinFormsFact]
    public void A_folder_opens_nothing_and_its_menu_renames_it()
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Acme Ltd"}""");
        store.PutResource("folders", "f1", """{"id":"f1","name":"Launches","workspace_id":"ws1"}""");
        store.PutResource("projects", "w1", """{"id":"w1","name":"Spring","workspace_id":"ws1","folder_id":"f1"}""");

        using var window = TestWindow.Build("termyn-folder-row.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        Application.DoEvents();
        TestWindow.Click(window, "project:w1");

        var sidebar = TestWindow.Find<SidebarTree>(window);
        var folder = Flatten(sidebar.Nodes).Single(n => n.Tag is SidebarNode { Kind: SidebarKind.Folder });
        Assert.Equal("Spring", Assert.Single(folder.Nodes.Cast<TreeNode>()).Text);

        var menu = RightClick(sidebar, new Point(folder.Bounds.Left + (folder.Bounds.Width / 2), folder.Bounds.Top + (folder.Bounds.Height / 2)));
        try
        {
            Assert.True(menu.Visible);
            Assert.Equal(["Rename folder"], menu.Items.OfType<ToolStripMenuItem>().Where(i => i.Enabled).Select(i => i.Text));
        }
        finally
        {
            menu.Close();
        }

        // The menu is for the folder, and the view that was open stays open.
        Assert.Equal("w1", presenter.Selection.ProjectId);

        Assert.False(window.RenameStructure((SidebarNode)folder.Tag!, "Launches"));
        Assert.Empty(presenter.History.Recent());

        Assert.True(window.RenameStructure((SidebarNode)folder.Tag!, "Releases"));
        Application.DoEvents();
        Assert.Equal("Releases", Flatten(sidebar.Nodes).Single(n => n.Tag is SidebarNode { Kind: SidebarKind.Folder }).Text);
        Assert.Equal("project:w1", TestWindow.Highlighted(window));
    }

    [WinFormsFact]
    public void Folding_a_folder_over_the_open_project_leaves_new_tasks_and_the_panel_with_the_project()
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Acme Ltd"}""");
        store.PutResource("folders", "f1", """{"id":"f1","name":"Launches","workspace_id":"ws1"}""");
        store.PutResource("projects", "w1", """{"id":"w1","name":"Spring","workspace_id":"ws1","folder_id":"f1"}""");

        using var window = TestWindow.Build("termyn-folder-folded.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        Application.DoEvents();
        TestWindow.Click(window, "project:w1");

        var sidebar = TestWindow.Find<SidebarTree>(window);
        Flatten(sidebar.Nodes).Single(n => n.Tag is SidebarNode { Kind: SidebarKind.Folder }).Collapse();

        // A change that has the tree built again, which folds the folder and selects it again.
        presenter.AddProject("Errands");
        Application.DoEvents();
        Assert.Equal("folder:f1", TestWindow.Highlighted(window));
        Assert.Equal("w1", presenter.Selection.ProjectId);

        var context = window.NewContext((SidebarNode)sidebar.SelectedNode!.Tag!);
        Assert.Equal("#Spring", context.NewTaskText?.Trim());
        Assert.True(Commands.StateOf(AppCommand.NewTask, context).Enabled);
        Assert.True(Commands.StateOf(AppCommand.NewSection, context).Enabled);
        Assert.True(context.CanWriteDescription);
    }

    [WinFormsFact]
    public void Opening_a_teams_filter_in_Todoist_says_where_it_is_there()
    {
        // Not that only a saved filter can be opened, which is what's just been tried.
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Acme Ltd"}""");
        store.PutResource("workspace_filters", "7", """{"id":"7","workspace_id":"ws1","name":"Ours","query":"p1"}""");

        using var window = TestWindow.Build("termyn-team-filter-page.json", store, out _, out _);
        TestWindow.ShowOffScreen(window);
        Application.DoEvents();
        TestWindow.Click(window, "workspace-filter:7");

        window.Run(AppCommand.ShowSelectionInTodoist);

        Assert.Equal("Termyn can't open a team's filter in Todoist. It's under Filters & Labels there.", TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void A_right_click_on_a_project_selects_it_and_offers_its_page()
    {
        // The tree leaves its selection where it was on a right-click, and the commands act on the
        // selected row, so the menu would have opened over one project and acted on another.
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("projects", "p2", """{"id":"p2","name":"Home","child_order":2}""");

        using var window = TestWindow.Build("termyn-sidebar-menu.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.Of(SmartView.All));

        var sidebar = TestWindow.Find<SidebarTree>(window);
        var home = Flatten(sidebar.Nodes).Single(n => n.Tag is SidebarNode { Kind: SidebarKind.Project, Id: "p2" });
        Assert.NotSame(home, sidebar.SelectedNode);

        var menu = RightClick(sidebar, new Point(home.Bounds.Left + (home.Bounds.Width / 2), home.Bounds.Top + (home.Bounds.Height / 2)));
        try
        {
            Assert.Same(home, sidebar.SelectedNode);
            Assert.True(menu.Visible);
            Assert.True(Every(menu.Items).Single(i => i.Text == "Show project in Todoist").Enabled);
        }
        finally
        {
            menu.Close();
        }
    }

    [WinFormsFact]
    public void A_right_click_below_the_sidebars_last_row_offers_a_new_project_and_moves_nothing()
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");

        using var window = TestWindow.Build("termyn-sidebar-menu-below.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.Of(SmartView.All));

        var sidebar = TestWindow.Find<SidebarTree>(window);
        var before = sidebar.SelectedNode;

        var rowMenu = RightClick(sidebar, new Point(10, sidebar.ClientSize.Height - 2));
        try
        {
            Assert.False(rowMenu.Visible);
            Assert.True(window.SpaceMenu.Visible);
            var item = Assert.IsType<ToolStripMenuItem>(Assert.Single(window.SpaceMenu.Items.Cast<ToolStripItem>()));
            Assert.Equal("New project", item.Text);
            Assert.True(item.Enabled);
            Assert.Same(before, sidebar.SelectedNode);
        }
        finally
        {
            rowMenu.Close();
            window.SpaceMenu.Close();
        }
    }

    [WinFormsFact]
    public void A_right_click_on_a_sidebar_heading_opens_no_menu()
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");

        using var window = TestWindow.Build("termyn-sidebar-menu-on-heading.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.Of(SmartView.All));

        var sidebar = TestWindow.Find<SidebarTree>(window);
        var heading = Flatten(sidebar.Nodes).First(n => n.Tag is SidebarNode { Kind: SidebarKind.Header });

        var rowMenu = RightClick(sidebar, new Point(heading.Bounds.Left + 5, heading.Bounds.Top + (heading.Bounds.Height / 2)));
        try
        {
            Assert.False(rowMenu.Visible);
            Assert.False(window.SpaceMenu.Visible);
        }
        finally
        {
            rowMenu.Close();
            window.SpaceMenu.Close();
        }
    }

    [WinFormsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_right_click_below_the_last_task_offers_a_new_task_where_the_file_menu_does(bool inProject)
    {
        // Upcoming has nothing to start a new task with, so the File menu greys New task there.
        using var window = HeaderGroupByTests.Window("termyn-outline-space-menu.json", out _);
        var sidebar = TestWindow.Find<SidebarTree>(window);
        sidebar.SelectedNode = Flatten(sidebar.Nodes).First(n => n.Tag is SidebarNode node
            && (inProject ? node is { Kind: SidebarKind.Project, Id: "p1" } : MainPresenter.SelectionOf(node) == ViewSelection.Of(SmartView.Upcoming)));
        Application.DoEvents();

        var outline = TestWindow.Find<OutlineView>(window);
        HeaderGroupByTests.RightClick(outline, outline.PointToScreen(new Point(40, outline.ClientSize.Height - 5)));
        try
        {
            Assert.False(outline.ContextMenuStrip!.Visible);
            Assert.True(window.SpaceMenu.Visible);
            var item = Assert.IsType<ToolStripMenuItem>(Assert.Single(window.SpaceMenu.Items.Cast<ToolStripItem>()));
            Assert.Equal("New task…", item.Text);
            Assert.Equal(inProject, item.Enabled);
        }
        finally
        {
            outline.ContextMenuStrip!.Close();
            window.SpaceMenu.Close();
        }
    }

    [WinFormsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_right_click_on_a_scroll_bar_opens_no_menu(bool onSidebar)
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        for (var i = 1; i <= 100; i++)
        {
            store.PutResource("projects", $"p{i}", $$"""{"id":"p{{i}}","name":"Project {{i}}","child_order":{{i}}}""");
            store.PutResource("items", $"t{i}", $$"""{"id":"t{{i}}","content":"Task {{i}}","project_id":"p1","child_order":{{i}}}""");
        }

        using var window = TestWindow.Build("termyn-scroll-bar-menu.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.OfProject("p1"));
        Application.DoEvents();

        Control list = onSidebar ? TestWindow.Find<SidebarTree>(window) : TestWindow.Find<OutlineView>(window);
        var bar = new Point(list.ClientSize.Width + (SystemInformation.VerticalScrollBarWidth / 2), list.ClientSize.Height / 2);
        Assert.True(list.Width - list.ClientSize.Width >= SystemInformation.VerticalScrollBarWidth);

        var screen = list.PointToScreen(bar);
        SendMessage(list.Handle, WmContextMenu, list.Handle, (screen.Y << 16) | (screen.X & 0xFFFF));
        try
        {
            Assert.False(window.SpaceMenu.Visible);
            Assert.False(list.ContextMenuStrip!.Visible);
        }
        finally
        {
            window.SpaceMenu.Close();
            list.ContextMenuStrip!.Close();
        }
    }

    [WinFormsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_keyboard_offers_a_new_task_only_with_no_task_selected(bool selected)
    {
        using var window = HeaderGroupByTests.Window("termyn-outline-menu-keys.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        outline.SelectedIndices.Clear();
        if (selected) outline.SelectedIndices.Add(0);

        SendMessage(outline.Handle, WmContextMenu, outline.Handle, -1);
        try
        {
            Assert.Equal(selected, outline.ContextMenuStrip!.Visible);
            Assert.Equal(!selected, window.SpaceMenu.Visible);
            if (!selected) Assert.Equal("New task…", Assert.Single(window.SpaceMenu.Items.Cast<ToolStripItem>()).Text);
        }
        finally
        {
            outline.ContextMenuStrip!.Close();
            window.SpaceMenu.Close();
        }
    }

    [WinFormsFact]
    public void The_keyboard_opens_the_sidebars_menu_for_the_row_already_selected()
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");

        using var window = TestWindow.Build("termyn-sidebar-menu-keys.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.Of(SmartView.All));

        var sidebar = TestWindow.Find<SidebarTree>(window);
        var before = sidebar.SelectedNode;

        // Shift+F10 and the menu key send no point, which Windows writes as -1.
        SendMessage(sidebar.Handle, WmContextMenu, sidebar.Handle, -1);
        var menu = sidebar.ContextMenuStrip!;
        try
        {
            Assert.True(menu.Visible);
            Assert.Same(before, sidebar.SelectedNode);
        }
        finally
        {
            menu.Close();
        }
    }

    [WinFormsFact]
    public void The_keyboard_opens_no_menu_on_a_heading()
    {
        // The arrow keys can leave a heading selected, and a menu over one would be all greyed.
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");

        using var window = TestWindow.Build("termyn-sidebar-menu-heading.json", store, out _, out var presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.Of(SmartView.All));

        var sidebar = TestWindow.Find<SidebarTree>(window);
        sidebar.SelectedNode = Flatten(sidebar.Nodes).First(n => n.Tag is SidebarNode { Kind: SidebarKind.Header });

        SendMessage(sidebar.Handle, WmContextMenu, sidebar.Handle, -1);
        var menu = sidebar.ContextMenuStrip!;
        try
        {
            Assert.False(menu.Visible);
        }
        finally
        {
            menu.Close();
        }
    }

    private const int WmContextMenu = 0x007B;

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    /// <summary>
    /// Asks the sidebar for its menu the way a right-click on it does, which is the message the
    /// tree sends itself once the button comes up.
    /// </summary>
    /// <param name="sidebar">The tree</param>
    /// <param name="client">Where the click was, in the tree's own coordinates</param>
    /// <returns>The tree's menu, open or not</returns>
    private static ContextMenuStrip RightClick(SidebarTree sidebar, Point client)
    {
        var screen = sidebar.PointToScreen(client);
        SendMessage(sidebar.Handle, WmContextMenu, sidebar.Handle, (screen.Y << 16) | (screen.X & 0xFFFF));
        return sidebar.ContextMenuStrip!;
    }

    private static IEnumerable<TreeNode> Flatten(TreeNodeCollection nodes)
    {
        foreach (TreeNode node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Nodes))
                yield return child;
        }
    }

    private static IReadOnlyList<MenuEntry> Group(string heading)
        => Menus.Bar.Single(e => e.Heading == heading).Children ?? [];

    private static IReadOnlyList<MenuEntry> File => Group("&File");

    private static IReadOnlyList<MenuEntry> Edit => Group("&Edit");

    private static IReadOnlyList<MenuEntry> View => Group("&View");

    private static IReadOnlyList<MenuEntry> Organise => Group("&Organise");
}
