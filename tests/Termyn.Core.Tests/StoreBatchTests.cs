using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Logging;
using Termyn.Core.Sync;
using Termyn.TestSupport;
using static Termyn.TestSupport.Flushing;

namespace Termyn.Core.Tests;

/// <summary>
/// Several writes made as one: one commit to the store, and when the store gives out partway,
/// nothing of them left in memory or on disk.
/// </summary>
public class StoreBatchTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    // ---- One commit ----------------------------------------------------------------------------

    [Fact]
    public void Tasks_deleted_together_are_saved_in_one_commit()
    {
        // Each commit waits on the disk, and one for each task made a batch of five hundred take
        // 0.4 seconds.
        var inner = Account();
        var store = new FillingStore(inner);
        var engine = NewEngine(store);

        engine.DeleteItems(["a", "b", "c"]);

        Assert.Equal(1, store.Commits);
        Assert.Equal(3, inner.Load().Outbox.Count(c => c.Type == "item_delete"));
    }

    [Fact]
    public void Tasks_ticked_off_together_are_saved_in_one_commit()
    {
        var store = new FillingStore(Account());
        var engine = NewEngine(store);

        engine.CompleteItems(["a", "b"]);

        Assert.Equal(1, store.Commits);
    }

    [Fact]
    public void Tasks_put_back_together_are_saved_in_one_commit()
    {
        var store = new FillingStore(Account());
        var engine = NewEngine(store);
        engine.CompleteItems(["a", "b"]);

        engine.ReopenItems(["a", "b"]);

        Assert.Equal(2, store.Commits);
    }

    [Fact]
    public void An_undo_of_tasks_deleted_together_is_saved_in_one_commit()
    {
        var store = new FillingStore(Account());
        var engine = NewEngine(store);
        engine.DeleteItems(["a", "b", "c"]);

        Assert.True(engine.Undo());

        Assert.Equal(2, store.Commits);
    }

    [Fact]
    public async Task A_round_of_sending_is_saved_in_one_commit_and_its_new_ids_in_another()
    {
        // Every write that landed was deleted from the queue in a commit of its own, and every one
        // refused was saved in another. On disk that was most of what a round cost, with the
        // window locked.
        var inner = Account();
        var store = new FillingStore(inner);
        var api = new FakeApi();
        var engine = NewEngine(store, api);
        foreach (var id in new[] { "a", "b", "c" })
        {
            engine.UpdateItem(id, new JsonObject { ["content"] = id.ToUpperInvariant() });
        }

        // A task made here too. The server naming it is committed on its own, ahead of the rest.
        var temp = engine.AddItem(new JsonObject { ["content"] = "E", ["project_id"] = "p1" });
        var refused = engine.Outbox[2].Uuid;
        api.Next = sent => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = sent.ToDictionary(
                c => c.Uuid,
                c => c.Uuid == refused ? new CommandResult(false, "BUSY", "Later", 503) : new CommandResult(true, null, null)),
            Changes = [Json.Change("items", "d", """{"id":"d","content":"D2","project_id":"p1","child_order":4}""")],
            TempIdMapping = new Dictionary<string, string> { [temp] = "e" },
        };
        var commits = store.Commits;
        var loose = store.LooseWrites;

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(commits + 2, store.Commits);
        Assert.Equal(loose, store.LooseWrites);

        var saved = inner.Load();
        Assert.Equal([refused], saved.Outbox.Select(c => c.Uuid));
        Assert.Equal(1, saved.Outbox.Single().Attempts);
        Assert.Equal("s1", saved.SyncToken);
        Assert.Contains(saved.Resources, r => r.Type == "items" && r.Id == "e");
        Assert.DoesNotContain(saved.Resources, r => r.Id == temp);
    }

    // ---- A store that gives out ----------------------------------------------------------------

    [Fact]
    public async Task A_round_the_store_gives_out_partway_through_still_saves_what_was_settled_before()
    {
        // The writes settled before it are gone from the queue in memory, so they have to go from
        // the store as well. Thrown away with the rest of the round's commit, they'd be sent
        // again after a restart.
        var inner = Account();
        var store = new FillingStore(inner);
        var api = new FakeApi
        {
            Next = sent => new SyncResponse
            {
                SyncToken = "s1",
                SyncStatus = sent.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
            },
        };
        var engine = NewEngine(store, api);
        engine.UpdateItem("a", new JsonObject { ["content"] = "A" });
        engine.UpdateItem("b", new JsonObject { ["content"] = "B" });
        var second = engine.Outbox[1].Uuid;
        store.WritesLeft = 1;

        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal([second], inner.Load().Outbox.Select(c => c.Uuid));
    }

    [Fact]
    public async Task A_round_the_store_loses_is_asked_for_again_next_round()
    {
        // The server's changes went into memory with the token moved past them. Had the next round
        // been saved with a newer token, they'd never have reached the store at all.
        var inner = Account();
        var store = new FillingStore(inner);
        var log = new RecordingLog();
        var api = new FakeApi { Response = Landing([], Json.Change("items", "d", """{"id":"d","content":"D2","project_id":"p1","child_order":4}""")) };
        var engine = NewEngine(store, api, log);
        var before = engine.SyncToken;
        store.CommitsLeft = 0;

        var thrown = await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal("commit failed", thrown.Message);
        Assert.Equal(before, engine.SyncToken);
        Assert.Equal(before, inner.Load().SyncToken);
        Assert.Contains("couldn't be saved", log.All);
    }

    [Fact]
    public async Task A_round_whose_changes_the_store_refuses_is_asked_for_again_next_round()
    {
        // The token had moved on in memory before the store refused it, and the commit of what had
        // gone before still went through. A later round would have saved a newer one past them.
        var store = new FillingStore(Account());
        var api = new FakeApi { Response = Landing([], Json.Change("items", "d", """{"id":"d","content":"D2","project_id":"p1","child_order":4}""")) };
        var engine = NewEngine(store, api);
        var before = engine.SyncToken;
        store.SyncSaveFails = true;

        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(before, engine.SyncToken);
    }

    [Fact]
    public async Task A_deletion_the_store_refuses_is_taken_again_next_round()
    {
        // Gone from memory but not from the store, the task wasn't taken out when the deletion came
        // again, since memory had nothing left to take. After a restart it was back.
        var inner = Account();
        var store = new FillingStore(inner);
        var api = new FakeApi { Response = Landing([], new ResourceChange("items", "d", true, Json.Object("""{"id":"d"}"""))) };
        var engine = NewEngine(store, api);
        store.SyncSaveFails = true;
        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        Assert.Contains("d", Held(engine));
        store.SyncSaveFails = false;

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain("d", Held(engine));
        Assert.DoesNotContain(inner.Load().Resources, r => r.Type == "items" && r.Id == "d");
    }

    [Fact]
    public async Task A_round_the_store_loses_is_read_back_as_the_store_has_it()
    {
        // Memory went on with the real id while the store kept the temporary one, and the next
        // round would have saved a newer token over it. Read back, the two agree, and the create
        // is queued again as it would be after a restart.
        var store = new FillingStore(Account());
        var api = new FakeApi();
        var engine = NewEngine(store, api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "E", ["project_id"] = "p1" });
        api.Next = sent => Named(sent, temp, "e");
        store.CommitsLeft = 0;

        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Contains(engine.Snapshot().Items, i => i.Id == temp);
        Assert.DoesNotContain(engine.Snapshot().Items, i => i.Id == "e");
        Assert.Equal(["item_add"], engine.Outbox.Select(c => c.Type));
    }

    [Fact]
    public async Task A_store_that_couldnt_be_read_back_is_read_before_the_next_round_goes()
    {
        // Left as it was, memory had dropped a write that landed in a round the store didn't keep,
        // so it would never be sent again until a restart.
        var store = new FillingStore(Account());
        var log = new RecordingLog();
        var api = new FakeApi { Next = sent => Landing(sent) };
        var engine = NewEngine(store, api, log);
        engine.UpdateItem("a", new JsonObject { ["content"] = "A" });
        var landed = engine.Outbox[0].Uuid;
        store.CommitsLeft = 0;
        store.LoadFails = true;
        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        Assert.Contains("couldn't be read back", log.All);
        store.CommitsLeft = int.MaxValue;
        store.LoadFails = false;

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Contains(api.LastCommands, c => c.Uuid == landed);
    }

    [Fact]
    public async Task A_round_goes_no_further_while_the_store_still_cant_be_read_back()
    {
        // What it would send is memory the store doesn't agree with.
        var store = new FillingStore(Account());
        var api = new FakeApi { Next = sent => Landing(sent) };
        var engine = NewEngine(store, api);
        engine.UpdateItem("a", new JsonObject { ["content"] = "A" });
        store.CommitsLeft = 0;
        store.LoadFails = true;
        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        store.CommitsLeft = int.MaxValue;
        engine.UpdateItem("b", new JsonObject { ["content"] = "B" });
        var since = engine.Outbox.Single(c => ParseId(c) == "b").Uuid;

        var thrown = await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal("unreadable", thrown.Message);
        Assert.DoesNotContain(api.LastCommands, c => c.Uuid == since);
    }

    [Fact]
    public async Task A_response_on_its_way_is_thrown_away_when_the_store_couldnt_be_read_back()
    {
        // It was sent for writes memory has since lost track of, and settling it would save its
        // sync token over changes the store never got.
        var inner = Account();
        var store = new FillingStore(inner);
        var api = new FakeApi();
        var engine = NewEngine(store, api);
        engine.UpdateItem("a", new JsonObject { ["content"] = "A" });
        var rounds = 0;
        api.Next = sent =>
        {
            if (rounds++ > 0)
                return Landing(sent);

            // Another round goes while this one's on its way, and the store loses it and can't be
            // read back.
            store.CommitsLeft = 0;
            store.LoadFails = true;
            Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken)).GetAwaiter().GetResult();
            store.CommitsLeft = int.MaxValue;
            return new SyncResponse { SyncToken = "s2", SyncStatus = Landing(sent).SyncStatus };
        };

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.NotEqual("s2", engine.SyncToken);
        Assert.NotEqual("s2", inner.Load().SyncToken);
    }

    [Fact]
    public async Task A_task_whose_new_id_the_store_lost_takes_edits_under_its_temporary_one()
    {
        // The alias the round left would have sent the edit to an id nothing holds, and it'd be
        // dropped.
        var store = new FillingStore(Account());
        var api = new FakeApi();
        var engine = NewEngine(store, api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "E", ["project_id"] = "p1" });
        api.Next = sent => Named(sent, temp, "e");
        store.CommitsLeft = 0;
        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));
        store.CommitsLeft = int.MaxValue;

        engine.UpdateItem(temp, new JsonObject { ["content"] = "F" });

        Assert.Equal(temp, engine.Resolve(temp));
        Assert.Equal("F", engine.Snapshot().Items.Single(i => i.Id == temp).Content);
    }

    [Fact]
    public async Task A_round_whose_commit_fails_after_a_write_did_passes_on_the_write_failing()
    {
        // The commit most likely fails for the same reason, and its error would hide what happened.
        var inner = Account();
        var store = new FillingStore(inner);
        var log = new RecordingLog();
        var api = new FakeApi { Next = sent => Landing(sent) };
        var engine = NewEngine(store, api, log);
        engine.UpdateItem("a", new JsonObject { ["content"] = "A" });
        engine.UpdateItem("b", new JsonObject { ["content"] = "B" });
        var before = engine.SyncToken;
        store.WritesLeft = 1;
        store.CommitsLeft = 0;

        var thrown = await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal("disk full", thrown.Message);
        Assert.Equal(before, engine.SyncToken);
        Assert.Contains("couldn't be saved", log.All);
    }

    [Fact]
    public async Task A_task_made_here_keeps_its_real_id_on_disk_when_the_rest_of_its_round_is_lost()
    {
        // Sent again after a restart, the create isn't made twice, and nothing says the server names
        // it a second time. Left under its temporary id, it would sit beside the server's copy.
        var inner = Account();
        var store = new FillingStore(inner);
        var api = new FakeApi();
        var engine = NewEngine(store, api);
        var temp = engine.AddItem(new JsonObject { ["content"] = "E", ["project_id"] = "p1" });
        api.Next = sent => new SyncResponse
        {
            SyncToken = "s1",
            SyncStatus = sent.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
            TempIdMapping = new Dictionary<string, string> { [temp] = "e" },
        };
        store.CommitsLeft = 1;

        await Assert.ThrowsAsync<IOException>(() => engine.SyncAsync(TestContext.Current.CancellationToken));

        var saved = inner.Load();
        Assert.Contains(saved.Resources, r => r.Type == "items" && r.Id == "e");
        Assert.DoesNotContain(saved.Resources, r => r.Id == temp);
    }

    [Fact]
    public void A_batch_the_store_gives_out_partway_through_leaves_nothing_changed()
    {
        // A single write the store refuses changes nothing, since it's refused before anything
        // does. Left ahead of the store, the window showed a batch as done that a restart lost.
        var inner = Account();
        var store = new FillingStore(inner) { WritesLeft = 2 };
        var engine = NewEngine(store);

        Assert.Throws<IOException>(() => engine.DeleteItems(["a", "b", "c"]));

        Assert.Equal(["a", "b", "c", "d"], Held(engine));
        Assert.Empty(engine.Outbox);
        Assert.False(engine.CanUndo);

        var saved = inner.Load();
        Assert.Empty(saved.Outbox);
        Assert.Equal(4, saved.Resources.Count(r => r.Type == "items"));
    }

    [Fact]
    public void An_undo_the_store_gives_out_partway_through_leaves_the_batch_to_undo_again()
    {
        var inner = Account();
        var store = new FillingStore(inner);
        var engine = NewEngine(store);
        engine.DeleteItems(["a", "b", "c"]);
        store.WritesLeft = 1;

        Assert.Throws<IOException>(() => engine.Undo());

        Assert.Equal(["d"], Held(engine));
        Assert.Equal(3, engine.Outbox.Count);
        Assert.Equal(3, inner.Load().Outbox.Count);

        // Still one press for the lot, once there's room.
        store.WritesLeft = int.MaxValue;
        Assert.True(engine.Undo());
        Assert.Equal(["a", "b", "c", "d"], Held(engine));
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public async Task An_undo_of_tasks_already_sent_the_store_gives_out_on_brings_them_all_back_next_time()
    {
        // Once the deletes have gone there's nothing queued to drop, so the tasks come back only
        // from what the undo remembered of them. That has to survive the undo that didn't happen.
        var api = new FakeApi { Response = new SyncResponse { SyncToken = "s1" } };
        var store = new FillingStore(Account());
        var engine = NewEngine(store, api);
        engine.DeleteItems(["a", "b", "c"]);
        await Flush(engine, api);
        store.WritesLeft = 1;

        Assert.Throws<IOException>(() => engine.Undo());
        Assert.Equal(["d"], Held(engine));

        store.WritesLeft = int.MaxValue;
        Assert.True(engine.Undo());
        Assert.Equal(["a", "b", "c", "d"], engine.Snapshot().Items.Select(i => i.Content).Order());
    }

    [Fact]
    public async Task A_batch_the_store_gives_out_on_keeps_the_completed_tasks_fetched_from_the_archive()
    {
        // Deleting one of them takes it out of what was fetched. That has to come back with the
        // rest when the batch doesn't happen.
        var api = new FakeApi
        {
            Completed = _ => new CompletedPage(
                [Json.Change("items", "done", """{"id":"done","content":"Done","project_id":"p1","checked":true}""")],
                null),
        };
        var store = new FillingStore(Account()) { WritesLeft = 1 };
        var engine = NewEngine(store, api);
        await engine.FetchCompletedAsync(TestContext.Current.CancellationToken);

        Assert.Throws<IOException>(() => engine.DeleteItems(["done", "a"]));

        Assert.Contains(engine.Snapshot().CompletedItems, i => i.Id == "done");
    }

    [Fact]
    public void A_batch_the_store_gives_out_on_puts_back_what_it_changed_in_writes_still_queued()
    {
        // Letting an edit go hands what it found to the next edit of the same field, which changes
        // a command that's already queued. Kept after the batch was taken back, the second edit
        // thought the first had never been made, and letting it go put back the wrong text.
        var store = new FillingStore(Account());
        var engine = NewEngine(store);
        engine.UpdateItem("a", new JsonObject { ["content"] = "B" });
        engine.UpdateItem("a", new JsonObject { ["content"] = "C" });
        var first = engine.Outbox[0].Uuid;
        var second = engine.Outbox[1].Uuid;
        store.WritesLeft = 1;

        Assert.Throws<IOException>(() => engine.Together(() =>
        {
            engine.Revert(first);
            engine.DeleteItem("d");
        }));

        store.WritesLeft = int.MaxValue;
        engine.Revert(second);
        Assert.Equal("B", engine.Snapshot().Items.Single(i => i.Id == "a").Content);
    }

    // ---- A batch's own handle ------------------------------------------------------------------

    /// <summary>The stores a batch is tried against.</summary>
    public enum Kind
    {
        Memory,
        Disk,
    }

    [Theory]
    [InlineData(Kind.Memory)]
    [InlineData(Kind.Disk)]
    public void A_batch_disposed_a_second_time_leaves_the_one_after_it_alone(Kind kind)
    {
        // Acting on whichever batch the store had open, the second dispose threw away the next
        // batch's writes, and its commit then had nothing to keep.
        using var opened = new Opened(kind);
        var store = opened.Store;
        var first = store.BeginBatch();
        first.Dispose();

        using (var second = store.BeginBatch())
        {
            store.PutResource("items", "i1", """{"id":"i1"}""");
            first.Dispose();
            second.Commit();
        }

        Assert.Equal("i1", Assert.Single(store.Load().Resources).Id);
    }

    [Theory]
    [InlineData(Kind.Memory)]
    [InlineData(Kind.Disk)]
    public void A_batch_committed_after_it_was_thrown_away_is_refused_and_keeps_nothing_of_the_next(Kind kind)
    {
        using var opened = new Opened(kind);
        var store = opened.Store;
        var first = store.BeginBatch();
        first.Dispose();

        using (store.BeginBatch())
        {
            store.PutResource("items", "i1", """{"id":"i1"}""");
            Assert.Throws<InvalidOperationException>(() => first.Commit());
        }

        Assert.Empty(store.Load().Resources);
    }

    [Theory]
    [InlineData(Kind.Memory)]
    [InlineData(Kind.Disk)]
    public void A_batch_thrown_away_leaves_the_store_as_it_found_it(Kind kind)
    {
        // Every kind of write, and one resource written twice, so what goes back is what was
        // there before the first of them rather than after it.
        using var opened = new Opened(kind);
        var store = opened.Store;
        store.PutResource("items", "kept", """{"id":"kept","v":1}""");
        store.PutResource("items", "gone", """{"id":"gone"}""");
        var queued = Command("queued");
        store.ApplyLocalWrite(queued, [], []);
        store.ApplyLocalWrite(Command("dropped"), [], []);
        var before = Describe(store.Load());

        using (store.BeginBatch())
        {
            store.PutResource("items", "kept", """{"id":"kept","v":2}""");
            store.PutResource("items", "kept", """{"id":"kept","v":3}""");
            store.DeleteResource("items", "gone");
            store.RenameResource("items", "kept", "renamed");
            store.ApplyLocalWrite(Command("added"), [new StoredResource("items", "new", """{"id":"new"}""")], []);
            queued.Attempts = 3;
            store.UpdateCommand(queued);
            store.DeleteCommands(["dropped"]);
            store.SaveSync([], [], "token-2");
        }

        Assert.Equal(before, Describe(store.Load()));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static List<string> Held(SyncEngine engine) => engine.Snapshot().Items.Select(i => i.Id).Order().ToList();

    private static string? ParseId(OutboxCommand cmd) => JsonNode.Parse(cmd.ArgsJson)?["id"]?.ToString();

    private static OutboxCommand Command(string uuid) => new() { Uuid = uuid, Type = "item_update", ArgsJson = "{}" };

    /// <summary>Everything a store holds, written out so two of them can be compared.</summary>
    private static string Describe(StoredSnapshot snapshot) => string.Join(
        "\n",
        snapshot.Resources.OrderBy(r => r.Id).Select(r => $"{r.Type}/{r.Id} {r.Json}")
            .Concat(snapshot.Outbox.OrderBy(c => c.Seq).Select(c => $"{c.Uuid} tried {c.Attempts}"))
            .Append($"token {snapshot.SyncToken}"));

    /// <summary>An empty store of the kind asked for, and its file cleared away after it.</summary>
    private sealed class Opened : IDisposable
    {
        private readonly string? _path;

        public Opened(Kind kind)
        {
            if (kind == Kind.Memory)
            {
                Store = new InMemorySnapshotStore();
                return;
            }

            _path = Path.Combine(Path.GetTempPath(), "termyn-test-" + Guid.NewGuid().ToString("N") + ".db");
            Store = new SqliteSnapshotStore(_path);
        }

        public ISnapshotStore Store { get; }

        public void Dispose()
        {
            Store.Dispose();
            if (_path is null) return;

            foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>The server taking every write sent, with a new sync token and any changes of its own.</summary>
    /// <param name="sent">The writes sent</param>
    /// <param name="changes">What the server changed</param>
    /// <returns>The server's answer</returns>
    private static SyncResponse Landing(IReadOnlyList<Command> sent, params ResourceChange[] changes) => new()
    {
        SyncToken = "s1",
        SyncStatus = sent.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
        Changes = changes,
    };

    /// <summary>The server taking every write sent and naming the task made under a temporary id.</summary>
    /// <param name="sent">The writes sent</param>
    /// <param name="temp">The temporary id</param>
    /// <param name="real">The id the server gives it</param>
    /// <returns>The server's answer</returns>
    private static SyncResponse Named(IReadOnlyList<Command> sent, string temp, string real) => new()
    {
        SyncToken = "s1",
        SyncStatus = sent.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
        TempIdMapping = new Dictionary<string, string> { [temp] = real },
    };

    /// <summary>A project and four tasks in it.</summary>
    private static InMemorySnapshotStore Account()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");

        foreach (var (id, order) in new[] { ("a", 1), ("b", 2), ("c", 3), ("d", 4) })
        {
            var item = new JsonObject { ["id"] = id, ["content"] = id, ["project_id"] = "p1", ["child_order"] = order };
            store.PutResource("items", id, item.ToJsonString());
        }

        return store;
    }

    private static SyncEngine NewEngine(ISnapshotStore store, FakeApi? api = null, ILog? log = null)
    {
        var engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today), log: log);
        engine.Load();
        return engine;
    }
}
