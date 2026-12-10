using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Model;
using Termyn.Core.Platform;
using Termyn.Core.Sync;
using Termyn.TestSupport;

namespace Termyn.Core.Tests;

public class SyncEngineTests
{
    // ---- Reading -------------------------------------------------------------------------------

    [Fact]
    public async Task Reconcile_upserts_and_updates_sync_token()
    {
        var api = new FakeApi
        {
            Next = _ => Resp("s1", changes:
            [
                Ch("projects", "p1", """{"id":"p1","name":"Work"}"""),
                Ch("items", "i1", """{"id":"i1","content":"A","checked":false}"""),
            ]),
        };
        var engine = NewEngine(api);

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("s1", engine.SyncToken);
        Assert.Equal("A", engine.Snapshot().Items.Single().Content);
        Assert.Equal("Work", engine.Snapshot().Projects.Single().Name);
    }

    [Fact]
    public async Task Reconcile_removes_a_tombstoned_resource()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);

        api.Next = _ => Resp("s1", changes: [Ch("items", "i1", """{"id":"i1","content":"A"}""")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Single(engine.Snapshot().Items);

        api.Next = _ => Resp("s2", changes: [Json.Deleted("items", "i1")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Empty(engine.Snapshot().Items);
    }

    [Fact]
    public async Task A_response_without_a_sync_token_keeps_the_current_one()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        api.Next = _ => Resp("s1");
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        api.Next = _ => Resp(null);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("s1", engine.SyncToken);
    }

    [Fact]
    public void Load_skips_unparseable_rows_instead_of_failing()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "good", """{"id":"good","content":"A"}""");
        store.PutResource("items", "bad", "{ this is not json");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets());

        engine.Load();

        Assert.Equal("A", engine.Snapshot().Items.Single().Content);
    }

    // ---- Optimistic writes ---------------------------------------------------------------------

    [Fact]
    public void Optimistic_add_queues_a_command_and_shows_immediately()
    {
        var engine = NewEngine(new FakeApi());

        var temp = engine.AddItem(new JsonObject { ["content"] = "New" });

        Assert.Equal(1, engine.PendingCount);
        Assert.Equal("New", engine.Snapshot().Items.Single().Content);
        Assert.Equal("item_add", engine.Outbox.Single().Type);
        Assert.Equal(temp, engine.Outbox.Single().TempId);
    }

    [Fact]
    public void Add_does_not_send_a_caller_supplied_id()
    {
        var engine = NewEngine(new FakeApi());

        engine.AddItem(new JsonObject { ["content"] = "New", ["id"] = "spoofed" });

        Assert.DoesNotContain("id", Args(engine.Outbox.Single()).Select(kv => kv.Key));
    }

    [Fact]
    public void Complete_marks_checked_optimistically_and_queues_item_close()
    {
        var engine = SeededEngine();

        engine.CompleteItem("i1");

        Assert.True(engine.Snapshot().Items.Single().Completed);
        var cmd = engine.Outbox.Single();
        Assert.Equal("item_close", cmd.Type);
        Assert.Equal("i1", Args(cmd)["id"]!.ToString());
    }

    [Fact]
    public void Reopen_clears_the_check_and_queues_item_uncomplete()
    {
        // Finished before this session, so there's no close of its own here to take back and the
        // server has to be told.
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"A","checked":true}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.ReopenItem("i1");

        Assert.False(engine.Snapshot().Items.Single().Completed);
        Assert.Equal("item_uncomplete", engine.Outbox.Single().Type);
    }

    [Fact]
    public void Reopening_a_task_whose_close_has_not_gone_drops_the_close()
    {
        // Sending both would have the server tick it off and put it back, for nothing — and tell
        // anybody sharing the project that it was done.
        var engine = SeededEngine();
        engine.CompleteItem("i1");

        engine.ReopenItem("i1");

        Assert.False(engine.Snapshot().Items.Single().Completed);
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public void Delete_removes_the_item_optimistically_and_queues_item_delete()
    {
        var engine = SeededEngine();

        engine.DeleteItem("i1");

        Assert.Empty(engine.Snapshot().Items);
        var cmd = engine.Outbox.Single();
        Assert.Equal("item_delete", cmd.Type);
        Assert.Equal("i1", Args(cmd)["id"]!.ToString());
    }

    [Fact]
    public void Update_of_an_item_we_no_longer_hold_queues_nothing()
    {
        var engine = NewEngine(new FakeApi());

        Assert.False(engine.UpdateItem("ghost", new JsonObject { ["content"] = "B" }));

        // The task is already gone; the command could only fail until it poisoned.
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void Acting_on_an_unknown_id_offers_no_meaningless_undo()
    {
        var engine = NewEngine(new FakeApi());

        engine.DeleteItem("ghost");
        engine.CompleteItem("ghost");

        Assert.False(engine.CanUndo);
    }

    [Fact]
    public async Task Sync_without_a_stored_token_throws_before_calling_the_api()
    {
        var api = new FakeApi();
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), new FakeSecrets { Stored = null });

        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        Assert.Empty(api.LastCommands);

        // Not held as if Todoist had turned it away: the store answers null for a token file it
        // can't read just now, too, and the next sync should simply try again.
        Assert.False(engine.AwaitingToken);
    }

    // ---- Reorder -------------------------------------------------------------------------------

    [Fact]
    public void Reorder_renumbers_consecutively_in_the_new_order()
    {
        var engine = OrderedEngine();

        engine.ReorderItems(["b", "a"]);

        var cmd = engine.Outbox.Single();
        Assert.Equal("item_reorder", cmd.Type);
        var entries = Args(cmd)["items"]!.AsArray();
        Assert.Equal("b", entries[0]!["id"]!.ToString());
        Assert.Equal("1", entries[0]!["child_order"]!.ToString());
        Assert.Equal("a", entries[1]!["id"]!.ToString());
        Assert.Equal("2", entries[1]!["child_order"]!.ToString());
    }

    [Fact]
    public void Reorder_ignores_ids_it_no_longer_holds()
    {
        var engine = OrderedEngine();

        engine.ReorderItems(["b", "ghost", "a"]);

        var entries = Args(engine.Outbox.Single())["items"]!.AsArray();
        Assert.Equal(new[] { "b", "a" }, entries.Select(e => e!["id"]!.ToString()).ToArray());
        Assert.Equal(new[] { "1", "2" }, entries.Select(e => e!["child_order"]!.ToString()).ToArray());
    }

    [Fact]
    public void Reordering_nothing_queues_nothing()
    {
        var engine = OrderedEngine();

        engine.ReorderItems([]);
        engine.ReorderItems(["ghost"]);

        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void Moving_a_task_only_renumbers_its_own_siblings()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a1", """{"id":"a1","content":"A1","project_id":"pA","child_order":1}""");
        store.PutResource("items", "a2", """{"id":"a2","content":"A2","project_id":"pA","child_order":2}""");
        store.PutResource("items", "b1", """{"id":"b1","content":"B1","project_id":"pB","child_order":1}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.MoveItem("a2", -1);

        var entries = Args(engine.Outbox.Single())["items"]!.AsArray();
        Assert.Equal(new[] { "a2", "a1" }, entries.Select(e => e!["id"]!.ToString()).ToArray());

        // The other project is untouched.
        Assert.Equal(1, engine.Snapshot().Items.Single(i => i.Id == "b1").ChildOrder);
    }

    [Fact]
    public void Moving_a_subtask_leaves_its_parents_peers_alone()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "t1", """{"id":"t1","content":"T1","project_id":"p","child_order":1}""");
        store.PutResource("items", "t2", """{"id":"t2","content":"T2","project_id":"p","child_order":2}""");
        store.PutResource("items", "c1", """{"id":"c1","content":"C1","project_id":"p","parent_id":"t1","child_order":1}""");
        store.PutResource("items", "c2", """{"id":"c2","content":"C2","project_id":"p","parent_id":"t1","child_order":2}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        Assert.True(engine.MoveItem("c2", -1));

        var entries = Args(engine.Outbox.Single())["items"]!.AsArray();
        Assert.Equal(new[] { "c2", "c1" }, entries.Select(e => e!["id"]!.ToString()).ToArray());

        var items = engine.Snapshot().Items.ToDictionary(i => i.Id);
        Assert.Equal(1, items["t1"].ChildOrder);
        Assert.Equal(2, items["t2"].ChildOrder);
    }

    [Fact]
    public void Moving_steps_over_a_completed_sibling_that_is_not_on_screen()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "x", """{"id":"x","content":"X","project_id":"p","child_order":1}""");
        store.PutResource("items", "done", """{"id":"done","content":"Done","project_id":"p","checked":true,"child_order":2}""");
        store.PutResource("items", "y", """{"id":"y","content":"Y","project_id":"p","child_order":3}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        // One press should put Y above X, not swap it with the invisible completed task.
        Assert.True(engine.MoveItem("y", -1));

        var active = engine.Snapshot().Items.Where(i => !i.Completed).OrderBy(i => i.ChildOrder).Select(i => i.Id);
        Assert.Equal(new[] { "y", "x" }, active.ToArray());
    }

    [Fact]
    public void Only_the_tasks_whose_position_changed_are_sent()
    {
        var store = new InMemorySnapshotStore();
        for (var i = 1; i <= 6; i++)
            store.PutResource("items", $"i{i}", $$"""{"id":"i{{i}}","content":"T{{i}}","project_id":"p","child_order":{{i}}}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.MoveItem("i5", -1);

        // Swapping two adjacent tasks must not rewrite the whole project.
        var entries = Args(engine.Outbox.Single())["items"]!.AsArray();
        Assert.Equal(new[] { "i5", "i4" }, entries.Select(e => e!["id"]!.ToString()).ToArray());
    }

    [Fact]
    public void Reordering_the_same_id_twice_keeps_the_first_position()
    {
        var engine = OrderedEngine(); // a at 1, b at 2

        engine.ReorderItems(["b", "a", "b"]);

        // The repeat is ignored rather than pushing b to the end.
        var entries = Args(engine.Outbox.Single())["items"]!.AsArray();
        Assert.Equal(new[] { "b", "a" }, entries.Select(e => e!["id"]!.ToString()).ToArray());
        Assert.Equal(1, engine.Snapshot().Items.Single(i => i.Id == "b").ChildOrder);
        Assert.Equal(2, engine.Snapshot().Items.Single(i => i.Id == "a").ChildOrder);
    }

    [Fact]
    public void Reverting_a_reorder_restores_every_position()
    {
        var store = new InMemorySnapshotStore();
        for (var i = 1; i <= 3; i++)
            store.PutResource("items", $"i{i}", $$"""{"id":"i{{i}}","content":"T{{i}}","project_id":"p","child_order":{{i}}}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.MoveItem("i3", -2);
        engine.Revert(engine.Outbox.Single().Uuid);

        var orders = engine.Snapshot().Items.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => i.ChildOrder);
        Assert.Equal(new[] { 1, 2, 3 }, orders.ToArray());
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public async Task A_pending_reorder_defers_a_tombstone_for_one_of_its_tasks()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"A","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"B","project_id":"p","child_order":2}""");
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.MoveItem("b", -1);

        // The server deletes one of the tasks being reordered, before the reorder has flushed.
        api.Next = _ => Resp("s1", changes: [Json.Deleted("items", "b")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // Applying it now would leave the queued reorder pointing at a task that no longer exists.
        Assert.Contains(engine.Snapshot().Items, i => i.Id == "b");
    }

    [Fact]
    public void Moving_down_steps_over_a_completed_sibling()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "x", """{"id":"x","content":"X","project_id":"p","child_order":1}""");
        store.PutResource("items", "done", """{"id":"done","content":"Done","project_id":"p","checked":true,"child_order":2}""");
        store.PutResource("items", "y", """{"id":"y","content":"Y","project_id":"p","child_order":3}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        Assert.True(engine.MoveItem("x", 1));

        var active = engine.Snapshot().Items.Where(i => !i.Completed).OrderBy(i => i.ChildOrder).Select(i => i.Id);
        Assert.Equal(new[] { "y", "x" }, active.ToArray());
    }

    [Fact]
    public void A_task_with_only_completed_siblings_below_it_cannot_move_down()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "x", """{"id":"x","content":"X","project_id":"p","child_order":1}""");
        store.PutResource("items", "y", """{"id":"y","content":"Y","project_id":"p","child_order":2}""");
        store.PutResource("items", "d1", """{"id":"d1","content":"D1","project_id":"p","checked":true,"child_order":3}""");
        store.PutResource("items", "d2", """{"id":"d2","content":"D2","project_id":"p","checked":true,"child_order":4}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        Assert.False(engine.MoveItem("y", 1));
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void Reordering_into_the_order_they_are_already_in_queues_nothing()
    {
        var engine = OrderedEngine();

        engine.ReorderItems(["a", "b"]);

        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void Moving_past_either_end_does_nothing()
    {
        var engine = OrderedEngine();

        Assert.False(engine.MoveItem("a", -1));
        Assert.False(engine.MoveItem("b", 1));
        Assert.Equal(0, engine.PendingCount);
    }

    // ---- Undo ----------------------------------------------------------------------------------

    [Fact]
    public void Undo_of_an_unflushed_completion_restores_the_task()
    {
        var engine = SeededEngine();
        engine.CompleteItem("i1");
        Assert.True(engine.CanUndo);

        Assert.True(engine.Undo());

        Assert.False(engine.Snapshot().Items.Single().Completed);
        Assert.Equal(0, engine.PendingCount); // the queued command went with it
    }

    [Fact]
    public void Undo_of_an_unflushed_delete_restores_the_task()
    {
        var engine = SeededEngine();
        engine.DeleteItem("i1");

        Assert.True(engine.Undo());

        Assert.Equal("A", engine.Snapshot().Items.Single().Content);
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public async Task Undo_of_an_acked_completion_issues_the_opposite_command()
    {
        var api = new FakeApi();
        var engine = SeededEngine(api);
        engine.CompleteItem("i1");

        api.Next = cmds => Resp("s1", status: (cmds.Single().Uuid, true));
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, engine.PendingCount);

        Assert.True(engine.Undo());

        Assert.Equal("item_uncomplete", engine.Outbox.Single().Type);
        Assert.False(engine.Snapshot().Items.Single().Completed);
    }

    [Fact]
    public async Task Undo_of_an_acked_delete_recreates_the_task_without_server_owned_fields()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"A","priority":3,"user_id":"u1","added_at":"2026-01-01T00:00:00Z"}""");
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.DeleteItem("i1");
        api.Next = cmds => Resp("s1", status: (cmds.Single().Uuid, true));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Undo());

        var add = engine.Outbox.Single(c => c.Type == "item_add");
        var args = Args(add);
        Assert.Equal("A", args["content"]!.ToString());
        Assert.Equal("3", args["priority"]!.ToString());
        Assert.DoesNotContain("user_id", args.Select(kv => kv.Key));
        Assert.DoesNotContain("added_at", args.Select(kv => kv.Key));
        Assert.DoesNotContain("id", args.Select(kv => kv.Key));
    }

    [Fact]
    public async Task Undo_after_a_temp_id_is_promoted_targets_the_real_id()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "New" });
        engine.CompleteItem(temp);

        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
            TempIdMapping = new Dictionary<string, string> { [temp] = "real1" },
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Undo());

        var cmd = engine.Outbox.Single(c => c.Type == "item_uncomplete");
        Assert.Equal("real1", Args(cmd)["id"]!.ToString());
    }

    [Fact]
    public async Task Undo_will_not_drop_a_command_that_is_already_on_the_wire()
    {
        var gate = new TaskCompletionSource();
        var api = new FakeApi();
        var engine = SeededEngine(api);
        engine.CompleteItem("i1");

        // Hold the response open so the command is genuinely in flight while we undo.
        api.Next = cmds =>
        {
            gate.TrySetResult();
            Thread.Sleep(50);
            return Resp("s1", status: (cmds.Single().Uuid, true));
        };
        var syncing = Task.Run(() => engine.SyncAsync(), TestContext.Current.CancellationToken);
        await gate.Task;

        var undone = engine.Undo();
        await syncing;

        // Undo must compensate rather than silently dropping a command the server is applying.
        Assert.True(undone);
        Assert.Equal("item_uncomplete", engine.Outbox.Single().Type);
    }

    [Fact]
    public async Task Undo_skips_past_a_write_whose_task_has_since_been_deleted()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"One"}""");
        store.PutResource("items", "i2", """{"id":"i2","content":"Two"}""");
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.CompleteItem("i1");
        engine.CompleteItem("i2");
        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // Another device deletes i2, the most recent undo target.
        api.Next = _ => Resp("s2", changes: [Json.Deleted("items", "i2")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // Undo should fall through to i1 rather than reporting there is nothing to undo.
        Assert.True(engine.Undo());
        Assert.False(engine.Snapshot().Items.Single(i => i.Id == "i1").Completed);
    }

    [Fact]
    public async Task Undo_skips_a_delete_it_could_only_recreate_as_a_blank_task()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","priority":2}"""); // no content
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.DeleteItem("i1");
        api.Next = cmds => Resp("s1", status: (cmds.Single().Uuid, true));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.False(engine.Undo());
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void An_unflushed_delete_is_still_undoable_after_a_restart()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"A"}""");
        var first = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        first.Load();
        first.DeleteItem("i1");

        var reloaded = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        reloaded.Load();

        Assert.True(reloaded.CanUndo);
        Assert.True(reloaded.Undo());
        Assert.Equal("A", reloaded.Snapshot().Items.Single().Content);
    }

    [Fact]
    public void The_undo_history_is_bounded()
    {
        var store = new InMemorySnapshotStore();
        for (var i = 0; i < 110; i++)
            store.PutResource("items", $"i{i}", $$"""{"id":"i{{i}}","content":"T{{i}}"}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        for (var i = 0; i < 110; i++)
            engine.CompleteItem($"i{i}");

        var undone = 0;
        while (engine.Undo())
            undone++;

        Assert.Equal(100, undone);
        Assert.False(engine.CanUndo);
    }

    [Fact]
    public void Reverting_a_write_takes_it_out_of_the_undo_history()
    {
        var engine = SeededEngine();
        engine.CompleteItem("i1");

        engine.Revert(engine.Outbox.Single().Uuid);

        Assert.False(engine.CanUndo);
    }

    [Fact]
    public void Undo_reverses_in_reverse_order_and_then_reports_nothing_left()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"One"}""");
        store.PutResource("items", "i2", """{"id":"i2","content":"Two"}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.CompleteItem("i1");
        engine.DeleteItem("i2");

        Assert.True(engine.Undo());
        Assert.Contains(engine.Snapshot().Items, i => i.Id == "i2");
        Assert.True(engine.Snapshot().Items.Single(i => i.Id == "i1").Completed);

        Assert.True(engine.Undo());
        Assert.False(engine.Snapshot().Items.Single(i => i.Id == "i1").Completed);

        Assert.False(engine.CanUndo);
        Assert.False(engine.Undo());
    }

    [Fact]
    public async Task A_cascade_cancelled_write_leaves_nothing_to_undo()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "P" });
        engine.CompleteItem(temp);

        api.Next = cmds =>
        {
            var add = cmds.First(c => c.Type == "item_add");
            return Resp("s1", status: (add.Uuid, false));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.False(engine.CanUndo);
        Assert.Equal(0, engine.PendingCount);
    }

    // ---- Reconciling writes --------------------------------------------------------------------

    [Fact]
    public async Task Temp_id_mapping_promotes_the_object_and_clears_the_outbox()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "New" });

        api.Next = cmds =>
        {
            var add = cmds.Single();
            return Resp("s1",
                changes: [Ch("items", "real1", """{"id":"real1","content":"New","checked":false}""")],
                status: (add.Uuid, true),
                temp: (add.TempId!, "real1"));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, engine.PendingCount);
        Assert.Null(engine.RawResource("items", temp));
        Assert.Equal("real1", engine.Snapshot().Items.Single().Id);
    }

    [Fact]
    public async Task Temp_id_mapping_rewrites_a_queued_child_commands_parent_id()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        var parent = engine.AddItem(new JsonObject { ["content"] = "P" });
        engine.AddItem(new JsonObject { ["content"] = "C", ["parent_id"] = parent });

        api.Next = cmds =>
        {
            var parentAdd = cmds.First(c => c.Args["content"]!.ToString() == "P");
            return Resp("s1", status: (parentAdd.Uuid, true), temp: (parent, "realP"));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var child = engine.Outbox.Single(c => Args(c)["content"]?.ToString() == "C");
        Assert.Equal("realP", Args(child)["parent_id"]!.ToString());
        Assert.Equal("realP", engine.Snapshot().Items.Single(i => i.Content == "C").ParentId);
    }

    [Fact]
    public async Task An_acked_local_edit_yields_to_the_server_value()
    {
        var api = new FakeApi();
        var engine = SeededEngine(api);

        engine.UpdateItem("i1", new JsonObject { ["content"] = "LOCAL" });
        api.Next = cmds => Resp("s2",
            changes: [Ch("items", "i1", """{"id":"i1","content":"SERVER"}""")],
            status: (cmds.Single().Uuid, true));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("SERVER", engine.Snapshot().Items.Single().Content);
    }

    [Fact]
    public async Task An_incoming_change_does_not_clobber_an_unacked_local_edit()
    {
        var api = new FakeApi();
        var engine = SeededEngine(api);

        engine.UpdateItem("i1", new JsonObject { ["content"] = "LOCAL" });
        api.Next = _ => Resp("s2", changes: [Ch("items", "i1", """{"id":"i1","content":"SERVER"}""")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("LOCAL", engine.Snapshot().Items.Single().Content);
    }

    [Fact]
    public async Task A_write_aimed_at_an_item_we_never_held_does_not_shadow_the_server_copy()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);

        // Completing an id nothing is cached for still queues, with no prior state to protect.
        engine.CompleteItem("i1");

        api.Next = _ => Resp("s1", changes: [Ch("items", "i1", """{"id":"i1","content":"SERVER"}""")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // The token has advanced past this change, so dropping it would lose it permanently.
        Assert.Equal("SERVER", engine.Snapshot().Items.Single().Content);
    }

    [Fact]
    public async Task A_pending_reorder_does_not_swallow_a_sibling_edit_from_another_device()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"A","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"B","project_id":"p","child_order":2}""");
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        engine.MoveItem("b", -1); // queues a reorder naming both a and b

        // Another device renames A while our reorder is still queued.
        api.Next = _ => Resp("s1", changes: [Ch("items", "a", """{"id":"a","content":"RENAMED","project_id":"p","child_order":1}""")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // The reorder only owns the position, so the rename must land — the token moved past it.
        var a = engine.Snapshot().Items.Single(i => i.Id == "a");
        Assert.Equal("RENAMED", a.Content);
        Assert.Equal(2, a.ChildOrder); // and our optimistic position survives
    }

    [Fact]
    public async Task A_temp_id_inside_a_queued_reorder_is_remapped()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "b", """{"id":"b","content":"B","child_order":2}""");
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        var temp = engine.AddItem(new JsonObject { ["content"] = "New" });
        engine.MoveItem(temp, 1);

        api.Next = cmds =>
        {
            var add = cmds.First(c => c.Type == "item_add");
            return Resp("s1", status: (add.Uuid, true), temp: (temp, "real1"));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var reorder = engine.Outbox.Single(c => c.Type == "item_reorder");
        var ids = Args(reorder)["items"]!.AsArray().Select(e => e!["id"]!.ToString());
        Assert.Contains("real1", ids);
        Assert.DoesNotContain(temp, ids);
    }

    [Fact]
    public async Task A_cancelled_reorder_puts_its_other_tasks_back_where_they_were()
    {
        var api = new FakeApi();
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"A","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"B","project_id":"p","child_order":2}""");
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        var temp = engine.AddItem(new JsonObject { ["content"] = "New", ["project_id"] = "p" });
        engine.MoveItem(temp, 1); // renumbers a and b around the new task

        api.Next = cmds =>
        {
            var add = cmds.First(c => c.Type == "item_add");
            return Resp("s1", status: (add.Uuid, false));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // Failed rather than cancelled, keeping the new task until the failure is let go.
        Assert.Contains(engine.Snapshot().Items, i => i.Id == temp);
        engine.DismissRefusedAdds();

        // The reorder went with the failed create, so the server never hears about it: the local
        // positions must go back rather than silently diverging.
        var items = engine.Snapshot().Items.ToDictionary(i => i.Id);
        Assert.Equal(1, items["a"].ChildOrder);
        Assert.Equal(2, items["b"].ChildOrder);
        Assert.Equal(0, engine.PendingCount);

        // And the new task's position isn't put back with the others, which would bring it back.
        var reloaded = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        reloaded.Load();
        Assert.DoesNotContain(temp, items.Keys);
        Assert.DoesNotContain(reloaded.Snapshot().Items, i => i.Id == temp);
    }

    [Fact]
    public async Task A_failed_create_cancels_a_reorder_that_named_it()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "New" });
        engine.MoveItem(temp, 1);

        api.Next = cmds =>
        {
            var add = cmds.First(c => c.Type == "item_add");
            return Resp("s1", status: (add.Uuid, false));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // A reorder naming a task that was never created could only fail forever.
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public async Task A_cancelled_reorder_leaves_an_edit_made_since()
    {
        // The reorder goes with the refused add, and its other tasks get their places back. Only
        // their places: B was renamed after the reorder, and the rename is still on its way.
        var api = new FakeApi();
        var engine = new SyncEngine(api, TwoInProject(), new FakeSecrets { Stored = "tok" });
        engine.Load();

        var temp = engine.AddItem(new JsonObject { ["content"] = "New", ["project_id"] = "p", ["child_order"] = 3 });
        engine.MoveItem(temp, -1); // between a and b, so b moves down one
        engine.UpdateItem("b", new JsonObject { ["content"] = "B renamed" });

        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, c => c.Type == "item_add" ? new CommandResult(false, null, "err") : new CommandResult(true, null, null)),
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var b = engine.Snapshot().Items.Single(i => i.Id == "b");
        Assert.Equal("B renamed", b.Content);
        Assert.Equal(2, b.ChildOrder);
    }

    [Fact]
    public async Task A_refused_reorder_leaves_one_copy_of_a_task_the_server_has_named_since()
    {
        // Added offline and then moved up one. The server takes the add and names the task, and
        // refuses the reorder. Put back under the name it had here, there'd be two of it.
        var api = new FakeApi();
        var engine = new SyncEngine(api, TwoInProject(), new FakeSecrets { Stored = "tok" }, attemptCeiling: 1);
        engine.Load();

        var temp = engine.AddItem(new JsonObject { ["content"] = "New", ["project_id"] = "p", ["child_order"] = 3 });
        engine.MoveItem(temp, -1);

        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, c => c.Type == "item_reorder" ? new CommandResult(false, null, "err") : new CommandResult(true, null, null)),
            TempIdMapping = new Dictionary<string, string> { [temp] = "real1" },
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var added = Assert.Single(engine.Snapshot().Items, i => i.Content == "New");
        Assert.Equal("real1", added.Id);
        Assert.Equal(3, added.ChildOrder);
        Assert.Equal(2, engine.Snapshot().Items.Single(i => i.Id == "b").ChildOrder);
    }

    [Fact]
    public async Task A_refused_reorder_leaves_an_edit_made_since()
    {
        var api = new FakeApi();
        var engine = new SyncEngine(api, TwoInProject(), new FakeSecrets { Stored = "tok" }, attemptCeiling: 1);
        engine.Load();

        engine.MoveItem("b", -1);
        engine.UpdateItem("a", new JsonObject { ["content"] = "A renamed" });

        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, c => c.Type == "item_reorder" ? new CommandResult(false, null, "err") : new CommandResult(true, null, null)),
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var items = engine.Snapshot().Items.ToDictionary(i => i.Id);
        Assert.Equal("A renamed", items["a"].Content);
        Assert.Equal(1, items["a"].ChildOrder);
        Assert.Equal(2, items["b"].ChildOrder);
    }

    [Fact]
    public async Task A_withheld_tombstone_survives_a_restart()
    {
        var store = new InMemorySnapshotStore();
        var api = new FakeApi();
        var secrets = new FakeSecrets { Stored = "tok" };

        var first = new SyncEngine(api, store, secrets);
        api.Next = _ => Resp("s1", changes: [Ch("items", "i1", """{"id":"i1","content":"A"}""")]);
        await first.SyncAsync(TestContext.Current.CancellationToken);
        first.UpdateItem("i1", new JsonObject { ["content"] = "LOCAL" });
        api.Next = _ => Resp("s2", changes: [Json.Deleted("items", "i1")]);
        await first.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Single(first.Snapshot().Items);

        // Restart before the pending write resolved: the held deletion must still be waiting.
        var reloaded = new SyncEngine(api, store, secrets);
        reloaded.Load();
        api.Next = cmds => Resp("s3", status: (cmds.Single().Uuid, true));
        await reloaded.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Empty(reloaded.Snapshot().Items);
    }

    [Fact]
    public async Task A_tombstone_withheld_by_a_pending_write_is_applied_once_that_write_resolves()
    {
        var api = new FakeApi();
        var clock = new FixedClock(new DateOnly(2026, 7, 31));
        var engine = SeededEngine(api, clock);

        engine.UpdateItem("i1", new JsonObject { ["content"] = "LOCAL" });

        api.Next = _ => Resp("s2", changes: [Json.Deleted("items", "i1")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Single(engine.Snapshot().Items);

        // Unanswered, so the edit is left a while before it goes again.
        clock.Advance(TimeSpan.FromMinutes(1));
        api.Next = cmds => Resp("s3", status: (cmds.Single().Uuid, true));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Empty(engine.Snapshot().Items);
    }

    [Fact]
    public async Task Failed_create_cascades_through_a_whole_offline_subtree()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        var parent = engine.AddItem(new JsonObject { ["content"] = "P" });
        var child = engine.AddItem(new JsonObject { ["content"] = "C", ["parent_id"] = parent });
        engine.AddItem(new JsonObject { ["content"] = "G", ["parent_id"] = child });
        Assert.Equal(3, engine.PendingCount);

        api.Next = cmds =>
        {
            var parentAdd = cmds.First(c => c.Args["content"]!.ToString() == "P");
            return Resp("s1", status: (parentAdd.Uuid, false));
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        // Kept, all three, and failed with the parent rather than left to be refused one by one.
        Assert.Equal(3, engine.Snapshot().Items.Count);
        Assert.Equal(3, engine.FailedCount);
        engine.DismissRefusedAdds();

        Assert.Equal(0, engine.PendingCount);
        Assert.Empty(engine.Snapshot().Items);
    }

    [Fact]
    public async Task A_command_that_keeps_failing_reaches_the_poison_ceiling()
    {
        var api = new FakeApi();
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), new FakeSecrets(), attemptCeiling: 2);

        api.Next = _ => Resp("s1", changes: [Ch("items", "i1", """{"id":"i1","content":"A"}""")]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        engine.UpdateItem("i1", new JsonObject { ["content"] = "B" });
        var uuid = engine.Outbox.Single(c => c.Type == "item_update").Uuid;
        api.Next = _ => Resp("s2", status: (uuid, false));

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, engine.PendingCount);
        Assert.Equal(0, engine.FailedCount);

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(1, engine.FailedCount);
    }

    [Fact]
    public async Task A_command_the_server_never_reports_on_eventually_fails()
    {
        var api = new FakeApi { Next = _ => Resp("s1") };
        var clock = new FixedClock(new DateOnly(2026, 7, 31));
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), new FakeSecrets(), clock, attemptCeiling: 2);
        engine.AddItem(new JsonObject { ["content"] = "Orphan" });

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, engine.PendingCount);

        // Left a while before it's asked about again.
        clock.Advance(TimeSpan.FromMinutes(1));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(1, engine.FailedCount);
    }

    [Fact]
    public async Task Only_the_first_hundred_pending_commands_flush_per_sync()
    {
        var api = new FakeApi { Next = _ => Resp("s1") };
        var engine = NewEngine(api);
        for (var i = 0; i < 101; i++)
            engine.AddItem(new JsonObject { ["content"] = $"Task {i}" });

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(100, api.LastCommands.Count);
        Assert.Equal(101, engine.PendingCount);
    }

    [Fact]
    public async Task A_response_that_lands_after_the_cache_was_purged_is_discarded()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var api = new FakeApi
        {
            Next = _ =>
            {
                entered.TrySetResult();
                release.Task.Wait();
                return Resp("s1", changes: [Ch("items", "i1", """{"id":"i1","content":"Private"}""")]);
            },
        };
        var store = new InMemorySnapshotStore();
        store.PutResource(ResourceType.User, ResourceType.User, """{"id":"u1"}""");
        var secrets = new FakeSecrets { Stored = "tok" };
        var engine = new SyncEngine(api, store, secrets);
        engine.Load();

        var inFlight = Task.Run(() => engine.SyncAsync(), TestContext.Current.CancellationToken);
        await entered.Task;

        // Another account's token is taken while that response is still coming back, wiping the
        // cache.
        Assert.True(engine.AcceptToken("other", "u2"));

        release.SetResult();
        await inFlight;

        // The purged account's tasks must not come back with the late response.
        Assert.Empty(engine.Snapshot().Items);
        Assert.Empty(store.Load().Resources);
    }

    // ---- Fidelity and durability ---------------------------------------------------------------

    [Fact]
    public async Task Field_level_update_preserves_unknown_fields_and_sends_only_the_change()
    {
        var api = new FakeApi();
        var engine = NewEngine(api);
        api.Next = _ => Resp("s1", changes:
        [
            Ch("items", "i1", """{"id":"i1","content":"A","priority":1,"weird_field":"keep"}"""),
        ]);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        engine.UpdateItem("i1", new JsonObject { ["content"] = "B" });

        var obj = engine.RawResource("items", "i1")!;
        Assert.Equal("keep", obj["weird_field"]!.ToString());
        Assert.Equal("B", obj["content"]!.ToString());
        Assert.Equal("1", obj["priority"]!.ToString());

        var args = Args(engine.Outbox.Single(c => c.Type == "item_update"));
        Assert.Equal(new[] { "content", "id" }, args.Select(kv => kv.Key).OrderBy(k => k).ToArray());
    }

    [Fact]
    public void Optimistic_edit_survives_a_reload_from_the_store()
    {
        var store = new InMemorySnapshotStore();
        var first = new SyncEngine(new FakeApi(), store, new FakeSecrets());
        first.AddItem(new JsonObject { ["content"] = "Draft" });

        var reloaded = new SyncEngine(new FakeApi(), store, new FakeSecrets());
        reloaded.Load();

        Assert.Equal(1, reloaded.PendingCount);
        Assert.Equal("Draft", reloaded.Snapshot().Items.Single().Content);
    }

    [Fact]
    public void A_write_the_store_cannot_persist_leaves_no_trace_in_the_model()
    {
        var store = new FailingWriteStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"A","child_order":1}""");
        store.PutResource("items", "i2", """{"id":"i2","content":"B","child_order":2}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();

        Assert.Throws<IOException>(() => engine.UpdateItem("i1", new JsonObject { ["content"] = "LOCAL" }));
        Assert.Throws<IOException>(() => engine.AddItem(new JsonObject { ["content"] = "New" }));
        Assert.Throws<IOException>(() => engine.DeleteItem("i1"));
        Assert.Throws<IOException>(() => engine.MoveItem("i2", -1));

        // Nothing was shown that wasn't also durably queued.
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(new[] { "A", "B" }, engine.Snapshot().Items.OrderBy(i => i.ChildOrder).Select(i => i.Content).ToArray());
    }

    // ---- A rejected token ----------------------------------------------------------------------

    [Theory]
    [InlineData("""{"error_tag":"FORBIDDEN","http_code":403}""", true)]
    [InlineData("""{"error_tag":"AUTH_INSUFFICIENT_TOKEN_SCOPE","http_code":403}""", true)]
    [InlineData("", true)]
    [InlineData("""{"error_tag":"AUTH_INVALID_AUTHENTICATION_HEADER","http_code":403}""", false)]
    public async Task A_403_on_sync_forgets_the_token_only_when_Todoist_tags_it_as_the_token(string body, bool kept)
    {
        // Through the real client, so this checks what the engine does with the answer as it
        // arrives, not with an exception a fake chose.
        var api = new TodoistApiClient(new HttpClient(new ForbiddenHandler(body)));
        var (engine, _, secrets) = HeldAccount(api);
        engine.UpdateItem("i1", new JsonObject { ["content"] = "Edited offline" });

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(kept, ex is TodoistNetworkException { Status: 403 });
        Assert.Equal(kept ? "tok" : null, secrets.Stored);
        Assert.Equal(!kept, engine.AwaitingToken);
        Assert.Equal(1, engine.PendingCount);
    }

    /// <summary>Answers every request with a 403 carrying the given body.</summary>
    private sealed class ForbiddenHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    [Fact]
    public async Task A_rejected_token_is_cleared_and_the_account_held_with_what_it_was_sending()
    {
        var api = new FakeApi();
        var (engine, store, secrets) = HeldAccount(api);
        engine.UpdateItem("i1", new JsonObject { ["content"] = "Edited offline" });

        api.Throw = new TodoistAuthException("no");
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Null(secrets.Stored);
        Assert.True(engine.AwaitingToken);

        // The tasks, and the edit that was on its way, wait for the next token.
        Assert.Equal("Edited offline", engine.Snapshot().Items.Single().Content);
        Assert.NotEmpty(store.Load().Resources);
        Assert.Equal(1, engine.PendingCount);
        Assert.Single(store.Load().Outbox);
        Assert.False(engine.Outbox.Single().InFlight);
    }

    [Fact]
    public async Task Writes_are_refused_while_waiting_for_a_token_and_leave_no_trace()
    {
        var api = new FakeApi();
        var (engine, store, _) = HeldAccount(api);

        api.Throw = new TodoistAuthException("no");
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Throws<TodoistAuthException>(() => engine.UpdateItem("i1", new JsonObject { ["content"] = "Not kept" }));
        Assert.Throws<TodoistAuthException>(() => engine.AddItem(new JsonObject { ["content"] = "Not kept" }));
        Assert.Throws<TodoistAuthException>(() => engine.DeleteItem("i1"));

        Assert.Equal("Private", engine.Snapshot().Items.Single().Content);
        Assert.Equal(0, engine.PendingCount);
        Assert.Empty(store.Load().Outbox);
    }

    [Fact]
    public async Task Reopening_a_queued_close_is_refused_while_waiting_and_keeps_the_close()
    {
        // Taking back a close that hasn't been sent drops it from the queue without a write, so the
        // guard on writes doesn't see it.
        var api = new FakeApi();
        var (engine, store, _) = HeldAccount(api);
        engine.CompleteItem("i1");

        api.Throw = new TodoistAuthException("no");
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Throws<TodoistAuthException>(() => engine.ReopenItem("i1"));

        Assert.Equal("item_close", engine.Outbox.Single().Type);
        Assert.Single(store.Load().Outbox);
    }

    [Fact]
    public async Task Deleting_an_upload_turned_away_holds_the_account_the_way_a_sync_does()
    {
        var api = new FakeApi { TransferThrow = new TodoistAuthException("no") };
        var (engine, _, secrets) = HeldAccount(api);

        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.DeleteUploadAsync("https://files.todoist.test/notes.txt", TestContext.Current.CancellationToken));

        Assert.Null(secrets.Stored);
        Assert.True(engine.AwaitingToken);
    }

    [Fact]
    public async Task Undo_is_held_while_waiting_for_a_token()
    {
        // Undoing a change that hasn't been sent drops it from the queue, which is being held as
        // it is.
        var api = new FakeApi();
        var (engine, _, _) = HeldAccount(api);
        engine.DeleteItem("i1");
        Assert.True(engine.CanUndo);

        api.Throw = new TodoistAuthException("no");
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.False(engine.CanUndo);
        Assert.False(engine.Undo());
        Assert.Empty(engine.Snapshot().Items);
        Assert.Equal(1, engine.PendingCount);
    }

    [Fact]
    public void Starting_over_an_account_with_no_token_finds_it_waiting()
    {
        var held = new InMemorySnapshotStore();
        held.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var waiting = new SyncEngine(new FakeApi(), held, new FakeSecrets { Stored = null });
        waiting.Load();

        var firstRun = new SyncEngine(new FakeApi(), new InMemorySnapshotStore(), new FakeSecrets { Stored = null });
        firstRun.Load();

        var signedIn = new SyncEngine(new FakeApi(), held, new FakeSecrets { Stored = "tok" });
        signedIn.Load();

        Assert.True(waiting.AwaitingToken);
        Assert.False(firstRun.AwaitingToken);
        Assert.False(signedIn.AwaitingToken);
    }

    [Fact]
    public async Task A_token_out_of_reach_at_the_start_is_still_the_accounts_and_is_used_once_it_can_be_read()
    {
        // A locked Keychain, or one waiting on its access prompt, holds the token as surely as an
        // open one. Reading that as no token put the account on hold, read-only, behind a notice
        // that Todoist had turned the token away — which it hadn't.
        var held = new InMemorySnapshotStore();
        held.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var secrets = new FakeSecrets { Stored = "tok", Unreachable = true };
        var engine = new SyncEngine(new FakeApi(), held, secrets);
        engine.Load();

        Assert.False(engine.AwaitingToken);

        // Out of reach, a sync has nothing to send with — and stops there, without putting the
        // account on hold either, and says why so the window can wait rather than report it.
        var thrown = await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        Assert.True(thrown.Unreachable);
        Assert.Equal("The saved Todoist token can't be read just now. Try again in a moment.", thrown.Message);
        Assert.False(engine.AwaitingToken);

        secrets.Unreachable = false;
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.False(engine.AwaitingToken);
        Assert.Equal("tok", secrets.Stored);
    }

    [Fact]
    public async Task A_token_gone_mid_session_isnt_taken_for_one_out_of_reach()
    {
        // Deleted rather than held: nothing will hand it back, so it isn't one to wait for.
        var held = new InMemorySnapshotStore();
        held.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var secrets = new FakeSecrets { Stored = "tok" };
        var engine = new SyncEngine(new FakeApi(), held, secrets);
        engine.Load();

        secrets.Stored = null;

        var thrown = await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        Assert.False(thrown.Unreachable);
    }

    [Fact]
    public async Task A_token_rejected_while_its_file_cant_be_read_is_still_forgotten()
    {
        // Compared with the stored one first, so a rejection that lands after a new token's been
        // saved leaves it alone. One that can't be read just then is the one that was sent.
        var api = new FakeApi();
        var (engine, _, secrets) = HeldAccount(api);
        api.Next = _ =>
        {
            secrets.Unreachable = true;
            throw new TodoistAuthException("rejected");
        };

        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.True(engine.AwaitingToken);
        Assert.Null(secrets.Stored);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("keychain")]
    public async Task A_rejected_token_that_cant_be_deleted_still_puts_the_account_on_hold(string where)
    {
        // The delete threw, and the account carried on as if nothing had been rejected, with the
        // store's error said in place of the rejection. The Keychain's isn't an I/O error, so only
        // catching the file's left the Mac saying it.
        var api = new FakeApi { Throw = new TodoistAuthException("rejected") };
        var log = new RecordingLog();
        Exception refusal = where == "file"
            ? new IOException("held")
            : new InvalidOperationException("The Keychain didn't remove the token (InteractionNotAllowed).");
        var secrets = new FakeSecrets { Stored = "tok", ClearThrows = refusal };
        var held = new InMemorySnapshotStore();
        held.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var engine = new SyncEngine(api, held, secrets, log: log);
        engine.Load();

        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.True(engine.AwaitingToken);
        Assert.Contains("WARN The rejected token couldn't be deleted", log.All);
    }

    [Fact]
    public async Task The_same_accounts_token_goes_on_with_the_cache_and_sends_what_was_held()
    {
        var api = new FakeApi();
        var (engine, _, secrets) = HeldAccount(api);
        engine.UpdateItem("i1", new JsonObject { ["content"] = "Edited offline" });
        api.Throw = new TodoistAuthException("no");
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        api.Throw = null;

        var purged = 0;
        engine.Purged += () => purged++;

        Assert.True(engine.IsHeldFor("u1"));
        Assert.False(engine.AcceptToken("new", "u1"));

        Assert.Equal("new", secrets.Stored);
        Assert.False(engine.AwaitingToken);
        Assert.Equal(0, purged);
        Assert.Equal("Edited offline", engine.Snapshot().Items.Single().Content);

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal("item_update", api.LastCommands.Single().Type);
    }

    [Fact]
    public async Task Another_accounts_token_wipes_the_cache_before_it_is_stored()
    {
        var api = new FakeApi();
        var (engine, store, secrets) = HeldAccount(api);
        engine.UpdateItem("i1", new JsonObject { ["content"] = "Edited offline" });
        api.Throw = new TodoistAuthException("no");
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        var purged = 0;
        engine.Purged += () => purged++;

        Assert.False(engine.IsHeldFor("u2"));
        Assert.True(engine.AcceptToken("other", "u2"));

        Assert.Equal("other", secrets.Stored);
        Assert.False(engine.AwaitingToken);
        Assert.Empty(engine.Snapshot().Items);
        Assert.Equal(0, engine.PendingCount);
        Assert.Empty(store.Load().Resources);
        Assert.Empty(store.Load().Outbox);
        Assert.Equal(1, purged);
    }

    [Fact]
    public void A_cache_that_cannot_say_whose_it_is_is_not_carried_on_with()
    {
        // Tasks with no user resource could be anybody's, and a probe that couldn't say whose the
        // token is can't vouch for them either. Wiped is the safe way round.
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var anonymous = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = null });
        anonymous.Load();

        var (named, _, _) = HeldAccount(new FakeApi());

        Assert.False(anonymous.IsHeldFor("u1"));
        Assert.False(named.IsHeldFor(null));

        // Nothing held is nobody's, so any account can have it.
        Assert.True(new SyncEngine(new FakeApi(), new InMemorySnapshotStore(), new FakeSecrets()).IsHeldFor("u9"));
    }

    [Fact]
    public async Task A_switch_that_cannot_empty_the_cache_stores_no_token()
    {
        var store = new UnpurgeableStore();
        store.PutResource(ResourceType.User, ResourceType.User, """{"id":"u1"}""");
        store.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var secrets = new FakeSecrets { Stored = "tok" };
        var api = new FakeApi { Throw = new TodoistAuthException("no") };
        var engine = new SyncEngine(api, store, secrets);
        engine.Load();
        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Throws<IOException>(() => engine.AcceptToken("other", "u2"));

        // Still waiting over its own account, rather than signed in to another over it.
        Assert.Null(secrets.Stored);
        Assert.True(engine.AwaitingToken);
    }

    [Fact]
    public async Task An_upload_turned_away_holds_the_account_the_way_a_sync_does()
    {
        var api = new FakeApi { TransferThrow = new TodoistAuthException("no") };
        var (engine, _, secrets) = HeldAccount(api);

        await Assert.ThrowsAsync<TodoistAuthException>(
            () => engine.AddCommentWithFileAsync("i1", "See attached", new MemoryStream([1, 2, 3]), "notes.txt", TestContext.Current.CancellationToken));

        Assert.Null(secrets.Stored);
        Assert.True(engine.AwaitingToken);
        Assert.Single(engine.Snapshot().Items);
    }

    /// <summary>An engine signed in over account u1's cache, holding one task.</summary>
    private static (SyncEngine Engine, InMemorySnapshotStore Store, FakeSecrets Secrets) HeldAccount(ITodoistApi api)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource(ResourceType.User, ResourceType.User, """{"id":"u1"}""");
        store.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var secrets = new FakeSecrets { Stored = "tok" };
        var engine = new SyncEngine(api, store, secrets);
        engine.Load();
        return (engine, store, secrets);
    }

    // ---- Signing out ---------------------------------------------------------------------------

    [Fact]
    public void Signing_out_forgets_the_token_the_tasks_and_what_was_waiting_to_be_sent()
    {
        var secrets = new FakeSecrets { Stored = "tok" };
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
        var engine = new SyncEngine(new FakeApi(), store, secrets);
        engine.Load();
        engine.UpdateItem("i1", new JsonObject { ["content"] = "Still private" });

        var purged = 0;
        engine.Purged += () => purged++;

        engine.SignOut();

        Assert.Null(secrets.Stored);
        Assert.Empty(engine.Snapshot().Items);
        Assert.Equal(0, engine.PendingCount);
        Assert.Empty(store.Load().Resources);
        Assert.Empty(store.Load().Outbox);

        // Raised, so what the engine doesn't hold itself — the downloaded files, the history — goes
        // the same way.
        Assert.Equal(1, purged);
    }

    [Fact]
    public async Task A_sync_that_lands_after_signing_out_does_not_bring_the_account_back()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var api = new FakeApi
        {
            Next = _ =>
            {
                entered.TrySetResult();
                release.Task.Wait();
                return Resp("s1", changes: [Ch("items", "i1", """{"id":"i1","content":"Private"}""")]);
            },
        };
        var store = new InMemorySnapshotStore();
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" });

        var inFlight = Task.Run(() => engine.SyncAsync(), TestContext.Current.CancellationToken);
        await entered.Task;

        engine.SignOut();

        release.SetResult();
        await inFlight;

        Assert.Empty(engine.Snapshot().Items);
        Assert.Empty(store.Load().Resources);
    }

    [Fact]
    public async Task A_sync_rejected_after_signing_out_leaves_the_next_accounts_token_alone()
    {
        // Signing out waits only so long for a sync already on its way back. By the time one lands,
        // somebody else may have signed in — and a rejection of the old token is not a reason to
        // clear theirs.
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var api = new FakeApi
        {
            Next = _ =>
            {
                entered.TrySetResult();
                release.Task.Wait();
                throw new TodoistAuthException("rejected");
            },
        };
        var secrets = new FakeSecrets { Stored = "old" };
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), secrets);

        var inFlight = Task.Run(() => engine.SyncAsync(), TestContext.Current.CancellationToken);
        await entered.Task;

        engine.SignOut();
        secrets.SetToken("next");

        release.SetResult();
        await Assert.ThrowsAsync<TodoistAuthException>(() => inFlight);

        Assert.Equal("next", secrets.Stored);
    }

    [Fact]
    public async Task A_completed_fetch_rejected_after_signing_out_leaves_the_next_accounts_token_alone()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var api = new FakeApi
        {
            Completed = _ =>
            {
                entered.TrySetResult();
                release.Task.Wait();
                throw new TodoistAuthException("rejected");
            },
        };
        var secrets = new FakeSecrets { Stored = "old" };
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), secrets);

        var inFlight = Task.Run(() => engine.FetchCompletedAsync());
        await entered.Task;

        engine.SignOut();
        secrets.SetToken("next");

        release.SetResult();
        await Assert.ThrowsAsync<TodoistAuthException>(() => inFlight);

        Assert.Equal("next", secrets.Stored);
    }

    [Fact]
    public void A_sign_out_that_cannot_empty_the_cache_keeps_the_token()
    {
        // Signed out over a cache that's still there, the next account would be shown this one's
        // tasks. Still signed in, the cache is at least the account's own.
        var secrets = new FakeSecrets { Stored = "tok" };
        var engine = new SyncEngine(new FakeApi(), new UnpurgeableStore(), secrets);

        Assert.Throws<IOException>(engine.SignOut);

        Assert.Equal("tok", secrets.Stored);
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static SyncEngine NewEngine(FakeApi api)
        => new(api, new InMemorySnapshotStore(), new FakeSecrets { Stored = "tok" });

    /// <summary>An engine holding one cached item "i1" with content "A", and no pending commands.</summary>
    private static SyncEngine SeededEngine(FakeApi? api = null, IClock? clock = null)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"A","checked":false}""");
        var engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" }, clock);
        engine.Load();
        return engine;
    }

    /// <summary>An engine holding two same-project items "a" then "b".</summary>
    private static SyncEngine OrderedEngine()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"A","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"B","child_order":2}""");
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();
        return engine;
    }

    /// <summary>A store holding "a" then "b" in project "p".</summary>
    private static InMemorySnapshotStore TwoInProject()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "a", """{"id":"a","content":"A","project_id":"p","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"B","project_id":"p","child_order":2}""");
        return store;
    }

    private static JsonObject Args(OutboxCommand cmd) => (JsonObject)JsonNode.Parse(cmd.ArgsJson)!;

    private static ResourceChange Ch(string type, string id, string json) => Json.Change(type, id, json);

    private static SyncResponse Resp(
        string? token,
        IReadOnlyList<ResourceChange>? changes = null,
        (string Uuid, bool Ok)? status = null,
        (string Temp, string Real)? temp = null)
        => new()
        {
            SyncToken = token,
            Changes = changes ?? [],
            SyncStatus = status is { } s
                ? new Dictionary<string, CommandResult> { [s.Uuid] = new(s.Ok, null, s.Ok ? null : "err") }
                : new Dictionary<string, CommandResult>(),
            TempIdMapping = temp is { } t
                ? new Dictionary<string, string> { [t.Temp] = t.Real }
                : new Dictionary<string, string>(),
        };
}
