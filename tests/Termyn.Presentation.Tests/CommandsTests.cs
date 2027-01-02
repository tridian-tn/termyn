using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// The catalogue every surface reads from: what each command is called, and whether it can be run
/// with what is currently selected.
/// </summary>
public class CommandsTests
{
    private static TaskRow Row(Priority priority = Priority.P4, bool completed = false)
        => new("i1", "Write it up", priority, "Work", string.Empty, [], Completed: completed);

    private static SidebarNode Node(SidebarKind kind, bool favourite = false)
        => new(kind, "id", "Work", 1, "key", IsFavorite: favourite);

    private static CommandState State(AppCommand command, CommandContext? context = null)
        => Commands.StateOf(command, context ?? CommandContext.Empty);

    // ---- Every command answers -----------------------------------------------------------------

    [Fact]
    public void Every_command_has_something_to_call_itself()
    {
        // A command added to the enum and nowhere else would show as a blank row in three menus.
        var nameless = Enum.GetValues<AppCommand>()
            .Where(c => c != AppCommand.None)
            .Where(c => string.IsNullOrWhiteSpace(State(c, new CommandContext(Row(), Selection: Node(SidebarKind.Project))).Label))
            .ToList();

        Assert.Empty(nameless);
    }

    [Fact]
    public void No_label_carries_a_menu_mnemonic()
    {
        // The palette shows these as they are, so an ampersand meant for a menu would be read out
        // loud there. Menus put their own on their own headings.
        Assert.All(
            Enum.GetValues<AppCommand>().Where(c => c != AppCommand.None),
            c => Assert.DoesNotContain('&', State(c, new CommandContext(Row(), Selection: Node(SidebarKind.Project))).Label));
    }

    [Fact]
    public void No_two_commands_share_a_label()
    {
        // The palette lists commands by their label alone, so two that read the same can't be told
        // apart there. It's also what a label wired to the wrong catalogue entry looks like: the
        // same words under two commands, and one of them gone.
        var context = new CommandContext(Row(), Selection: Node(SidebarKind.Project));

        var shared = Enum.GetValues<AppCommand>()
            .Where(c => c != AppCommand.None)
            .GroupBy(c => State(c, context).Label)
            .Where(g => g.Count() > 1)
            .Select(g => $"\"{g.Key}\": {string.Join(", ", g)}")
            .ToList();

        Assert.Empty(shared);
    }

    // ---- Which commands act on what ------------------------------------------------------------

    [Fact]
    public void The_task_commands_are_the_ones_that_need_a_task()
    {
        // IsTaskCommand is a range check over the enum, so a command inserted in the wrong place
        // silently joins or leaves the group. This is what notices.
        var needsATask = Enum.GetValues<AppCommand>()
            .Where(c => c != AppCommand.None)
            .Where(c => !State(c).Enabled && State(c, new CommandContext(Row(), new TaskAbilities(true, true, true, true, true))).Enabled)
            .ToList();

        Assert.Equal(needsATask, needsATask.Where(Commands.IsTaskCommand).ToList());
    }

    [Fact]
    public void No_selection_command_is_offered_without_a_sidebar_row()
    {
        Assert.All(
            Enum.GetValues<AppCommand>().Where(Commands.IsSelectionCommand),
            c => Assert.False(State(c).Enabled, $"{c} was offered with nothing selected"));
    }

    [Fact]
    public void A_project_is_something_every_selection_command_can_act_on()
    {
        // The two that move it want somewhere to move to as well, which the row alone can't say —
        // so they are given it here rather than left out of the sweep.
        var anywhere = new TaskAbilities(CanMoveUp: true, CanMoveDown: true, CanShowInTodoist: true);
        var context = new CommandContext(Selection: Node(SidebarKind.Project), SelectionAbilities: anywhere);

        Assert.All(
            Enum.GetValues<AppCommand>().Where(Commands.IsSelectionCommand),
            c => Assert.True(State(c, context).Enabled, $"{c} was refused over a project"));
    }

    [Fact]
    public void A_new_sub_task_goes_by_what_the_model_says_rather_than_the_rows_indent()
    {
        // A row at the left of a search or of Upcoming's days can be four levels down in the
        // account, and the indent it's drawn at said there was room under it.
        var shallow = Row() with { Depth = 0 };

        Assert.False(State(AppCommand.NewSubtask, new CommandContext(shallow, new TaskAbilities())).Enabled);
        Assert.True(State(AppCommand.NewSubtask, new CommandContext(shallow, new TaskAbilities(CanAddSubtask: true))).Enabled);
        Assert.False(State(AppCommand.NewSubtask, new CommandContext(Abilities: new TaskAbilities(CanAddSubtask: true))).Enabled);
    }

    [Fact]
    public void Moving_a_row_is_greyed_at_the_end_it_has_reached()
    {
        // The top of the list and the bottom, which is also how the pair says where the row sits.
        var top = new CommandContext(
            Selection: Node(SidebarKind.Project),
            SelectionAbilities: new TaskAbilities(CanMoveDown: true));

        Assert.False(State(AppCommand.MoveSelectionUp, top).Enabled);
        Assert.True(State(AppCommand.MoveSelectionDown, top).Enabled);
    }

    [Theory]
    [InlineData(SidebarKind.Project, "Move project up", "Move project down")]
    [InlineData(SidebarKind.Section, "Move section up", "Move section down")]
    public void Moving_a_row_names_what_it_would_shift(SidebarKind kind, string up, string down)
    {
        // "Move up" over a sidebar holding six kinds of row doesn't say what is about to shift.
        var context = new CommandContext(
            Selection: Node(kind),
            SelectionAbilities: new TaskAbilities(CanMoveUp: true, CanMoveDown: true));

        Assert.Equal(up, State(AppCommand.MoveSelectionUp, context).Label);
        Assert.Equal(down, State(AppCommand.MoveSelectionDown, context).Label);
    }

    [Theory]
    [InlineData(SidebarKind.Label)]
    [InlineData(SidebarKind.Filter)]
    [InlineData(SidebarKind.SmartView)]
    public void A_row_with_no_order_of_its_own_is_not_something_to_move(SidebarKind kind)
    {
        // A label is sorted by the account and a smart view is in a list nobody chose. Neither has
        // a place for a keystroke to change, and both still name a project while saying so.
        var context = new CommandContext(Selection: Node(kind));

        Assert.False(State(AppCommand.MoveSelectionUp, context).Enabled);
        Assert.False(State(AppCommand.MoveSelectionDown, context).Enabled);
        Assert.Equal("Move project up", State(AppCommand.MoveSelectionUp, context).Label);
    }

    // ---- Labels that move ----------------------------------------------------------------------

    [Fact]
    public void Completing_becomes_reopening_on_a_task_that_is_done()
    {
        Assert.Equal("Complete", State(AppCommand.ToggleComplete, new CommandContext(Row())).Label);
        Assert.Equal("Reopen", State(AppCommand.ToggleComplete, new CommandContext(Row(completed: true))).Label);
    }

    [Fact]
    public void Completed_tasks_keeps_one_name_and_says_the_rest_with_the_tick()
    {
        // It used to read "Show completed tasks" and then "Hide completed tasks". A surface that
        // can draw a tick has no use for that, and one that can't is better told the state than
        // handed a spelling of it — so the state lives in Checked and the name stands still.
        Assert.Equal("Completed tasks", State(AppCommand.ToggleCompleted).Label);
        Assert.Equal("Completed tasks", State(AppCommand.ToggleCompleted, new CommandContext(ShowingCompleted: true)).Label);

        Assert.False(State(AppCommand.ToggleCompleted).Checked);
        Assert.True(State(AppCommand.ToggleCompleted, new CommandContext(ShowingCompleted: true)).Checked);
    }

    [Fact]
    public void Zooming_is_offered_only_where_there_is_something_to_zoom()
    {
        // The panel scales the description, reading or writing. The comments it also shows are
        // drawn rather than set in text it can scale, so there is nothing to offer over those.
        Assert.False(State(AppCommand.ZoomIn).Enabled);
        Assert.False(State(AppCommand.ZoomOut).Enabled);

        var open = new CommandContext(ShowingDescription: true);
        Assert.True(State(AppCommand.ZoomIn, open).Enabled);
        Assert.True(State(AppCommand.ZoomOut, open).Enabled);

        var comments = new CommandContext(ShowingDescription: true, ShowingComments: true);
        Assert.False(State(AppCommand.ZoomIn, comments).Enabled);
        Assert.False(State(AppCommand.ZoomOut, comments).Enabled);
    }

    [Fact]
    public void The_way_back_to_the_default_zoom_is_offered_only_once_there_is_one()
    {
        // Greyed until the panel has been scaled, which is also how the entry says whether it is at
        // its own size — the same as Default order.
        var open = new CommandContext(ShowingDescription: true);
        var zoomed = new CommandContext(ShowingDescription: true, Zoomed: true);

        Assert.False(State(AppCommand.ZoomReset, open).Enabled);
        Assert.True(State(AppCommand.ZoomReset, zoomed).Enabled);

        // And never over the comments, where there is nothing scaled to put back.
        Assert.False(State(AppCommand.ZoomReset, new CommandContext(ShowingDescription: true, ShowingComments: true, Zoomed: true)).Enabled);
    }

    [Fact]
    public void Editing_the_description_is_offered_wherever_it_would_open_something_and_never_ticked()
    {
        // An action like Rename, so no tick, and lit from anywhere it has somewhere to take you: the
        // rendering, the comments, a shut panel. Greyed where typing wouldn't be kept, and with the
        // markdown already in front, where it would do nothing.
        var reading = new CommandContext(ShowingDescription: true, CanWriteDescription: true);
        Assert.True(State(AppCommand.EditDescription, reading).Enabled);
        Assert.True(State(AppCommand.EditDescription, reading with { ShowingComments = true }).Enabled);
        Assert.True(State(AppCommand.EditDescription, reading with { ShowingDescription = false }).Enabled);
        Assert.False(State(AppCommand.EditDescription, reading with { CanWriteDescription = false }).Enabled);

        var writing = reading with { WritingDescription = true };
        Assert.False(State(AppCommand.EditDescription, writing).Enabled);

        // Writing left behind the comments tab or a shut panel can be brought back.
        Assert.True(State(AppCommand.EditDescription, writing with { ShowingComments = true }).Enabled);
        Assert.True(State(AppCommand.EditDescription, writing with { ShowingDescription = false }).Enabled);

        Assert.All([reading, writing], c => Assert.False(State(AppCommand.EditDescription, c).Checked));
    }

    [Fact]
    public void No_command_in_the_catalogue_renames_itself_for_its_own_state()
    {
        // The rule this keeps: a label may change with what is selected — "Rename project" against
        // "Rename label" — but never with whether the thing it does is already on. Anything that
        // did would read as a different entry each time you looked at it, and would leave the
        // palette, which has no tick, spelling the state a second way.
        foreach (var command in Enum.GetValues<AppCommand>().Where(c => c != AppCommand.None))
        {
            var off = State(command);
            var on = State(command, new CommandContext(
                ShowingCompleted: true,
                ShowingDescription: true,
                WritingDescription: true,
                ShowingComments: true));

            Assert.Equal(off.Label, on.Label);
        }
    }

    [Theory]
    [InlineData(SidebarKind.Project, "Rename project")]
    [InlineData(SidebarKind.Folder, "Rename folder")]
    [InlineData(SidebarKind.Section, "Rename section")]
    [InlineData(SidebarKind.Label, "Rename label")]
    public void Renaming_is_named_for_what_it_would_rename(SidebarKind kind, string expected)
        => Assert.Equal(expected, State(AppCommand.RenameSelection, new CommandContext(Selection: Node(kind))).Label);

    [Theory]
    [InlineData(SidebarKind.Project, "Delete project")]
    [InlineData(SidebarKind.Section, "Delete section")]
    [InlineData(SidebarKind.Label, "Delete label")]
    public void Deleting_is_named_for_what_it_would_delete(SidebarKind kind, string expected)
        => Assert.Equal(expected, State(AppCommand.DeleteSelection, new CommandContext(Selection: Node(kind))).Label);

    [Fact]
    public void The_favourite_toggle_says_which_way_it_would_go()
    {
        Assert.Equal("Add to favourites", State(AppCommand.ToggleFavourite, new CommandContext(Selection: Node(SidebarKind.Project))).Label);
        Assert.Equal(
            "Remove from favourites",
            State(AppCommand.ToggleFavourite, new CommandContext(Selection: Node(SidebarKind.Project, favourite: true))).Label);
    }

    // ---- What is greyed ------------------------------------------------------------------------

    [Fact]
    public void A_task_that_cannot_move_is_not_offered_the_move()
    {
        var stuck = new CommandContext(Row(), new TaskAbilities(CanMoveUp: true));

        Assert.True(State(AppCommand.MoveUp, stuck).Enabled);
        Assert.False(State(AppCommand.MoveDown, stuck).Enabled);
        Assert.False(State(AppCommand.Indent, stuck).Enabled);
        Assert.False(State(AppCommand.Outdent, stuck).Enabled);
    }

    [Fact]
    public void A_task_that_cannot_go_elsewhere_is_not_offered_the_picker()
    {
        // A completed task fetched out of the archive, which the account no longer holds anywhere a
        // move could reach. Still named, so the greyed entry says what it would have done.
        var archived = new CommandContext(Row(completed: true), new TaskAbilities());
        var held = new CommandContext(Row(), new TaskAbilities(CanMoveTo: true));

        Assert.False(State(AppCommand.MoveTo, archived).Enabled);
        Assert.True(State(AppCommand.MoveTo, held).Enabled);
        Assert.Equal("Move to…", State(AppCommand.MoveTo, archived).Label);
    }

    [Fact]
    public void A_task_todoist_has_not_got_yet_is_not_offered_its_page()
    {
        // Added here and not synced, so there's no page in Todoist to go to. Still named, so the
        // greyed entry says what it would have done.
        var unsynced = new CommandContext(Row(), new TaskAbilities(CanMoveTo: true));
        var synced = new CommandContext(Row(), new TaskAbilities(CanShowInTodoist: true));

        Assert.False(State(AppCommand.ShowInTodoist, unsynced).Enabled);
        Assert.True(State(AppCommand.ShowInTodoist, synced).Enabled);
        Assert.Equal("Show in Todoist", State(AppCommand.ShowInTodoist, unsynced).Label);
    }

    [Fact]
    public void Showing_a_task_in_its_project_names_the_project()
    {
        var somewhere = new CommandContext(Row(), ProjectToShow: "Work");
        var nowhere = new CommandContext(Row());

        Assert.Equal(new CommandState("Show in Work", true), State(AppCommand.ShowInProject, somewhere));
        Assert.Equal(new CommandState("Show in project", false), State(AppCommand.ShowInProject, nowhere));
    }

    [Fact]
    public void Several_tasks_are_not_offered_a_project_to_be_shown_in()
    {
        var several = new CommandContext(Tasks: [Row(), Row() with { Id = "i2" }], ProjectToShow: "Work");

        Assert.False(State(AppCommand.ShowInProject, several).Enabled);
        Assert.False(Commands.ActsOnSeveral(AppCommand.ShowInProject));
    }

    [Fact]
    public void A_task_can_be_shown_in_its_project_while_the_token_is_turned_away()
    {
        // It only opens a view, so there's nothing for Todoist to refuse.
        var waiting = new CommandContext(Row(), ProjectToShow: "Work", ReconnectNeeded: true);

        Assert.True(State(AppCommand.ShowInProject, waiting).Enabled);
        Assert.False(State(AppCommand.Rename, waiting).Enabled);
    }

    [Theory]
    [InlineData(SidebarKind.Project, "Show project in Todoist")]
    [InlineData(SidebarKind.Filter, "Show filter in Todoist")]
    [InlineData(SidebarKind.Section, "Show project in Todoist")]
    [InlineData(SidebarKind.SmartView, "Show project in Todoist")]
    public void Showing_a_sidebar_row_in_todoist_names_what_it_would_open(SidebarKind kind, string label)
    {
        // Named for the thing, so the palette can tell it from the task's own Show in Todoist.
        var context = new CommandContext(Selection: Node(kind), SelectionAbilities: new TaskAbilities(CanShowInTodoist: true));

        Assert.Equal(label, State(AppCommand.ShowSelectionInTodoist, context).Label);
    }

    [Fact]
    public void A_sidebar_row_is_offered_its_page_only_when_it_has_one()
    {
        var unsynced = new CommandContext(Selection: Node(SidebarKind.Project), SelectionAbilities: new TaskAbilities(CanMoveUp: true));
        var synced = new CommandContext(Selection: Node(SidebarKind.Project), SelectionAbilities: new TaskAbilities(CanShowInTodoist: true));
        var stale = new CommandContext(SelectionAbilities: new TaskAbilities(CanShowInTodoist: true));

        Assert.False(State(AppCommand.ShowSelectionInTodoist, unsynced).Enabled);
        Assert.True(State(AppCommand.ShowSelectionInTodoist, synced).Enabled);
        Assert.False(State(AppCommand.ShowSelectionInTodoist, stale).Enabled);
    }

    [Fact]
    public void Abilities_without_a_task_count_for_nothing()
    {
        // Nothing selected, but the abilities of the row that was: a stale pairing must not leave
        // Move up offered over an empty outline.
        var stale = new CommandContext(Task: null, Abilities: new TaskAbilities(true, true, true, true, true));

        Assert.False(State(AppCommand.MoveUp, stale).Enabled);
        Assert.False(State(AppCommand.Indent, stale).Enabled);
        Assert.False(State(AppCommand.MoveTo, stale).Enabled);
        Assert.False(State(AppCommand.ShowInTodoist, stale).Enabled);
    }

    [Theory]
    [InlineData(SidebarKind.SmartView)]
    [InlineData(SidebarKind.Filter)]
    [InlineData(SidebarKind.Header)]
    public void A_row_that_is_not_ours_to_edit_offers_nothing(SidebarKind kind)
    {
        var context = new CommandContext(Selection: Node(kind));

        Assert.False(State(AppCommand.RenameSelection, context).Enabled);
        Assert.False(State(AppCommand.DeleteSelection, context).Enabled);
        Assert.False(State(AppCommand.ToggleFavourite, context).Enabled);
    }

    [Fact]
    public void The_inbox_cant_be_renamed_or_deleted_but_can_be_starred()
    {
        // Todoist refuses both, and the delete took every Inbox task off the list until it did.
        var inbox = new CommandContext(Selection: Node(SidebarKind.Project) with { IsInbox = true });

        Assert.False(State(AppCommand.RenameSelection, inbox).Enabled);
        Assert.False(State(AppCommand.DeleteSelection, inbox).Enabled);
        Assert.Equal("Delete project", State(AppCommand.DeleteSelection, inbox).Label);
        Assert.True(State(AppCommand.ToggleFavourite, inbox).Enabled);
        Assert.True(State(AppCommand.NewSection, inbox).Enabled);
    }

    [Fact]
    public void A_folder_can_be_renamed_and_nothing_else()
    {
        var folder = new CommandContext(Selection: Node(SidebarKind.Folder));

        Assert.Equal([AppCommand.RenameSelection], Menus.Commands(Menus.SidebarContext).Where(c => State(c, folder).Enabled));
        Assert.False(State(AppCommand.NewSection, folder).Enabled);
        Assert.False(State(AppCommand.RenameSelection, folder with { ReconnectNeeded = true }).Enabled);
    }

    [Fact]
    public void Something_new_goes_by_the_open_view_when_the_row_selected_isnt_one()
    {
        var folder = new CommandContext(Selection: Node(SidebarKind.Folder), OpenView: Node(SidebarKind.Project), NewTaskText: "#Spring");

        Assert.True(State(AppCommand.NewSection, folder).Enabled);
        Assert.True(State(AppCommand.NewTask, folder).Enabled);
        Assert.Equal("Rename folder", State(AppCommand.RenameSelection, folder).Label);

        // And by what the account may do there, rather than to the folder.
        var readOnly = folder with { OpenViewAbilities = new TaskAbilities(Allowed: ProjectActions.Comment) };
        Assert.False(State(AppCommand.NewSection, readOnly).Enabled);
        Assert.False(State(AppCommand.NewTask, readOnly).Enabled);
    }

    [Fact]
    public void A_section_can_be_renamed_but_has_no_star()
    {
        var section = new CommandContext(Selection: Node(SidebarKind.Section));

        Assert.True(State(AppCommand.RenameSelection, section).Enabled);
        Assert.True(State(AppCommand.DeleteSelection, section).Enabled);
        Assert.False(State(AppCommand.ToggleFavourite, section).Enabled);
    }

    [Fact]
    public void A_new_section_needs_a_project_under_the_sidebar()
    {
        Assert.False(State(AppCommand.NewSection).Enabled);
        Assert.False(State(AppCommand.NewSection, new CommandContext(Selection: Node(SidebarKind.Label))).Enabled);
        Assert.True(State(AppCommand.NewSection, new CommandContext(Selection: Node(SidebarKind.Project))).Enabled);
    }

    [Fact]
    public void A_new_task_needs_a_view_with_something_to_start_it_from()
    {
        // Empty is something: the Inbox before the first sync, where a task naming nothing goes
        // to the right place anyway.
        Assert.False(State(AppCommand.NewTask).Enabled);
        Assert.True(State(AppCommand.NewTask, new CommandContext(NewTaskText: "#Work")).Enabled);
        Assert.True(State(AppCommand.NewTask, new CommandContext(NewTaskText: string.Empty)).Enabled);
    }

    [Fact]
    public void The_priority_the_task_is_on_is_the_one_ticked()
    {
        var context = new CommandContext(Row(Priority.P2));

        Assert.True(State(AppCommand.Priority2, context).Checked);
        Assert.False(State(AppCommand.Priority1, context).Checked);
        Assert.False(State(AppCommand.Priority2, CommandContext.Empty).Checked);
    }

    // ---- What the presenter answers ------------------------------------------------------------

    [Fact]
    public void The_presenter_reports_what_the_task_at_each_end_can_do()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"A","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"B","project_id":"p","child_order":2}""");
        var presenter = NewPresenter(store);

        var first = presenter.AbilitiesFor("a");
        var second = presenter.AbilitiesFor("b");

        Assert.Equal(new TaskAbilities(CanIndent: false, CanOutdent: false, CanMoveUp: false, CanMoveDown: true, CanMoveTo: true, CanShowInTodoist: true, CanAddSubtask: true), first);
        Assert.Equal(new TaskAbilities(CanIndent: true, CanOutdent: false, CanMoveUp: true, CanMoveDown: false, CanMoveTo: true, CanShowInTodoist: true, CanAddSubtask: true), second);
    }

    [Fact]
    public void The_presenter_links_a_task_to_its_page_in_todoist()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "6XR4GqQQCW6Gv9h4", """{"id":"6XR4GqQQCW6Gv9h4","content":"A","project_id":"p","child_order":1}""");
        var presenter = NewPresenter(store);

        Assert.Equal("https://app.todoist.com/app/task/6XR4GqQQCW6Gv9h4", presenter.TodoistLinkFor("6XR4GqQQCW6Gv9h4"));
        Assert.Null(presenter.TodoistLinkFor(null));
    }

    [Fact]
    public void A_task_added_here_and_not_yet_synced_has_no_page_to_show()
    {
        // Held, so every edit is on offer, but Todoist has never heard of it.
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p", """{"id":"p","name":"Work","child_order":1}""");
        var presenter = NewPresenter(store, out var engine);

        var temp = engine.AddItem(new System.Text.Json.Nodes.JsonObject { ["content"] = "New", ["project_id"] = "p" });

        Assert.True(presenter.AbilitiesFor(temp).CanMoveTo);
        Assert.False(presenter.AbilitiesFor(temp).CanShowInTodoist);
        Assert.Null(presenter.TodoistLinkFor(temp));
    }

    [Fact]
    public void The_presenter_links_a_project_and_a_filter_to_their_pages_in_todoist()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "6Jf8VQXxpwv56VQ7", """{"id":"6Jf8VQXxpwv56VQ7","name":"Work","child_order":1}""");
        var presenter = NewPresenter(store);

        var project = new SidebarNode(SidebarKind.Project, "6Jf8VQXxpwv56VQ7", "Work", 0, "project:6Jf8VQXxpwv56VQ7");
        var filter = new SidebarNode(SidebarKind.Filter, "276111043", "Assigned to me", 0, "filter:276111043");

        Assert.Equal("https://app.todoist.com/app/project/6Jf8VQXxpwv56VQ7", presenter.TodoistLinkForSelection(project));
        Assert.Equal("https://app.todoist.com/app/filter/assigned-to-me-276111043", presenter.TodoistLinkForSelection(filter));
        Assert.True(presenter.SelectionAbilitiesFor(project).CanShowInTodoist);
        Assert.True(presenter.SelectionAbilitiesFor(filter).CanShowInTodoist);
    }

    [Theory]
    [InlineData(SidebarKind.Section)]
    [InlineData(SidebarKind.Label)]
    [InlineData(SidebarKind.SmartView)]
    public void A_sidebar_row_without_a_page_of_its_own_gets_no_link(SidebarKind kind)
    {
        var presenter = NewPresenter(new InMemorySnapshotStore());
        var node = new SidebarNode(kind, "x", "Work", 0, "key");

        Assert.Null(presenter.TodoistLinkForSelection(node));
        Assert.False(presenter.SelectionAbilitiesFor(node).CanShowInTodoist);
        Assert.Null(presenter.TodoistLinkForSelection(null));
    }

    [Fact]
    public void A_project_added_here_and_not_yet_synced_has_no_page_to_show()
    {
        // The name we gave it until a sync brings the server's back, and Todoist has no page for
        // that.
        var presenter = NewPresenter(new InMemorySnapshotStore(), out var engine);

        var temp = engine.AddProject("New");
        var node = new SidebarNode(SidebarKind.Project, temp, "New", 0, "project:" + temp);

        Assert.Null(presenter.TodoistLinkForSelection(node));
        Assert.False(presenter.SelectionAbilitiesFor(node).CanShowInTodoist);
    }

    [Fact]
    public void Nothing_selected_can_do_nothing()
        => Assert.Equal(TaskAbilities.None, NewPresenter(new InMemorySnapshotStore()).AbilitiesFor(null));

    [Fact]
    public void A_task_the_account_no_longer_holds_can_do_nothing()
        => Assert.Equal(TaskAbilities.None, NewPresenter(new InMemorySnapshotStore()).AbilitiesFor("gone"));

    private static MainPresenter NewPresenter(InMemorySnapshotStore store)
        => NewPresenter(store, out _);

    private static MainPresenter NewPresenter(InMemorySnapshotStore store, out SyncEngine engine)
    {
        var today = new DateOnly(2026, 7, 31);
        engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" }, new FixedClock(today));
        engine.Load();
        return new MainPresenter(engine, new QuickAddParser(new FixedClock(today)));
    }
}
