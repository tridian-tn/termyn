using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.TestSupport;
using static Termyn.TestSupport.Flushing;

namespace Termyn.Core.Tests;

/// <summary>
/// Taking back an edit to a task's name, priority, due date, deadline or labels, and making it
/// again.
/// </summary>
/// <remarks>
/// One that hasn't gone is dropped from the queue. One Todoist has is undone by another edit, and
/// what that sends matters as much as how the task looks here, so most of these read it.
/// </remarks>
public class EditUndoTests
{
    /// <summary>
    /// Each field undo covers: what it's set to, what's sent to put it back, and what's sent to
    /// make the change again.
    /// </summary>
    public static TheoryData<string, string, string, string> Edits() => new()
    {
        { "content", "\"Renamed\"", "\"Pay the gas bill\"", "\"Renamed\"" },
        { "priority", "4", "2", "4" },
        { "due", """{"date":"2026-08-20"}""", """{"date":"2026-08-03T16:30:00"}""", """{"date":"2026-08-20"}""" },
        { "due", "null", """{"date":"2026-08-03T16:30:00"}""", "null" },
        { "deadline", """{"date":"2026-08-30"}""", """{"date":"2026-08-10"}""", """{"date":"2026-08-30"}""" },
        { "deadline", "null", """{"date":"2026-08-10"}""", "null" },
        { "labels", """["home","urgent"]""", """["home","errand"]""", """["home","urgent"]""" },
    };

    // ---- Before it's sent ----------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Edits))]
    public void An_edit_still_queued_is_dropped_and_made_again(string field, string value, string back, string again)
    {
        _ = back;
        var engine = NewEngine(Bill());
        var before = Raw(engine, "bill");
        engine.UpdateItem("bill", Change(field, value));
        var after = Raw(engine, "bill");

        Assert.True(engine.Undo());

        Assert.Equal(before, Raw(engine, "bill"));
        Assert.Empty(engine.Outbox);
        Assert.False(engine.CanUndo);

        Assert.True(engine.Redo());

        Assert.Equal(after, Raw(engine, "bill"));
        Assert.Equal([Sent("bill", field, again)], Updates(engine));
        Assert.True(engine.CanUndo);
    }

    // ---- Once it's sent ------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task An_edit_Todoist_has_is_undone_by_sending_what_the_field_was(string field, string value, string back, string again)
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("bill", Change(field, value));
        await Flush(engine, api);

        Assert.True(engine.Undo());
        Assert.Equal([Sent("bill", field, back)], Updates(engine));
        await Flush(engine, api);

        Assert.True(engine.Redo());
        Assert.Equal([Sent("bill", field, again)], Updates(engine));
        await Flush(engine, api);

        Assert.True(engine.Undo());
        Assert.Equal([Sent("bill", field, back)], Updates(engine));
    }

    [Fact]
    public async Task An_edit_on_its_way_is_undone_by_another_behind_it()
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));
        var undone = false;

        api.Next = sent =>
        {
            undone = engine.Undo();
            return Taken(sent, ServerCopy("""{"id":"bill","content":"Pay the gas bill","priority":4}"""));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(undone);
        Assert.Equal([Sent("bill", "priority", "2")], Updates(engine));
        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
    }

    // ---- Only what it changed ------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_else_was_changed_since_stays(bool sent)
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("bill", Change("due", """{"date":"2026-08-20"}"""));
        if (sent) await Flush(engine, api);
        engine.UpdateItem("bill", Change("description", "\"Written since\""));

        Assert.True(engine.Undo());

        var item = Item(engine, "bill");
        Assert.Equal("2026-08-03T16:30:00", item.DueDate);
        Assert.Equal("Written since", item.Description);
        Assert.Contains(Sent("bill", "description", "\"Written since\""), Updates(engine));
    }

    [Fact]
    public async Task A_field_changed_elsewhere_since_goes_back_and_redo_returns_the_later_value()
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));
        await Flush(engine, api);
        await Receive(engine, api, """{"id":"bill","content":"Reworded elsewhere","priority":3}""");

        Assert.True(engine.Undo());
        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.Equal("Reworded elsewhere", Item(engine, "bill").Content);

        Assert.True(engine.Redo());
        Assert.Equal(Priority.P2, Item(engine, "bill").Priority);
    }

    [Fact]
    public async Task A_label_put_on_elsewhere_since_stays_on_through_undo_and_redo()
    {
        var (engine, api) = WithApi(Bill());
        engine.SetItemLabels("bill", ["home", "urgent"]);
        await Flush(engine, api);
        await Receive(engine, api, """{"id":"bill","content":"Pay the gas bill","labels":["home","urgent","shared"]}""");

        Assert.True(engine.Undo());
        Assert.Equal(["home", "shared", "errand"], Item(engine, "bill").Labels);

        Assert.True(engine.Redo());
        Assert.Equal(["home", "urgent", "shared"], Item(engine, "bill").Labels);
    }

    [Fact]
    public async Task What_the_server_sent_while_an_edit_waited_is_what_undo_goes_back_to()
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));

        // No verdict on the edit, and a change made on another device.
        await Receive(engine, api, """{"id":"bill","content":"Pay the gas bill","priority":3}""");
        Assert.Equal(Priority.P1, Item(engine, "bill").Priority);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await Flush(engine, api);

        Assert.True(engine.Undo());

        Assert.Equal([Sent("bill", "priority", "3")], Updates(engine));
    }

    // ---- Repeats -------------------------------------------------------------------------------

    [Fact]
    public async Task A_repeat_that_was_cleared_goes_back_as_its_words_and_then_the_occurrence_it_was_on()
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("repeat", Change("due", "null"));
        await Flush(engine, api);

        Assert.True(engine.Undo());

        Assert.Equal(
            [
                Sent("repeat", "due", """{"string":"jeden Montag","lang":"de"}"""),
                Sent("repeat", "due", """{"date":"2026-08-03T07:00:00Z","timezone":"Europe/Berlin","string":"jeden Montag","is_recurring":true,"lang":"de"}"""),
            ],
            Updates(engine));
        Assert.True(Item(engine, "repeat").IsRecurring);
        Assert.Equal("2026-08-03T07:00:00Z", Item(engine, "repeat").DueDate);

        // Two writes, and one press still undoes the redo.
        await Flush(engine, api);
        Assert.True(engine.Redo());
        Assert.Equal([Sent("repeat", "due", "null")], Updates(engine));
        await Flush(engine, api);
        Assert.True(engine.Undo());
        Assert.Equal(2, engine.PendingCount);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task An_occurrence_that_was_moved_goes_back_without_setting_the_repeat_again()
    {
        var (engine, api) = WithApi(Bill());
        engine.RescheduleItem("repeat", new DateOnly(2026, 8, 6));
        await Flush(engine, api);

        Assert.True(engine.Undo());

        Assert.Equal(
            [Sent("repeat", "due", """{"date":"2026-08-03T07:00:00Z","timezone":"Europe/Berlin","string":"jeden Montag","is_recurring":true,"lang":"de"}""")],
            Updates(engine));
    }

    [Fact]
    public async Task A_repeat_put_on_a_one_off_is_taken_off_by_the_date_it_had()
    {
        var (engine, api) = WithApi(Bill());
        engine.SetItemDueString("bill", "every friday", recurring: true);
        await Flush(engine, api);
        await Receive(engine, api, """{"id":"bill","content":"Pay the gas bill","due":{"date":"2026-08-07","string":"every friday","lang":"en","is_recurring":true}}""");

        Assert.True(engine.Undo());
        Assert.Equal([Sent("bill", "due", """{"date":"2026-08-03T16:30:00"}""")], Updates(engine));
        Assert.False(Item(engine, "bill").IsRecurring);
        await Flush(engine, api);

        // What the words came to rather than the words alone, which is what undo replaced.
        Assert.True(engine.Redo());
        Assert.Equal(
            [
                Sent("bill", "due", """{"string":"every friday","lang":"en"}"""),
                Sent("bill", "due", """{"date":"2026-08-07","string":"every friday","is_recurring":true,"lang":"en"}"""),
            ],
            Updates(engine));

        Assert.True(engine.Undo());
        Assert.Empty(engine.Outbox);
        Assert.Equal("2026-08-03T16:30:00", Item(engine, "bill").DueDate);
    }

    // ---- Words Todoist hasn't read -------------------------------------------------------------

    [Fact]
    public async Task Words_not_read_yet_go_back_as_words_and_not_as_the_date_before_them()
    {
        // Held beside the words until Todoist answers is the date from before them, and the task
        // was never going to be on that.
        var (engine, api) = WithApi(Bill());
        engine.SetItemDueString("bill", "in three weeks", recurring: false);
        engine.UpdateItem("bill", Change("due", """{"date":"2026-08-20"}"""));
        await Flush(engine, api);

        Assert.True(engine.Undo());
        Assert.Equal([Sent("bill", "due", """{"string":"in three weeks"}""")], Updates(engine));

        Assert.True(engine.Undo());
        Assert.Equal("2026-08-03T16:30:00", Item(engine, "bill").DueDate);
        Assert.Equal(Sent("bill", "due", """{"date":"2026-08-03T16:30:00"}"""), Updates(engine)[^1]);
    }

    [Fact]
    public async Task Words_not_read_yet_stay_words_when_the_server_sends_the_task_meanwhile()
    {
        var (engine, api) = WithApi(Bill());
        engine.SetItemDueString("bill", "in three weeks", recurring: false);
        engine.UpdateItem("bill", Change("due", """{"date":"2026-08-20"}"""));
        await Receive(engine, api, """{"id":"bill","content":"Reworded","due":{"date":"2026-08-03T16:30:00"}}""");
        _clock.Advance(TimeSpan.FromMinutes(10));
        await Flush(engine, api);

        Assert.True(engine.Undo());

        Assert.Equal([Sent("bill", "due", """{"string":"in three weeks"}""")], Updates(engine));
    }

    [Fact]
    public void Words_dropped_from_the_queue_are_sent_again_by_redo()
    {
        var engine = NewEngine(Bill());
        engine.SetItemDueString("bill", "every friday", recurring: true);
        Assert.True(engine.Undo());

        Assert.True(engine.Redo());

        Assert.Equal([Sent("bill", "due", """{"string":"every friday"}""")], Updates(engine));
        Assert.True(Item(engine, "bill").IsRecurring);
        Assert.Equal("2026-08-03T16:30:00", Item(engine, "bill").DueDate);
    }

    // ---- Two writes, one press -----------------------------------------------------------------

    [Fact]
    public void A_repeat_set_with_two_writes_is_dropped_with_one_undo()
    {
        var engine = NewEngine(Bill());
        var before = Raw(engine, "bill");
        SetRepeatWithStart(engine);
        var both = Updates(engine);

        Assert.True(engine.Undo());

        Assert.Equal(before, Raw(engine, "bill"));
        Assert.Empty(engine.Outbox);
        Assert.False(engine.CanUndo);

        Assert.True(engine.Redo());
        Assert.Equal(both, Updates(engine));
    }

    [Fact]
    public async Task A_repeat_set_with_two_writes_Todoist_has_is_undone_with_one()
    {
        var (engine, api) = WithApi(Bill());
        SetRepeatWithStart(engine);
        await Flush(engine, api);

        Assert.True(engine.Undo());

        Assert.Equal([Sent("bill", "due", """{"date":"2026-08-03T16:30:00"}""")], Updates(engine));
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task A_repeat_only_half_sent_has_the_rest_dropped_and_the_half_undone()
    {
        var (engine, api) = WithApi(Bill());
        SetRepeatWithStart(engine);

        // The words are taken, and the date's refused for now.
        api.Next = sent => new SyncResponse
        {
            SyncToken = "s2",
            SyncStatus = new Dictionary<string, CommandResult>
            {
                [sent[0].Uuid] = new(true, null, null),
                [sent[1].Uuid] = new(false, "BUSY", "Try later", 503),
            },
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, engine.PendingCount);

        Assert.True(engine.Undo());

        Assert.Equal([Sent("bill", "due", """{"date":"2026-08-03T16:30:00"}""")], Updates(engine));
        Assert.Equal("2026-08-03T16:30:00", Item(engine, "bill").DueDate);
    }

    // ---- Several tasks -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tasks_edited_together_go_back_and_forward_together(bool sent)
    {
        var (engine, api) = WithApi(Bill());
        string[] ids = ["bill", "repeat", "other"];
        var before = ids.Select(id => Item(engine, id).DueDate).ToList();

        engine.Together(() =>
        {
            foreach (var id in ids) engine.RescheduleItem(id, new DateOnly(2026, 8, 20));
        });
        var after = ids.Select(id => Item(engine, id).DueDate).ToList();
        if (sent) await Flush(engine, api);

        Assert.True(engine.Undo());
        Assert.Equal(before, ids.Select(id => Item(engine, id).DueDate));
        Assert.Equal(sent ? 3 : 0, engine.PendingCount);
        Assert.False(engine.CanUndo);

        Assert.True(engine.Redo());
        Assert.Equal(after, ids.Select(id => Item(engine, id).DueDate));
        Assert.False(engine.CanRedo);

        Assert.True(engine.Undo());
        Assert.Equal(before, ids.Select(id => Item(engine, id).DueDate));
    }

    [Fact]
    public async Task One_of_several_deleted_elsewhere_is_passed_over()
    {
        var (engine, api) = WithApi(Bill());
        engine.Together(() =>
        {
            engine.UpdateItem("bill", Change("priority", "4"));
            engine.UpdateItem("other", Change("priority", "4"));
        });
        await Flush(engine, api);
        await Remove(engine, api, "bill");

        Assert.True(engine.Undo());

        Assert.Equal([Sent("other", "priority", "1")], Updates(engine));
    }

    // ---- What isn't on the stack ---------------------------------------------------------------

    [Fact]
    public void An_edit_that_changes_nothing_isnt_something_to_undo()
    {
        var engine = NewEngine(Bill());

        engine.UpdateItem("bill", Change("priority", "2"));
        engine.UpdateItem("bill", Change("due", """{"date":"2026-08-03T16:30:00"}"""));
        engine.UpdateItem("bill", Change("deadline", """{"date":"2026-08-10"}"""));
        engine.UpdateItem("other", Change("priority", "1"));
        engine.UpdateItem("other", Change("due", "null"));

        Assert.False(engine.CanUndo);
    }

    [Fact]
    public void An_edit_made_again_unchanged_doesnt_win_over_undoing_the_first()
    {
        // The second changed nothing here, so it isn't undone, but it's still going to be sent.
        var engine = NewEngine(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));
        engine.UpdateItem("bill", Change("priority", "4"));

        Assert.True(engine.Undo());

        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.Equal(Sent("bill", "priority", "2"), Updates(engine)[^1]);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public void Blank_words_arent_sent()
    {
        var engine = NewEngine(Bill());

        Assert.False(engine.SetItemDueString("bill", "  ", recurring: false));

        Assert.Empty(engine.Outbox);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public void A_description_is_left_to_its_own_editor()
    {
        var engine = NewEngine(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));
        engine.UpdateItem("bill", Change("description", "\"Typed\""));

        Assert.True(engine.Undo());

        Assert.Equal("Typed", Item(engine, "bill").Description);
        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task An_edit_already_put_back_elsewhere_is_passed_over()
    {
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("other", Change("priority", "4"));
        engine.UpdateItem("bill", Change("priority", "4"));
        await Flush(engine, api);
        await Receive(engine, api, """{"id":"bill","content":"Pay the gas bill","priority":2}""");

        Assert.True(engine.Undo());

        Assert.Equal([Sent("other", "priority", "1")], Updates(engine));
    }

    [Fact]
    public void A_new_edit_ends_what_there_was_to_redo()
    {
        var engine = NewEngine(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));
        Assert.True(engine.Undo());

        engine.UpdateItem("other", Change("priority", "3"));

        Assert.False(engine.CanRedo);
    }

    // ---- Refused -------------------------------------------------------------------------------

    [Fact]
    public async Task Undoing_an_edit_doesnt_bring_back_an_earlier_one_that_was_refused()
    {
        var (engine, api) = WithApi(Bill(), attempts: 1);
        engine.UpdateItem("bill", Change("priority", "4"));
        engine.UpdateItem("bill", Change("priority", "3"));

        api.Next = sent => new SyncResponse
        {
            SyncToken = "s2",
            SyncStatus = new Dictionary<string, CommandResult>
            {
                [sent[0].Uuid] = new(false, "NO", "Refused", 400),
                [sent[1].Uuid] = new(true, null, null),
            },
            Changes = [ServerCopy("""{"id":"bill","content":"Pay the gas bill","priority":3}""")],
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, engine.FailedCount);

        Assert.True(engine.Undo());

        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task An_edit_refused_for_now_is_still_undone_when_the_same_change_landed_after_it()
    {
        // The second changed nothing here, so undo doesn't know of it, and when it lands the first
        // is given what it left. Dropping the first then puts back that, and changes nothing.
        var (engine, api) = WithApi(Bill());
        engine.UpdateItem("bill", Change("priority", "4"));
        engine.UpdateItem("bill", Change("priority", "4"));

        api.Next = sent => new SyncResponse
        {
            SyncToken = "s2",
            SyncStatus = new Dictionary<string, CommandResult>
            {
                [sent[0].Uuid] = new(false, "NO", "Refused", 400),
                [sent[1].Uuid] = new(true, null, null),
            },
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Undo());

        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.Equal([Sent("bill", "priority", "2")], Updates(engine));
    }

    // ---- Labels renamed or deleted since -------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_label_renamed_since_goes_back_under_its_new_name(bool elsewhere)
    {
        var (engine, api) = WithApi(Labelled());
        engine.SetItemLabels("bill", ["home"]);
        await Flush(engine, api);

        if (elsewhere)
        {
            api.Next = _ => new SyncResponse
            {
                SyncToken = "s3",
                Changes =
                [
                    new ResourceChange("labels", "l-errand", false, JsonNode.Parse("""{"id":"l-errand","name":"chores"}""")!.AsObject()),
                    ServerCopy("""{"id":"bill","content":"Pay the gas bill","labels":["home"]}"""),
                ],
            };
            await engine.SyncAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            engine.RenameLabel("l-errand", "chores");
            await Flush(engine, api);
        }

        Assert.True(engine.Undo());
        Assert.Equal(["home", "chores"], Item(engine, "bill").Labels);
        Assert.Equal([Sent("bill", "labels", """["home","chores"]""")], Updates(engine));
        await Flush(engine, api);

        Assert.True(engine.Redo());
        Assert.Equal(["home"], Item(engine, "bill").Labels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_label_deleted_since_isnt_put_back(bool elsewhere)
    {
        var (engine, api) = WithApi(Labelled());
        engine.UpdateItem("bill", Change("priority", "4"));
        engine.SetItemLabels("bill", ["home"]);
        await Flush(engine, api);

        if (elsewhere)
        {
            await Remove(engine, api, "l-errand", "labels");
        }
        else
        {
            engine.DeleteLabel("l-errand");
            await Flush(engine, api);
            Assert.False(engine.Undo());
        }

        // The press the labels were taken off in brings nothing back, so it's passed over.
        Assert.True(engine.Undo());

        Assert.Equal(["home"], Item(engine, "bill").Labels);
        Assert.Equal([Sent("bill", "priority", "2")], Updates(engine));
    }

    [Fact]
    public async Task A_label_whose_delete_was_taken_back_is_put_back()
    {
        var (engine, api) = WithApi(Labelled());
        engine.SetItemLabels("bill", ["home"]);
        await Flush(engine, api);
        engine.DeleteLabel("l-errand");
        Assert.True(engine.Undo());

        Assert.True(engine.Undo());

        Assert.Equal(["home", "errand"], Item(engine, "bill").Labels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_label_renamed_while_the_edit_waits_goes_back_under_its_new_name(bool restarted)
    {
        // Dropping the edit put back the labels it recorded, under the old name, and the write that
        // followed sent that name, which Todoist would make a label of.
        var store = Labelled();
        var engine = NewEngine(store);
        engine.SetItemLabels("bill", ["home"]);
        engine.RenameLabel("l-errand", "chores");

        if (restarted) engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.Equal(["home", "chores"], Item(engine, "bill").Labels);
        Assert.DoesNotContain(Updates(engine), args => args.Contains("errand", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_label_deleted_while_the_edit_waits_isnt_put_back_after_a_restart()
    {
        // Todoist says to try the edit again later, and takes the delete.
        var store = Labelled();
        var (first, api) = WithApi(store);
        first.SetItemLabels("bill", ["home"]);
        first.DeleteLabel("l-errand");
        api.Next = sent => new SyncResponse
        {
            SyncToken = "s2",
            SyncStatus = sent.ToDictionary(c => c.Uuid, c => c.Type == "item_update" ? new CommandResult(false, "BUSY", "Later", 503) : new CommandResult(true, null, null)),
        };
        await first.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal([Sent("bill", "labels", """["home"]""")], Updates(first));

        var engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.Equal(["home"], Item(engine, "bill").Labels);
        Assert.DoesNotContain(Updates(engine), args => args.Contains("errand", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_label_made_again_under_its_name_since_it_was_deleted_is_put_back()
    {
        var (engine, api) = WithApi(Labelled());
        engine.SetItemLabels("bill", ["home"]);
        await Flush(engine, api);
        engine.DeleteLabel("l-errand");
        await Flush(engine, api);
        engine.AddLabel("errand");

        // The delete was sent, so it can't be taken back, and the press is passed over.
        Assert.False(engine.Undo());
        Assert.True(engine.Undo());

        Assert.Equal(["home", "errand"], Item(engine, "bill").Labels);
    }

    [Fact]
    public async Task Labels_the_server_sends_while_the_edit_waits_go_back_under_their_new_names()
    {
        // Todoist says to try the edit again later, and sends the task as it has it.
        var (engine, api) = WithApi(Labelled());
        engine.SetItemLabels("bill", ["home"]);
        api.Next = sent => new SyncResponse
        {
            SyncToken = "s2",
            SyncStatus = sent.ToDictionary(c => c.Uuid, _ => new CommandResult(false, "BUSY", "Later", 503)),
            Changes = [ServerCopy("""{"id":"bill","content":"Pay the gas bill","project_id":"p","child_order":1,"priority":2,"labels":["errand","home"]}""")],
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        engine.RenameLabel("l-errand", "chores");

        Assert.True(engine.Undo());

        Assert.Equal(["chores", "home"], Item(engine, "bill").Labels);
        Assert.DoesNotContain(Updates(engine), args => args.Contains("errand", StringComparison.Ordinal));
    }

    // ---- A task made again ---------------------------------------------------------------------

    [Fact]
    public async Task An_edit_made_before_a_delete_is_undone_on_the_copy_the_undo_made()
    {
        var store = Bill();
        store.PutResource("items", "sub", """{"id":"sub","content":"Sub","project_id":"p","parent_id":"bill","child_order":1,"priority":1}""");
        var (engine, api) = WithApi(store);
        engine.UpdateItem("bill", Change("priority", "4"));
        engine.UpdateItem("sub", Change("content", "\"Renamed sub\""));
        engine.DeleteItem("bill");
        await Flush(engine, api);

        Assert.True(engine.Undo());
        var copy = engine.Snapshot().Items.Single(i => i.Content == "Pay the gas bill");
        Assert.NotEqual("bill", copy.Id);
        Assert.Equal(Priority.P1, copy.Priority);

        Assert.True(engine.Undo());
        Assert.Contains(engine.Snapshot().Items, i => i.Content == "Sub" && i.ParentId == copy.Id);

        Assert.True(engine.Undo());
        Assert.Equal(Priority.P3, Item(engine, copy.Id).Priority);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task An_edit_to_a_task_added_here_is_undone_under_the_name_the_server_gave_it()
    {
        var (engine, api) = WithApi(Bill());
        var added = engine.AddItem(new JsonObject { ["content"] = "New", ["project_id"] = "p" });
        engine.UpdateItem(added, Change("priority", "4"));
        api.Next = FakeApi.Naming(new Dictionary<string, string> { ["item_add"] = "real" });
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Undo());

        Assert.Equal([Sent("real", "priority", "1")], Updates(engine));
    }

    // ---- After a restart -----------------------------------------------------------------------

    [Fact]
    public void Edits_still_queued_can_be_undone_after_a_restart()
    {
        var store = Bill();
        var first = NewEngine(store);
        first.UpdateItem("bill", Change("priority", "4"));
        first.UpdateItem("repeat", Change("due", "null"));
        first.UpdateItem("bill", Change("description", "\"Typed\""));

        var engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.True(Item(engine, "repeat").IsRecurring);
        Assert.Equal("2026-08-03T07:00:00Z", Item(engine, "repeat").DueDate);

        Assert.True(engine.Undo());
        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.Equal([Sent("bill", "description", "\"Typed\"")], Updates(engine));
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public void A_repeat_moved_after_its_words_is_a_second_undo_after_a_restart()
    {
        var store = Bill();
        var first = NewEngine(store);
        first.SetItemDueString("bill", "every day", recurring: true);
        first.RescheduleItem("bill", new DateOnly(2026, 8, 5));

        var engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.Equal([Sent("bill", "due", """{"string":"every day"}""")], Updates(engine));
        Assert.True(engine.Undo());
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public void A_date_set_in_a_press_after_the_words_is_a_second_undo_after_a_restart()
    {
        // The date written here looks just like the one a repeat with a start is set with, so
        // after a restart it was taken for part of the repeat, and one Ctrl+Z took both.
        var store = Bill();
        var first = NewEngine(store);
        first.SetItemDueString("bill", "every day until 2026-11-20", recurring: true);
        first.UpdateItem("bill", new JsonObject { ["due"] = ItemFields.RepeatFrom("every day until 2026-11-20", new DateOnly(2026, 11, 10), null) });

        var engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.Equal([Sent("bill", "due", """{"string":"every day until 2026-11-20"}""")], Updates(engine));
        Assert.True(engine.Undo());
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public void Tasks_edited_together_are_still_one_undo_after_a_restart()
    {
        var store = Bill();
        var first = NewEngine(store);
        first.Together(() =>
        {
            first.UpdateItem("bill", Change("priority", "4"));
            first.UpdateItem("repeat", Change("priority", "4"));
        });
        first.UpdateItem("other", Change("priority", "4"));

        var engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.Equal(Priority.P4, Item(engine, "other").Priority);
        Assert.Equal(Priority.P1, Item(engine, "bill").Priority);

        Assert.True(engine.Undo());
        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.Equal(Priority.P4, Item(engine, "repeat").Priority);
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public void A_repeat_set_with_two_writes_is_still_one_undo_after_a_restart()
    {
        var store = Bill();
        SetRepeatWithStart(NewEngine(store));

        var engine = NewEngine(store);

        Assert.True(engine.Undo());
        Assert.Empty(engine.Outbox);
        Assert.Equal("2026-08-03T16:30:00", Item(engine, "bill").DueDate);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task Words_not_read_before_a_restart_still_go_back_as_words()
    {
        var store = Bill();
        var first = NewEngine(store);
        first.SetItemDueString("bill", "in three weeks", recurring: false);
        first.UpdateItem("bill", Change("due", """{"date":"2026-08-20"}"""));

        var (engine, api) = WithApi(store);
        await Flush(engine, api);
        Assert.True(engine.Undo());

        Assert.Equal([Sent("bill", "due", """{"string":"in three weeks"}""")], Updates(engine));
    }

    [Fact]
    public async Task An_undo_still_queued_isnt_itself_undone_after_a_restart()
    {
        var store = Bill();
        var (first, api) = WithApi(store);
        first.UpdateItem("bill", Change("priority", "4"));
        await Flush(first, api);
        Assert.True(first.Undo());

        var engine = NewEngine(store);

        Assert.False(engine.CanUndo);
        Assert.Equal(Priority.P3, Item(engine, "bill").Priority);
        Assert.Equal([Sent("bill", "priority", "2")], Updates(engine));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private readonly FixedClock _clock = new(new DateOnly(2026, 7, 31));

    /// <summary>Sets a repeat the way one with a start and an end is set: its words, then its first day.</summary>
    private static void SetRepeatWithStart(SyncEngine engine)
        => engine.Together(() =>
        {
            engine.SetItemDueString("bill", "every day until 2026-11-20", recurring: true);
            engine.UpdateItem("bill", new JsonObject { ["due"] = ItemFields.RepeatFrom("every day until 2026-11-20", new DateOnly(2026, 11, 10), null) });
        });

    private static JsonObject Change(string field, string value) => new() { [field] = JsonNode.Parse(value) };

    /// <summary>An <c>item_update</c>'s arguments as the outbox holds them.</summary>
    private static string Sent(string id, string field, string value)
    {
        var args = Change(field, value);
        args["id"] = id;
        return args.ToJsonString();
    }

    private static List<string> Updates(SyncEngine engine)
        => engine.Outbox.Where(c => c is { Type: "item_update", State: OutboxState.Pending }).Select(c => c.ArgsJson).ToList();

    private static string Raw(SyncEngine engine, string id) => engine.RawResource("items", id)!.ToJsonString();

    private static TaskItem Item(SyncEngine engine, string id) => engine.Snapshot().Items.Single(i => i.Id == id);

    private static ResourceChange ServerCopy(string json)
    {
        var item = JsonNode.Parse(json)!.AsObject();
        return new ResourceChange("items", item["id"]!.ToString(), false, item);
    }

    private static SyncResponse Taken(IReadOnlyList<Command> sent, params ResourceChange[] changes) => new()
    {
        SyncToken = "s2",
        SyncStatus = sent.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
        Changes = changes,
    };

    /// <summary>A sync that brings the server's copy of a task and says nothing about anything sent.</summary>
    private static Task Receive(SyncEngine engine, FakeApi api, string json)
    {
        api.Next = _ => new SyncResponse { SyncToken = "s3", Changes = [ServerCopy(json)] };
        return engine.SyncAsync(TestContext.Current.CancellationToken);
    }

    private static Task Remove(SyncEngine engine, FakeApi api, string id, string type = "items")
    {
        api.Next = _ => new SyncResponse { SyncToken = "s3", Changes = [new ResourceChange(type, id, true, new JsonObject { ["id"] = id })] };
        return engine.SyncAsync(TestContext.Current.CancellationToken);
    }

    private SyncEngine NewEngine(InMemorySnapshotStore store) => WithApi(store).Engine;

    private (SyncEngine Engine, FakeApi Api) WithApi(InMemorySnapshotStore store, int attempts = 5)
    {
        var api = new FakeApi { Response = new SyncResponse { SyncToken = "s1" } };
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" }, _clock, attempts);
        engine.Load();
        return (engine, api);
    }

    /// <summary><see cref="Bill"/>, with the two labels its task has held as the account's own.</summary>
    private static InMemorySnapshotStore Labelled()
    {
        var store = Bill();
        store.PutResource("labels", "l-home", """{"id":"l-home","name":"home"}""");
        store.PutResource("labels", "l-errand", """{"id":"l-errand","name":"errand"}""");
        return store;
    }

    /// <summary>
    /// A task with every field undo covers, as Todoist gives them, one that repeats in German at a
    /// fixed time in Berlin, and one with nothing set.
    /// </summary>
    private static InMemorySnapshotStore Bill()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p", """{"id":"p","name":"Home","child_order":1}""");
        store.PutResource("items", "bill", """{"id":"bill","content":"Pay the gas bill","project_id":"p","child_order":1,"priority":2,"due":{"date":"2026-08-03T16:30:00","string":"monday 16:30","lang":"en","is_recurring":false,"timezone":null},"deadline":{"date":"2026-08-10","lang":"en"},"labels":["home","errand"]}""");
        store.PutResource("items", "repeat", """{"id":"repeat","content":"Water the plants","project_id":"p","child_order":2,"priority":1,"due":{"date":"2026-08-03T07:00:00Z","string":"jeden Montag","lang":"de","is_recurring":true,"timezone":"Europe/Berlin"}}""");
        store.PutResource("items", "other", """{"id":"other","content":"Other","project_id":"p","child_order":3}""");
        return store;
    }
}
