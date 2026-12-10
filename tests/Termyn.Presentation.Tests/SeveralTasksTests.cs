using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Several tasks selected at once: what the menus offer over them, what the panel says, and what
/// each of the things that can be done to several does.
/// </summary>
public class SeveralTasksTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    // ---- What the menus offer ------------------------------------------------------------------

    public static TheoryData<AppCommand> TaskCommands()
        => new(Enum.GetValues<AppCommand>().Where(Commands.IsTaskCommand));

    [Theory]
    [MemberData(nameof(TaskCommands))]
    public void Over_several_only_what_can_act_on_several_is_offered(AppCommand command)
    {
        // Everything else is about one task: its name, its labels, its place among its neighbours.
        var context = new CommandContext(
            Abilities: new TaskAbilities(true, true, true, true, true, true, true),
            Tasks: [Row("a", due: "Today"), Row("b", due: "Today")],
            Schedule: ScheduleDays.From(Today, DayOfWeek.Saturday, DayOfWeek.Monday));

        Assert.Equal(Commands.ActsOnSeveral(command), Commands.StateOf(command, context).Enabled);
    }

    [Fact]
    public void Ticking_off_dates_priorities_deleting_and_moving_are_what_act_on_several()
        => Assert.Equal(
            new HashSet<AppCommand>
            {
                AppCommand.ToggleComplete,
                AppCommand.Due, AppCommand.DueToday, AppCommand.DueTomorrow, AppCommand.DueWeekend, AppCommand.DueNextWeek, AppCommand.DueNone,
                AppCommand.Deadline,
                AppCommand.Priority1, AppCommand.Priority2, AppCommand.Priority3, AppCommand.Priority4,
                AppCommand.MoveTo, AppCommand.Delete,
            },
            Enum.GetValues<AppCommand>().Where(Commands.ActsOnSeveral).ToHashSet());

    [Fact]
    public void A_day_is_ticked_only_when_every_one_of_them_is_due_on_it()
    {
        var schedule = ScheduleDays.From(Today, DayOfWeek.Saturday, DayOfWeek.Monday);
        var due = Row("a", due: "Today") with { DueOn = Today };

        Assert.True(Commands.StateOf(AppCommand.DueToday, Several(due, due) with { Schedule = schedule }).Checked);
        Assert.False(Commands.StateOf(AppCommand.DueToday, Several(due, Row("b")) with { Schedule = schedule }).Checked);
    }

    [Fact]
    public void Clearing_due_dates_is_offered_when_any_of_them_has_one()
    {
        Assert.True(Commands.StateOf(AppCommand.DueNone, Several(Row("a"), Row("b", due: "Today"))).Enabled);
        Assert.False(Commands.StateOf(AppCommand.DueNone, Several(Row("a"), Row("b"))).Enabled);
    }

    [Fact]
    public void Over_a_mix_of_done_and_open_it_offers_to_tick_them_off()
        => Assert.Equal(
            Strings.CommandComplete,
            Commands.StateOf(AppCommand.ToggleComplete, Several(Row("a", completed: true), Row("b"))).Label);

    [Fact]
    public void Over_several_all_done_it_offers_to_put_them_back()
        => Assert.Equal(
            Strings.CommandReopen,
            Commands.StateOf(AppCommand.ToggleComplete, Several(Row("a", completed: true), Row("b", completed: true))).Label);

    [Fact]
    public void A_priority_is_ticked_only_when_every_one_of_them_has_it()
    {
        Assert.True(Commands.StateOf(AppCommand.Priority1, Several(Row("a", Priority.P1), Row("b", Priority.P1))).Checked);
        Assert.False(Commands.StateOf(AppCommand.Priority1, Several(Row("a", Priority.P1), Row("b", Priority.P2))).Checked);
    }

    [Fact]
    public void Moving_several_is_greyed_when_one_of_them_cant_go()
        => Assert.False(Commands.StateOf(AppCommand.MoveTo, Several(Row("a"), Row("b")) with { Abilities = new TaskAbilities() }).Enabled);

    [Fact]
    public void Nothing_selected_still_offers_nothing()
        => Assert.All(
            Enum.GetValues<AppCommand>().Where(Commands.IsTaskCommand),
            c => Assert.False(Commands.StateOf(c, CommandContext.Empty).Enabled, c.ToString()));

    // ---- The panel -----------------------------------------------------------------------------

    [Fact]
    public void Several_selected_is_about_none_of_them()
    {
        // Not the project either, whose description would be open to edit under a heading that
        // named it while the user's attention was on three of its tasks.
        var project = new SidebarNode(SidebarKind.Project, "p", "Work", 1, "project:p");

        var subject = PanelSubject.Of(Row("a"), project, selected: 3);

        Assert.Equal(SubjectKind.None, subject.Kind);
        Assert.Null(subject.Id);
        Assert.Equal("3 tasks selected", subject.About);
    }

    [Fact]
    public void One_selected_is_still_about_that_one()
        => Assert.Equal(SubjectKind.Task, PanelSubject.Of(Row("a"), null, selected: 1).Kind);

    // ---- Ticking off ---------------------------------------------------------------------------

    [Fact]
    public void Ticking_off_a_parent_and_its_sub_task_together_closes_the_parent_alone()
    {
        // The parent takes the sub-task with it. A close of its own would be a second one for a
        // task the first has already finished.
        var presenter = NewPresenter(Family(), out var engine);

        presenter.Complete(["parent", "child"]);

        Assert.Equal(["parent"], Asked(engine, "item_close"));
        Assert.True(Item(engine, "child").Completed);
    }

    [Fact]
    public void A_sub_task_picked_out_with_a_repeating_parent_is_ticked_off_in_its_own_right()
    {
        // A repeating task moves on to its next date rather than being finished, and takes nothing
        // under it along, so leaving the sub-task to it left the sub-task open.
        var store = Family();
        store.PutResource("items", "repeat", """{"id":"repeat","content":"Water the plants","project_id":"work","child_order":3,"due":{"date":"2026-07-31","string":"every day","is_recurring":true}}""");
        Put(store, "under", "Fill the can", parent: "repeat");
        var presenter = NewPresenter(store, out var engine);

        presenter.Complete(["repeat", "under"]);

        Assert.Equal(["repeat", "under"], Asked(engine, "item_close").Order());
        Assert.True(Item(engine, "under").Completed);
    }

    [Fact]
    public void Tasks_ticked_off_together_come_back_with_one_undo()
    {
        var presenter = NewPresenter(Family(), out var engine);
        presenter.Complete(["parent", "other"]);

        Assert.True(presenter.Undo());

        Assert.All(["parent", "child", "other"], id => Assert.False(Item(engine, id).Completed));
    }

    [Fact]
    public void Each_task_ticked_off_together_has_its_own_line_in_the_history()
    {
        var presenter = NewPresenter(Family(), out _);

        presenter.Complete(["parent", "other"]);

        Assert.Equal(["Completed “Other”", "Completed “Parent”"], presenter.History.Recent().Select(h => h.Said).Take(2).Order());
    }

    [Fact]
    public void Tasks_put_back_together_are_open_again()
    {
        var presenter = NewPresenter(Family(), out var engine);
        presenter.Complete(["parent"]);
        presenter.Complete(["other"]);

        presenter.Reopen(["parent", "other"]);

        Assert.All(["parent", "child", "other"], id => Assert.False(Item(engine, id).Completed));
    }

    // ---- Deleting ------------------------------------------------------------------------------

    [Fact]
    public void Deleting_a_parent_and_its_sub_task_together_deletes_the_parent_alone()
    {
        var presenter = NewPresenter(Family(), out var engine);

        presenter.Delete(["child", "parent"]);

        Assert.Equal(["parent"], Asked(engine, "item_delete"));
    }

    [Fact]
    public async Task Deleting_a_completed_parent_and_sub_task_out_of_the_archive_deletes_the_parent_alone()
    {
        // The archive's tasks aren't in the model, so their parents were invisible, and the sub-task
        // got a delete of its own. The server deletes it with its parent, and the second delete
        // names a task that's gone.
        var api = new FakeApi
        {
            Completed = _ => new CompletedPage(
            [
                Json.Change("items", "ap", """{"id":"ap","content":"Done parent","project_id":"work","checked":true}"""),
                Json.Change("items", "ac", """{"id":"ac","content":"Done child","project_id":"work","parent_id":"ap","checked":true}"""),
            ], null),
        };
        var presenter = NewPresenter(Family(), out var engine, api);
        await engine.FetchCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Delete(["ap", "ac"]);

        Assert.Equal(["ap"], Asked(engine, "item_delete"));
    }

    [Fact]
    public async Task A_sub_task_named_as_it_was_before_a_sync_still_goes_with_its_parent()
    {
        // The outline can still hold a task under the name it was made with, between a sync giving
        // it the server's and the rows being drawn again.
        var api = new FakeApi
        {
            Next = commands => new SyncResponse
            {
                SyncToken = "s1",
                SyncStatus = commands.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
                TempIdMapping = commands.Where(c => c.TempId is not null).ToDictionary(c => c.TempId!, c => "real-" + c.TempId),
            },
        };
        var presenter = NewPresenter(Family(), out var engine, api);
        var parent = engine.AddItem(new JsonObject { ["content"] = "New parent", ["project_id"] = "work" });
        var child = engine.AddItem(new JsonObject { ["content"] = "New child", ["project_id"] = "work", ["parent_id"] = parent });
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        presenter.Delete([parent, child]);

        Assert.Equal(["real-" + parent], Asked(engine, "item_delete"));
    }

    [Fact]
    public void Tasks_deleted_together_come_back_with_one_undo()
    {
        var presenter = NewPresenter(Family(), out var engine);
        presenter.Delete(["parent", "other"]);

        Assert.True(presenter.Undo());

        Assert.Equal(["child", "other", "parent"], engine.Snapshot().Items.Select(i => i.Id).Order());
    }

    [Fact]
    public void A_parent_deleted_with_another_task_takes_its_sub_task_off_the_list()
    {
        // Only the parent is sent, since the server takes the sub-task with it. Left until a sync
        // said so, the sub-task sat on the list as a top-level task.
        var presenter = NewPresenter(Family(), out var engine);

        presenter.Delete(["parent", "other"]);

        Assert.Empty(engine.Snapshot().Items);
    }

    [Fact]
    public async Task A_completed_task_deleted_out_of_the_archive_is_named_in_the_history()
    {
        // Named from the model alone, it was "a task", though the row it came from said what it was.
        var presenter = NewPresenter(Family(), out var engine, Archived());
        await engine.FetchCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Delete(["done", "other"]);

        Assert.Contains("Deleted “Done”", presenter.History.Recent().Select(h => h.Said));
    }

    [Fact]
    public async Task One_completed_task_deleted_out_of_the_archive_is_named_in_the_history_too()
    {
        var presenter = NewPresenter(Family(), out var engine, Archived());
        await engine.FetchCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Delete("done");

        Assert.Equal("Deleted “Done”", presenter.History.Recent().Single().Said);
    }

    [Fact]
    public async Task Completed_tasks_put_back_out_of_the_archive_are_named_in_the_history()
    {
        var presenter = NewPresenter(Family(), out var engine, Archived());
        await engine.FetchCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Reopen(["done"]);

        Assert.Equal("Reopened “Done”", presenter.History.Recent().Single().Said);
    }

    // ---- A priority ----------------------------------------------------------------------------

    [Fact]
    public void A_priority_given_to_several_goes_on_each_and_passes_over_those_that_have_it()
    {
        var store = Family();
        Put(store, "other", "Other", priority: 4);   // API 4 is P1
        var presenter = NewPresenter(store, out var engine);

        Assert.True(presenter.SetPriority(["parent", "other"], Priority.P1));

        Assert.Equal(["parent"], Asked(engine, "item_update"));
        Assert.Equal(Priority.P1, Item(engine, "parent").Priority);
    }

    [Fact]
    public void A_priority_they_all_have_already_writes_nothing()
    {
        var presenter = NewPresenter(Family(), out var engine);

        Assert.False(presenter.SetPriority(["parent", "other"], Priority.P4));

        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public void A_priority_is_noted_only_for_the_tasks_it_could_be_given_to()
    {
        // A task the model doesn't hold, such as a completed one out of the archive, is declined
        // the edit. Counted anyway, the history said it had been changed.
        var presenter = NewPresenter(Family(), out var engine);

        Assert.True(presenter.SetPriority(["parent", "gone"], Priority.P1));

        Assert.Equal(["parent"], Asked(engine, "item_update"));
        Assert.Single(presenter.History.Recent());
    }

    [Fact]
    public void A_priority_for_tasks_none_of_which_is_held_writes_nothing_and_says_so()
    {
        var presenter = NewPresenter(Family(), out var engine);

        Assert.False(presenter.SetPriority(["gone", "also-gone"], Priority.P1));

        Assert.Empty(engine.Outbox);
        Assert.Empty(presenter.History.Recent());
    }

    [Fact]
    public void A_priority_given_to_several_is_saved_in_one_commit()
    {
        // Each commit waits on the disk, so one for each task made a long run of them slow.
        var store = new FillingStore(Family());
        var presenter = NewPresenter(store, out _);

        presenter.SetPriority(["parent", "child", "other"], Priority.P1);

        Assert.Equal(1, store.Commits);
    }

    [Fact]
    public void A_priority_the_store_gives_out_on_partway_changes_nothing_and_notes_nothing()
    {
        // Noted as each was written, the history said the first had been changed when the store
        // had taken it back with the rest.
        var store = new FillingStore(Family()) { WritesLeft = 1 };
        var presenter = NewPresenter(store, out var engine);

        Assert.Throws<IOException>(() => presenter.SetPriority(["parent", "other"], Priority.P1));

        Assert.Equal(Priority.P4, Item(engine, "parent").Priority);
        Assert.Empty(presenter.History.Recent());
    }

    // ---- Dates ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_day_given_to_several_keeps_each_ones_time_and_repeat(bool typed)
    {
        // Set whole, as one task's due date is, the repeating one would stop repeating, and nobody
        // had been shown that it did.
        var presenter = NewPresenter(Dated(), out var engine);
        var friday = new DateOnly(2026, 8, 7);

        Assert.True(typed ? presenter.SetDueFromText(["plain", "timed", "repeat"], "7 Aug 2026") : presenter.Reschedule(["plain", "timed", "repeat"], friday));

        Assert.Equal("2026-08-07", Item(engine, "plain").DueDate);
        Assert.Equal("2026-08-07T16:30:00", Item(engine, "timed").DueDate);
        Assert.Equal("2026-08-07T09:00:00", Item(engine, "repeat").DueDate);
        Assert.Equal("every monday 9am", Item(engine, "repeat").DueText);
        Assert.True(Item(engine, "repeat").IsRecurring);
    }

    [Fact]
    public void One_fixed_in_another_timezone_goes_to_the_same_day_as_the_rest()
    {
        // Nine in Auckland, which is the evening before in UTC.
        var store = Dated();
        store.PutResource("user", "user", """{"id":"u1","tz_info":{"timezone":"UTC"}}""");
        store.PutResource("items", "fixed", """{"id":"fixed","content":"Fixed","project_id":"work","child_order":4,"due":{"date":"2026-08-02T21:00:00Z","timezone":"Pacific/Auckland","is_recurring":false}}""");
        var presenter = NewPresenter(store, out var engine);

        Assert.True(presenter.Reschedule(["timed", "fixed"], new DateOnly(2026, 8, 7)));

        Assert.Equal("2026-08-07T16:30:00", Item(engine, "timed").DueDate);
        Assert.Equal("2026-08-07T21:00:00Z", Item(engine, "fixed").DueDate);
    }

    [Fact]
    public void A_time_typed_with_the_day_goes_on_all_of_them_and_the_repeat_is_still_kept()
    {
        var presenter = NewPresenter(Dated(), out var engine);

        presenter.SetDueFromText(["plain", "timed", "repeat"], "7 Aug 2026 11:00");

        Assert.All(["plain", "timed", "repeat"], id => Assert.Equal("2026-08-07T11:00:00", Item(engine, id).DueDate));
        Assert.True(Item(engine, "repeat").IsRecurring);
    }

    [Fact]
    public void A_task_already_due_that_day_is_passed_over_unless_the_time_is_new()
    {
        var presenter = NewPresenter(Dated(), out var engine);
        var day = new DateOnly(2026, 8, 3);

        Assert.False(presenter.Reschedule(["timed", "repeat"], day));
        Assert.Empty(engine.Outbox);

        Assert.True(presenter.Reschedule(["timed", "repeat"], day, new TimeOnly(9, 0)));
        Assert.Equal(["timed"], Asked(engine, "item_update"));
    }

    [Fact]
    public void A_repeat_typed_for_several_goes_on_all_of_them()
    {
        var presenter = NewPresenter(Dated(), out var engine);

        Assert.True(presenter.SetDueFromText(["plain", "repeat"], "every day"));

        Assert.All(["plain", "repeat"], id => Assert.Equal("every day", Item(engine, id).DueText));
        Assert.All(["plain", "repeat"], id => Assert.True(Item(engine, id).IsRecurring));
    }

    [Fact]
    public void A_repeat_one_of_them_is_already_on_isnt_sent_for_it_again()
    {
        var presenter = NewPresenter(Dated(), out var engine);

        presenter.SetDueFromText(["plain", "repeat"], "Every Monday 9am");

        Assert.Equal(["plain"], Asked(engine, "item_update"));
    }

    [Fact]
    public void Words_only_Todoist_can_read_are_kept_off_a_task_that_repeats()
    {
        // They could be a single day, which would end the repeat.
        var presenter = NewPresenter(Dated(), out var engine);

        presenter.SetDueFromText(["plain", "repeat"], "in three weeks");

        Assert.Equal(["plain"], Asked(engine, "item_update"));
        Assert.True(Item(engine, "repeat").IsRecurring);
    }

    [Fact]
    public void Words_only_Todoist_can_read_replace_a_repeat_when_told_they_may()
    {
        var presenter = NewPresenter(Dated(), out var engine);

        presenter.SetDueFromText(["plain", "repeat"], "jeden Montag", replaceRepeats: true);

        Assert.Equal(["plain", "repeat"], Asked(engine, "item_update"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_task_whose_words_Todoist_hasnt_read_yet_is_moved_even_to_the_day_it_had(bool alone)
    {
        // It still shows the day it had before the words. Passed over for that, it went wherever
        // the words said at the next sync.
        var presenter = NewPresenter(Dated(), out var engine);
        var day = new DateOnly(2026, 8, 3);
        presenter.SetDueFromText("timed", "in three weeks");

        Assert.True(alone ? presenter.Reschedule("timed", day) : presenter.Reschedule(["timed", "repeat"], day));

        Assert.Equal(["timed", "timed"], Asked(engine, "item_update"));
        Assert.Equal("2026-08-03T16:30:00", JsonNode.Parse(engine.Outbox[^1].ArgsJson)!["due"]!["date"]!.ToString());

        // Settled by the date that went after the words, so asking again writes nothing.
        Assert.False(alone ? presenter.Reschedule("timed", day) : presenter.Reschedule(["timed", "repeat"], day));
    }

    [Fact]
    public void Clearing_several_takes_every_due_date_and_passes_over_a_task_without_one()
    {
        var presenter = NewPresenter(Dated(), out var engine);

        Assert.True(presenter.ClearDue(["plain", "timed", "repeat"]));

        Assert.Equal(["timed", "repeat"], Asked(engine, "item_update"));
        Assert.All(["timed", "repeat"], id => Assert.Null(Item(engine, id).DueDate));
        Assert.False(Item(engine, "repeat").IsRecurring);
    }

    [Fact]
    public void Only_the_repeating_tasks_the_account_holds_are_counted_as_repeating()
        => Assert.Equal(1, NewPresenter(Dated(), out _).RepeatingAmong(["plain", "timed", "repeat", "gone"]));

    [Fact]
    public void A_deadline_given_to_several_goes_on_each_and_leaves_the_due_dates_alone()
    {
        var presenter = NewPresenter(Dated(), out var engine);
        var day = new DateOnly(2026, 8, 14);
        presenter.SetDeadline("plain", day);

        Assert.True(presenter.SetDeadline(["plain", "timed", "repeat"], day));

        // The first is the single write above, so the batch passed over the task that had it.
        Assert.Equal(["plain", "timed", "repeat"], Asked(engine, "item_update"));
        Assert.All(["plain", "timed", "repeat"], id => Assert.Equal("2026-08-14", Item(engine, id).Deadline));
        Assert.Equal("2026-08-03T09:00:00", Item(engine, "repeat").DueDate);

        Assert.True(presenter.SetDeadline(["plain", "timed", "repeat"], null));
        Assert.All(["plain", "timed", "repeat"], id => Assert.Null(Item(engine, id).Deadline));
    }

    [Fact]
    public void A_sub_task_picked_out_with_its_parent_is_dated_in_its_own_right()
    {
        // Unlike a move or a delete, which the parent takes it along on.
        var presenter = NewPresenter(Family(), out var engine);

        presenter.Reschedule(["parent", "child"], Today);

        Assert.Equal(["parent", "child"], Asked(engine, "item_update"));
    }

    [Fact]
    public void A_date_is_noted_only_for_the_tasks_it_could_be_given_to()
    {
        var presenter = NewPresenter(Family(), out _);

        Assert.True(presenter.Reschedule(["parent", "gone"], Today));
        Assert.Single(presenter.History.Recent());
        Assert.False(presenter.Reschedule(["gone"], Today));
    }

    [Fact]
    public void A_day_given_to_several_is_saved_in_one_commit()
    {
        var store = new FillingStore(Family());
        var presenter = NewPresenter(store, out _);

        presenter.Reschedule(["parent", "child", "other"], Today);

        Assert.Equal(1, store.Commits);
    }

    [Fact]
    public void A_day_the_store_gives_out_on_partway_changes_nothing_and_notes_nothing()
    {
        var store = new FillingStore(Family()) { WritesLeft = 1 };
        var presenter = NewPresenter(store, out var engine);

        Assert.Throws<IOException>(() => presenter.Reschedule(["parent", "other"], Today));

        Assert.Null(Item(engine, "parent").DueDate);
        Assert.Empty(presenter.History.Recent());
    }

    // ---- The date boxes ------------------------------------------------------------------------

    [Fact]
    public void An_empty_box_is_refused_for_several_unless_it_opened_on_a_day_they_share()
    {
        Assert.False(DayBoxText.ForDueOfSeveral(DayReading.Blank, shared: false, repeats: false, english: true).Accepted);
        Assert.True(DayBoxText.ForDueOfSeveral(DayReading.Blank, shared: true, repeats: false, english: true).Accepted);
        Assert.False(DayBoxText.ForDeadlineOfSeveral(DayReading.Blank, shared: false, english: true).Accepted);
        Assert.True(DayBoxText.ForDeadlineOfSeveral(DayReading.Blank, shared: true, english: true).Accepted);
    }

    [Fact]
    public void Words_only_Todoist_can_read_are_refused_when_one_of_them_repeats()
    {
        Assert.False(DayBoxText.ForDueOfSeveral(DayReading.Unread, shared: true, repeats: true, english: true).Accepted);
        Assert.True(DayBoxText.ForDueOfSeveral(DayReading.Unread, shared: true, repeats: false, english: true).Accepted);
    }

    [Fact]
    public void They_are_taken_for_an_account_that_has_no_other_way_to_write_a_repeat()
        => Assert.True(DayBoxText.ForDueOfSeveral(DayReading.Unread, shared: true, repeats: true, english: false).Accepted);

    [Fact]
    public void A_day_says_the_repeating_ones_keep_repeating_only_when_there_are_some()
    {
        Assert.EndsWith("repeating tasks keep repeating", DayBoxText.ForDueOfSeveral(DayReading.On(Today), shared: true, repeats: true, english: true).Says);
        Assert.Equal(DayBoxText.ForDue(DayReading.On(Today)), DayBoxText.ForDueOfSeveral(DayReading.On(Today), shared: true, repeats: false, english: true));
    }

    // ---- Taking it back ------------------------------------------------------------------------

    public static TheoryData<string, Func<MainPresenter, IReadOnlyList<string>, bool>> Edits() => new()
    {
        { "priority", (presenter, ids) => presenter.SetPriority(ids, Priority.P1) },
        { "day", (presenter, ids) => presenter.Reschedule(ids, new DateOnly(2026, 8, 20)) },
        { "no due date", (presenter, ids) => presenter.ClearDue(ids) },
        { "repeat", (presenter, ids) => presenter.SetDueFromText(ids, "every day") },
        { "repeat with a start and an end", (presenter, ids) => presenter.SetDueFromText(ids, "every day starting 2026-11-10 until 2026-11-20") },
        { "deadline", (presenter, ids) => presenter.SetDeadline(ids, new DateOnly(2026, 8, 30)) },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public void Several_edited_together_are_one_undo_and_one_redo(string edit, Func<MainPresenter, IReadOnlyList<string>, bool> make)
    {
        _ = edit;
        var presenter = NewPresenter(Dated(), out var engine);
        string[] ids = ["plain", "timed", "repeat"];
        var before = Raw(engine, ids);
        Assert.True(make(presenter, ids));
        var after = Raw(engine, ids);
        Assert.NotEqual(before, after);

        Assert.True(presenter.Undo());
        Assert.Equal(before, Raw(engine, ids));
        Assert.Equal(0, engine.PendingCount);
        Assert.False(presenter.CanUndo);

        Assert.True(presenter.Redo());
        Assert.Equal(after, Raw(engine, ids));
        Assert.False(presenter.CanRedo);
    }

    [Theory]
    [InlineData("every day starting 2026-11-10 until 2026-11-20")]

    // Starting when it's already due, so the date that follows the words is the one held beside them.
    [InlineData("every day at 16:30 starting 2026-08-03 until 2026-08-20")]
    public void One_tasks_repeat_with_a_start_and_an_end_is_one_undo_too(string words)
    {
        var presenter = NewPresenter(Dated(), out var engine);
        var before = Raw(engine, ["timed"]);
        presenter.SetDueFromText("timed", words);
        Assert.Equal(2, engine.PendingCount);

        Assert.True(presenter.Undo());

        Assert.Equal(before, Raw(engine, ["timed"]));
        Assert.Equal(0, engine.PendingCount);
    }

    // ---- Moving --------------------------------------------------------------------------------

    [Fact]
    public void Several_moved_together_are_saved_in_one_commit()
    {
        var store = new FillingStore(Family());
        var presenter = NewPresenter(store, out _);
        var home = presenter.DestinationsFor(["parent", "other"]).Single(d => d.Path == "Home");

        Assert.Equal(2, presenter.MoveTo(["parent", "other"], home));

        Assert.Equal(1, store.Commits);
    }

    [Fact]
    public void A_move_the_store_gives_out_on_partway_changes_nothing_and_notes_nothing()
    {
        var store = new FillingStore(Family()) { WritesLeft = 1 };
        var presenter = NewPresenter(store, out var engine);
        var home = presenter.DestinationsFor(["parent", "other"]).Single(d => d.Path == "Home");

        Assert.Throws<IOException>(() => presenter.MoveTo(["parent", "other"], home));

        Assert.Equal("work", Item(engine, "parent").ProjectId);
        Assert.Empty(presenter.History.Recent());
    }

    [Fact]
    public void Moving_several_sends_each_and_leaves_a_sub_task_under_its_parent()
    {
        var presenter = NewPresenter(Family(), out var engine);
        var home = presenter.DestinationsFor(["parent", "child", "other"]).Single(d => d.Path == "Home");

        Assert.Equal(2, presenter.MoveTo(["parent", "child", "other"], home));

        Assert.Equal("home", Item(engine, "parent").ProjectId);
        Assert.Equal("home", Item(engine, "other").ProjectId);
        Assert.Equal("parent", Item(engine, "child").ParentId);
    }

    [Fact]
    public void The_place_they_all_sit_is_marked_as_where_they_are()
    {
        var presenter = NewPresenter(Family(), out _);

        Assert.Equal("work", presenter.DestinationsFor(["parent", "other"]).Single(d => d.Here).Id);
    }

    [Fact]
    public void A_sub_task_picked_out_with_its_parent_doesnt_stop_the_parents_place_being_marked()
    {
        // The sub-task goes with its parent, so only the parent's place counts. Counting the
        // sub-task's left the parent's own project on offer, and choosing it moved nothing.
        var presenter = NewPresenter(Family(), out _);

        Assert.Equal("work", presenter.DestinationsFor(["parent", "child"]).Single(d => d.Here).Id);
    }

    [Fact]
    public void Nowhere_is_marked_when_they_sit_in_different_places()
    {
        // The picker won't send a task where it's marked as sitting, and the one not there yet has
        // every reason to go.
        var store = Family();
        Put(store, "other", "Other", project: "home");
        var presenter = NewPresenter(store, out _);

        Assert.DoesNotContain(presenter.DestinationsFor(["parent", "other"]), d => d.Here);
    }

    [Fact]
    public void Several_can_be_moved_only_when_every_one_of_them_is_held()
    {
        var presenter = NewPresenter(Family(), out _);

        Assert.True(presenter.AbilitiesForAll(["parent", "other"]).CanMoveTo);
        Assert.False(presenter.AbilitiesForAll(["parent", "gone"]).CanMoveTo);
    }

    [Fact]
    public void What_several_can_do_together_is_only_a_move()
    {
        // Indenting, nudging and the rest turn on one task's place among its neighbours.
        var presenter = NewPresenter(Family(), out _);

        Assert.Equal(new TaskAbilities(CanMoveTo: true), presenter.AbilitiesForAll(["parent", "other"]));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static TaskRow Row(string id, Priority priority = Priority.P4, bool completed = false, string due = "")
        => new(id, id, priority, "Work", due, [], Completed: completed);

    private static CommandContext Several(params TaskRow[] rows)
        => new(Abilities: new TaskAbilities(CanMoveTo: true), Tasks: rows);

    /// <summary>The tasks the outbox names in commands of one kind, in the order it'll send them.</summary>
    private static List<string> Asked(SyncEngine engine, string type)
        => engine.Outbox
            .Where(c => c.Type == type)
            .Select(c => JsonNode.Parse(c.ArgsJson)!["id"]!.ToString())
            .ToList();

    /// <summary>Some tasks as the engine holds them, with nothing left out.</summary>
    private static List<string> Raw(SyncEngine engine, IReadOnlyList<string> ids)
        => ids.Select(id => engine.RawResource("items", id)!.ToJsonString()).ToList();

    private static TaskItem Item(SyncEngine engine, string id) => engine.Snapshot().Items.Single(i => i.Id == id);

    /// <summary>A server whose archive holds one completed task, called Done.</summary>
    private static FakeApi Archived() => new()
    {
        Completed = _ => new CompletedPage(
            [Json.Change("items", "done", """{"id":"done","content":"Done","project_id":"work","checked":true}""")],
            null),
    };

    /// <summary>
    /// Two projects, and in Work a parent with a sub-task under it and another task beside them.
    /// </summary>
    private static InMemorySnapshotStore Family()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "work", """{"id":"work","name":"Work","child_order":1}""");
        store.PutResource("projects", "home", """{"id":"home","name":"Home","child_order":2}""");
        Put(store, "parent", "Parent", order: 1);
        Put(store, "child", "Child", parent: "parent");
        Put(store, "other", "Other", order: 2);
        return store;
    }

    /// <summary>A task with no due date, one due at a time, and one that repeats, the last two on one day.</summary>
    private static InMemorySnapshotStore Dated()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "work", """{"id":"work","name":"Work","child_order":1}""");
        store.PutResource("items", "plain", """{"id":"plain","content":"Plain","project_id":"work","child_order":1}""");
        store.PutResource("items", "timed", """{"id":"timed","content":"Timed","project_id":"work","child_order":2,"due":{"date":"2026-08-03T16:30:00","string":"3 Aug 16:30","is_recurring":false}}""");
        store.PutResource("items", "repeat", """{"id":"repeat","content":"Repeat","project_id":"work","child_order":3,"due":{"date":"2026-08-03T09:00:00","string":"every monday 9am","lang":"en","is_recurring":true}}""");
        return store;
    }

    private static void Put(
        InMemorySnapshotStore store,
        string id,
        string content,
        string project = "work",
        string? parent = null,
        int order = 1,
        int priority = 1)
    {
        var item = new JsonObject
        {
            ["id"] = id,
            ["content"] = content,
            ["project_id"] = project,
            ["child_order"] = order,
            ["priority"] = priority,
        };

        if (parent is not null) item["parent_id"] = parent;

        store.PutResource("items", id, item.ToJsonString());
    }

    private static MainPresenter NewPresenter(ISnapshotStore store, out SyncEngine engine, FakeApi? api = null)
    {
        engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        return new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)));
    }
}
