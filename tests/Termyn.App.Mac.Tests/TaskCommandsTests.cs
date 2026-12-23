using Termyn.Core.Api;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// What a command is called on a Mac and how it stands over a task, as the menus read them.
/// </summary>
public class TaskCommandsTests
{
    private readonly TaskCommands _commands = FakeAccount.Commands(FakeAccount.Presenter());

    [AppKitFact]
    public void A_task_command_is_greyed_with_nothing_selected_and_lit_with_a_task()
    {
        Assert.False(_commands.State(AppCommand.Rename, null).Enabled);
        Assert.True(_commands.State(AppCommand.Rename, "a").Enabled);
    }

    [AppKitFact]
    public void The_priority_a_task_has_is_ticked_and_the_others_arent()
    {
        Assert.True(_commands.State(AppCommand.Priority1, "a").Checked);
        Assert.False(_commands.State(AppCommand.Priority2, "a").Checked);
    }

    [AppKitFact]
    public void Indenting_is_lit_only_with_a_task_above_to_go_under()
    {
        Assert.False(_commands.State(AppCommand.Indent, "a").Enabled);
        Assert.True(_commands.State(AppCommand.Indent, "b").Enabled);
    }

    [AppKitFact]
    public void Deadline_and_Reminders_open_their_popovers_on_the_task()
    {
        var opened = new List<string>();
        _commands.OpenDeadline = id => opened.Add("deadline " + id);
        _commands.OpenReminders = id => opened.Add("reminders " + id);

        _commands.Run(AppCommand.Deadline, "a");
        _commands.Run(AppCommand.Reminders, "b");

        Assert.Equal(["deadline a", "reminders b"], opened);
        Assert.Equal("Deadline…", TaskCommands.Label(AppCommand.Deadline, _commands.State(AppCommand.Deadline, "a"), _commands.Row("a")));
        Assert.Equal("Reminders…", TaskCommands.Label(AppCommand.Reminders, _commands.State(AppCommand.Reminders, "a"), _commands.Row("a")));
    }

    [AppKitFact]
    public void Reminders_is_offered_on_a_plan_without_them()
    {
        // The popover is where the user can see what they'd be getting, and it won't let a save through.
        var commands = FakeAccount.Commands(FakeAccount.Presenter(plan: ("free", false)));

        Assert.True(commands.State(AppCommand.Reminders, "a").Enabled);
    }

    [AppKitFact]
    public void Taking_the_date_off_is_lit_only_on_a_task_with_one()
    {
        Assert.False(_commands.State(AppCommand.DueNone, "a").Enabled);
        Assert.True(_commands.State(AppCommand.DueNone, "b").Enabled);
    }

    [AppKitFact]
    public async Task A_turned_away_token_greys_what_would_write_but_not_what_only_looks()
    {
        var api = new FakeApi();
        var presenter = FakeAccount.Presenter(api);
        var commands = FakeAccount.Commands(presenter);

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));

        Assert.False(commands.State(AppCommand.Rename, "a").Enabled);
        Assert.True(commands.State(AppCommand.ShowInTodoist, "a").Enabled);
    }

    [AppKitFact]
    public void Ticking_off_is_named_for_how_the_task_stands()
    {
        var open = _commands.Row("a")!;
        var done = open with { Completed = true };
        var state = _commands.State(AppCommand.ToggleComplete, "a");

        Assert.Equal("Mark as Completed", TaskCommands.Label(AppCommand.ToggleComplete, state, open));
        Assert.Equal("Mark as Incomplete", TaskCommands.Label(AppCommand.ToggleComplete, state, done));
    }

    [AppKitFact]
    public void A_priority_is_named_by_its_number()
    {
        Assert.Equal("Priority 1", Label(AppCommand.Priority1));
        Assert.Equal("Priority 4", Label(AppCommand.Priority4));
    }

    [AppKitFact]
    public void The_Macs_own_words_win_over_the_portable_ones()
    {
        var state = _commands.State(AppCommand.Due, "a");

        Assert.Equal("Due Date…", TaskCommands.Label(AppCommand.Due, state, _commands.Row("a")));
        Assert.NotEqual(state.Label, TaskCommands.Label(AppCommand.Due, state, _commands.Row("a")));
    }

    [AppKitFact]
    public void A_command_with_no_words_of_its_own_keeps_the_portable_ones()
        => Assert.Equal("As it stands", TaskCommands.Label(AppCommand.QuickAdd, new CommandState("As it stands", true), null));

    [AppKitFact]
    public void Group_by_section_is_lit_in_a_project_with_sections_and_ticked_for_the_setting()
    {
        var presenter = FakeAccount.Presenter(prepare: store =>
            store.PutResource("sections", "s1", """{"id":"s1","name":"Admin","project_id":"p1","section_order":1}"""));
        var commands = FakeAccount.Commands(presenter);

        // All isn't one project, so there's nothing there to group.
        Assert.False(commands.State(AppCommand.GroupBySection, null).Enabled);

        presenter.Select(ViewSelection.OfProject("p1"));
        Assert.True(commands.State(AppCommand.GroupBySection, null).Enabled);
        Assert.False(commands.State(AppCommand.GroupBySection, null).Checked);

        presenter.SetGroupBySection(true);
        Assert.True(commands.State(AppCommand.GroupBySection, null).Checked);
    }

    [AppKitFact]
    public void Show_sub_tasks_is_lit_in_a_label_and_ticked_for_that_view_alone()
    {
        var presenter = FakeAccount.Presenter();
        var commands = FakeAccount.Commands(presenter);

        // All has every sub-task already.
        Assert.False(commands.State(AppCommand.ToggleSubtasks, null).Enabled);

        presenter.Select(ViewSelection.OfLabel("home"));
        Assert.True(commands.State(AppCommand.ToggleSubtasks, null).Enabled);
        Assert.False(commands.State(AppCommand.ToggleSubtasks, null).Checked);

        presenter.SetShowSubtasks(true);
        Assert.True(commands.State(AppCommand.ToggleSubtasks, null).Checked);

        presenter.Select(ViewSelection.OfLabel("urgent"));
        Assert.False(commands.State(AppCommand.ToggleSubtasks, null).Checked);
    }

    [AppKitFact]
    public void Redo_is_lit_after_an_undo_and_does_the_delete_again()
    {
        var presenter = FakeAccount.Presenter();
        var said = new List<string>();
        var commands = new TaskCommands(presenter, new RecordingLog(), said.Add);

        Assert.False(commands.State(AppCommand.Redo, null).Enabled);

        commands.Run(AppCommand.Delete, "a");
        commands.Run(AppCommand.Undo, null);
        Assert.True(commands.State(AppCommand.Redo, null).Enabled);

        commands.Run(AppCommand.Redo, null);

        Assert.DoesNotContain(presenter.Rows, r => r.Id == "a");
        Assert.False(commands.State(AppCommand.Redo, null).Enabled);

        // Greyed now, so pressing it again does nothing at all, as a greyed Undo does.
        commands.Run(AppCommand.Redo, null);
        Assert.Empty(said);
    }

    [AppKitFact]
    public void Showing_a_task_in_its_project_names_the_project_until_its_there()
    {
        var presenter = FakeAccount.Presenter();
        var commands = FakeAccount.Commands(presenter);

        var across = commands.State(AppCommand.ShowInProject, "a");
        Assert.True(across.Enabled);
        Assert.Equal("Show in Work", TaskCommands.Label(AppCommand.ShowInProject, across, commands.Row("a")));

        presenter.Select(ViewSelection.OfProject("p1"));

        var within = commands.State(AppCommand.ShowInProject, "a");
        Assert.False(within.Enabled);
        Assert.Equal("Show in Project", TaskCommands.Label(AppCommand.ShowInProject, within, commands.Row("a")));
    }

    [AppKitFact]
    public void The_key_for_showing_a_task_in_its_project_says_when_its_there_already()
    {
        var presenter = FakeAccount.Presenter();
        var said = new List<string>();
        var commands = new TaskCommands(presenter, new RecordingLog(), said.Add);

        Assert.False(commands.Explain(AppCommand.ShowInProject, "a"));

        presenter.Select(ViewSelection.OfProject("p1"));

        Assert.True(commands.Explain(AppCommand.ShowInProject, "a"));
        Assert.Equal(["This task is already shown in its project."], said);
    }

    [AppKitFact]
    public async Task A_turned_away_token_doesnt_stop_a_key_that_only_looks_being_explained()
    {
        var api = new FakeApi();
        var presenter = FakeAccount.Presenter(api);
        var said = new List<string>();
        var commands = new TaskCommands(presenter, new RecordingLog(), said.Add);
        presenter.Select(ViewSelection.OfProject("p1"));

        api.Throw = new TodoistAuthException("rejected");
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));

        // Indenting is refused by the token, which the banner says.
        Assert.False(commands.Explain(AppCommand.Indent, "a"));
        Assert.True(commands.Explain(AppCommand.ShowInProject, "a"));
        Assert.Equal(["This task is already shown in its project."], said);
    }

    [AppKitFact]
    public void A_task_the_role_doesnt_let_change_is_greyed_and_says_why_when_its_asked_anyway()
    {
        const string refusal = "Your role in Team doesn't let you change its tasks or sections.";
        var presenter = FakeAccount.Presenter(prepare: store =>
        {
            store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
            store.PutResource("projects", "w", """{"id":"w","name":"Team","workspace_id":"ws","role":"COMPLETE_ONLY"}""");
            store.PutResource("items", "t", """{"id":"t","content":"Theirs","project_id":"w","child_order":1}""");
        });
        var said = new List<string>();
        var log = new RecordingLog();
        var commands = new TaskCommands(presenter, log, said.Add);
        var opened = false;
        commands.OpenDeadline = _ => opened = true;

        // A click on the tick, and a key the menu's greyed for.
        commands.Run(AppCommand.ToggleComplete, "t");
        Assert.True(commands.Explain(AppCommand.Indent, "t"));
        commands.Run(AppCommand.Deadline, "t");

        // A name typed over the row, which gets here without going through a command.
        commands.Rename("t", "Changed");

        Assert.Equal(["In Team you can only complete tasks assigned to you.", refusal, refusal, refusal], said);
        Assert.False(opened);
        Assert.Equal("Theirs", commands.Row("t")?.Content);
        Assert.Empty(log.Lines);
        Assert.True(commands.State(AppCommand.Reminders, "t").Enabled);
    }

    [AppKitFact]
    public void A_task_whose_project_has_gone_stays_where_it_is_and_says_so()
    {
        var presenter = FakeAccount.Presenter(prepare: store =>
            store.PutResource("items", "c", """{"id":"c","content":"Lost","project_id":"gone","child_order":3}"""));
        var said = new List<string>();
        var selected = new List<string>();
        var commands = new TaskCommands(presenter, new RecordingLog(), said.Add) { SelectWhenShown = selected.Add };
        var before = presenter.Selection;

        Assert.False(commands.ShowInProject("c"));

        Assert.Equal(before, presenter.Selection);
        Assert.Empty(selected);
        Assert.Equal(["The task or its project is no longer there."], said);
    }

    [AppKitFact]
    public void Every_command_on_offer_has_a_name()
        => Assert.All(TaskCommands.Offered, command => Assert.False(string.IsNullOrWhiteSpace(Label(command)), command.ToString()));

    private string Label(AppCommand command) => TaskCommands.Label(command, _commands.State(command, "a"), _commands.Row("a"));
}
