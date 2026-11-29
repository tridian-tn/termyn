using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.TestSupport;
using static Termyn.TestSupport.Flushing;

namespace Termyn.Core.Tests;

/// <summary>
/// Doing again what an undo took back, and the new write that puts an end to it.
/// </summary>
/// <remarks>
/// A redo is the thing undone, done again: the same tick or delete, made the same way, so it goes
/// on the undo stack again and Ctrl+Z takes it back once more.
/// </remarks>
public class RedoTests
{
    // ---- What comes back -----------------------------------------------------------------------

    [Fact]
    public void A_tick_taken_back_before_it_went_is_made_again()
    {
        var engine = NewEngine(Tasks("a"));
        engine.CompleteItem("a");
        Assert.True(engine.Undo());
        Assert.True(engine.CanRedo);

        Assert.True(engine.Redo());

        Assert.True(Items(engine)["a"].Completed);
        Assert.Equal(["a"], Asked(engine, "item_close"));
        Assert.False(engine.CanRedo);
        Assert.True(engine.CanUndo);
    }

    [Fact]
    public async Task A_tick_the_server_had_and_undo_reopened_is_made_again()
    {
        var (engine, api) = WithApi(Tasks("a"));
        engine.CompleteItem("a");
        await Flush(engine, api);
        Assert.True(engine.Undo());
        await Flush(engine, api);

        Assert.True(engine.CanRedo);
        Assert.True(engine.Redo());

        Assert.True(Items(engine)["a"].Completed);
        Assert.Equal(["a"], Asked(engine, "item_close"));
    }

    [Fact]
    public void A_delete_taken_back_before_it_went_is_made_again()
    {
        var engine = NewEngine(Tasks("a", "b"));
        engine.DeleteItem("a");
        Assert.True(engine.Undo());

        Assert.True(engine.Redo());

        Assert.Equal(["b"], Items(engine).Keys);
        Assert.Equal(["a"], Asked(engine, "item_delete"));
    }

    [Fact]
    public async Task A_task_made_again_by_undo_is_deleted_again_with_its_sub_tasks()
    {
        // Todoist can't undelete, so the undo made a copy. The copy is what goes, and the copies of
        // its sub-tasks go with it, as they went with the original.
        var store = Tasks("p1");
        store.PutResource("items", "c1", """{"id":"c1","content":"Sub","project_id":"p","parent_id":"p1","child_order":1}""");
        var (engine, api) = WithApi(store);
        engine.DeleteItem("p1");
        await Flush(engine, api);
        Assert.True(engine.Undo());
        Assert.Equal(2, engine.Snapshot().Items.Count);
        var copy = engine.Snapshot().Items.Single(i => i.ParentId is null).Id;

        Assert.True(engine.Redo());

        Assert.Empty(engine.Snapshot().Items);
        Assert.Equal([copy], Asked(engine, "item_delete"));
    }

    [Fact]
    public async Task A_copy_the_server_has_named_since_is_deleted_under_its_new_name()
    {
        var (engine, api) = WithApi(Tasks("a"));
        engine.DeleteItem("a");
        await Flush(engine, api);
        Assert.True(engine.Undo());
        var temp = engine.Outbox.Single(c => c.Type == "item_add").TempId!;

        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s3",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
            TempIdMapping = new Dictionary<string, string> { [temp] = "real" },
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Redo());

        Assert.Equal(["real"], Asked(engine, "item_delete"));
    }

    [Fact]
    public async Task A_copy_is_still_found_once_its_old_name_has_been_forgotten()
    {
        // The names the server gives are only remembered for so many at a time, so the redo has
        // to have been told the new one rather than look the old one up when it's pressed.
        var (engine, api) = WithApi(Tasks("a"));
        engine.DeleteItem("a");
        await Flush(engine, api);
        Assert.True(engine.Undo());
        var temp = engine.Outbox.Single(c => c.Type == "item_add").TempId!;

        api.Next = cmds => new SyncResponse
        {
            SyncToken = "s3",
            SyncStatus = cmds.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
            TempIdMapping = new Dictionary<string, string> { [temp] = "real" },
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        api.Next = _ => new SyncResponse
        {
            SyncToken = "s4",
            TempIdMapping = Enumerable.Range(0, 5000).ToDictionary(n => $"t-other{n}", n => $"other{n}"),
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Redo());
        Assert.Equal(["real"], Asked(engine, "item_delete"));
    }

    [Fact]
    public void Tasks_ticked_off_together_are_ticked_off_again_together()
    {
        var engine = NewEngine(Tasks("a", "b", "c"));
        engine.CompleteItems(["a", "b", "c"]);
        Assert.True(engine.Undo());

        Assert.True(engine.Redo());

        Assert.All(["a", "b", "c"], id => Assert.True(Items(engine)[id].Completed));
        Assert.Equal(["a", "b", "c"], Asked(engine, "item_close"));

        // And they're one thing done again, so one Ctrl+Z takes them back.
        Assert.True(engine.Undo());
        Assert.All(["a", "b", "c"], id => Assert.False(Items(engine)[id].Completed));
    }

    [Fact]
    public void Tasks_deleted_together_are_deleted_again_together()
    {
        var engine = NewEngine(Tasks("a", "b", "c"));
        engine.DeleteItems(["a", "b"]);
        Assert.True(engine.Undo());

        Assert.True(engine.Redo());

        Assert.Equal(["c"], Items(engine).Keys);
    }

    [Fact]
    public void Undo_and_redo_go_back_and_forth()
    {
        var engine = NewEngine(Tasks("a"));
        engine.CompleteItem("a");

        for (var i = 0; i < 3; i++)
        {
            Assert.True(engine.Undo());
            Assert.False(Items(engine)["a"].Completed);

            Assert.True(engine.Redo());
            Assert.True(Items(engine)["a"].Completed);
        }

        Assert.Single(Asked(engine, "item_close"));
    }

    [Fact]
    public void Two_undos_are_redone_most_recent_first()
    {
        var engine = NewEngine(Tasks("a", "b"));
        engine.CompleteItem("a");
        engine.CompleteItem("b");
        Assert.True(engine.Undo());
        Assert.True(engine.Undo());

        Assert.True(engine.Redo());

        Assert.True(Items(engine)["a"].Completed);
        Assert.False(Items(engine)["b"].Completed);

        Assert.True(engine.Redo());
        Assert.True(Items(engine)["b"].Completed);
        Assert.False(engine.Redo());
    }

    [Fact]
    public void A_project_delete_taken_back_before_it_went_is_made_again()
    {
        var engine = NewEngine(Tasks("a"));
        engine.DeleteProject("p");
        Assert.True(engine.Undo());
        Assert.Single(engine.Snapshot().Projects);

        Assert.True(engine.Redo());

        Assert.Empty(engine.Snapshot().Projects);
        Assert.Empty(engine.Snapshot().Items);
        Assert.Equal(["p"], Asked(engine, "project_delete"));
    }

    // ---- What puts an end to it ----------------------------------------------------------------

    [Fact]
    public void A_new_write_leaves_nothing_to_redo()
    {
        var engine = NewEngine(Tasks("a", "b"));
        engine.CompleteItem("a");
        Assert.True(engine.Undo());

        engine.UpdateItem("b", new JsonObject { ["content"] = "Renamed" });

        Assert.False(engine.CanRedo);
        Assert.False(engine.Redo());
        Assert.False(Items(engine)["a"].Completed);
    }

    [Fact]
    public void Reopening_a_task_whose_tick_hasnt_gone_leaves_nothing_to_redo()
    {
        // Taking that tick back drops the queued close rather than writing anything, so it never
        // passes where a write lets redo go. It's still something new the user has done.
        var engine = NewEngine(Tasks("a", "b"));
        engine.CompleteItem("a");
        engine.CompleteItem("b");
        Assert.True(engine.Undo());

        engine.ReopenItem("a");

        Assert.False(Items(engine)["a"].Completed);
        Assert.False(engine.CanRedo);
        Assert.False(engine.Redo());
        Assert.False(Items(engine)["b"].Completed);
    }

    [Fact]
    public async Task A_sync_in_between_leaves_redo_alone()
    {
        var (engine, api) = WithApi(Tasks("a"));
        engine.CompleteItem("a");
        Assert.True(engine.Undo());

        await Flush(engine, api);

        Assert.True(engine.CanRedo);
    }

    [Fact]
    public void Nothing_is_left_to_redo_after_a_restart()
    {
        var engine = NewEngine(Tasks("a"));
        engine.CompleteItem("a");
        Assert.True(engine.Undo());

        engine.Load();

        Assert.False(engine.CanRedo);
    }

    [Fact]
    public async Task Nothing_is_redone_while_the_token_is_turned_away()
    {
        var secrets = new FakeSecrets { Stored = "tok" };
        var api = new FakeApi { Response = new SyncResponse { SyncToken = "s1" }, CompletedThrow = new TodoistAuthException("rejected") };
        var engine = new SyncEngine(api, Tasks("a"), secrets, new FixedClock(new DateOnly(2026, 7, 31)));
        engine.Load();
        engine.CompleteItem("a");
        Assert.True(engine.Undo());

        await Assert.ThrowsAsync<TodoistAuthException>(() => engine.FetchCompletedAsync(TestContext.Current.CancellationToken));

        Assert.True(engine.AwaitingToken);
        Assert.False(engine.CanRedo);
        Assert.False(engine.Redo());
    }

    [Fact]
    public async Task A_task_deleted_elsewhere_since_is_passed_over_for_the_undo_before_it()
    {
        // Gone from the account, so there's nothing to tick off. The redo goes on to the press
        // before rather than reporting nothing to redo with one still there.
        var (engine, api) = WithApi(Tasks("a", "b"));
        engine.CompleteItem("a");
        engine.CompleteItem("b");
        await Flush(engine, api);
        Assert.True(engine.Undo());
        Assert.True(engine.Undo());
        await Flush(engine, api);

        api.Next = _ => new SyncResponse
        {
            SyncToken = "s3",
            Changes = [new ResourceChange("items", "a", true, new JsonObject { ["id"] = "a" })],
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.Redo());

        Assert.True(Items(engine)["b"].Completed);
        Assert.Equal(["b"], Asked(engine, "item_close"));
        Assert.False(engine.CanRedo);
    }

    [Fact]
    public void Nothing_to_redo_before_any_undo()
    {
        var engine = NewEngine(Tasks("a"));
        engine.CompleteItem("a");

        Assert.False(engine.CanRedo);
        Assert.False(engine.Redo());
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>The ids the outbox names in commands of one kind, in the order it'll send them.</summary>
    private static List<string> Asked(SyncEngine engine, string type)
        => engine.Outbox
            .Where(c => c.Type == type)
            .Select(c => JsonNode.Parse(c.ArgsJson)!["id"]!.ToString())
            .ToList();

    private static Dictionary<string, TaskItem> Items(SyncEngine engine)
        => engine.Snapshot().Items.ToDictionary(i => i.Id);

    private static SyncEngine NewEngine(InMemorySnapshotStore store) => WithApi(store).Engine;

    private static (SyncEngine Engine, FakeApi Api) WithApi(InMemorySnapshotStore store)
    {
        var api = new FakeApi { Response = new SyncResponse { SyncToken = "s1" } };
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" }, new FixedClock(new DateOnly(2026, 7, 31)));
        engine.Load();
        return (engine, api);
    }

    /// <summary>One project holding a top-level task for each id, called "Task" and the id.</summary>
    private static InMemorySnapshotStore Tasks(params string[] ids)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p", """{"id":"p","name":"Work","child_order":1}""");

        for (var i = 0; i < ids.Length; i++)
        {
            store.PutResource("items", ids[i], new JsonObject
            {
                ["id"] = ids[i],
                ["content"] = $"Task {ids[i]}",
                ["project_id"] = "p",
                ["child_order"] = i + 1,
            }.ToJsonString());
        }

        return store;
    }
}
