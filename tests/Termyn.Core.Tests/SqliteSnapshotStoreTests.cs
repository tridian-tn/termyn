using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Termyn.Core.Sync;

namespace Termyn.Core.Tests;

public class SqliteSnapshotStoreTests
{
    [Fact]
    public void Resources_outbox_and_token_survive_a_reopen_with_unknown_fields_intact()
    {
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.PutResource("items", "i1", """{"id":"i1","content":"A","weird_field":"keep"}""");
                store.SaveSync([], [], "token-1");
                store.ApplyLocalWrite(Cmd("u1", "item_update", args: """{"id":"i1","content":"B"}"""), [], []);
            }

            using (var store = new SqliteSnapshotStore(path))
            {
                var snapshot = store.Load();

                Assert.Equal("token-1", snapshot.SyncToken);

                var obj = (JsonObject)JsonNode.Parse(Assert.Single(snapshot.Resources).Json)!;
                Assert.Equal("keep", obj["weird_field"]!.ToString());

                Assert.Equal("u1", Assert.Single(snapshot.Outbox).Uuid);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void An_optimistic_write_commits_the_resource_and_its_command_together()
    {
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.ApplyLocalWrite(
                    Cmd("u1", "item_add", tempId: "t-1", args: """{"content":"New"}"""),
                    [new StoredResource("items", "t-1", """{"id":"t-1","content":"New"}""")],
                    []);
            }

            using (var store = new SqliteSnapshotStore(path))
            {
                var snapshot = store.Load();
                Assert.Equal("t-1", Assert.Single(snapshot.Resources).Id);
                Assert.Equal("t-1", Assert.Single(snapshot.Outbox).TempId);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void A_local_delete_removes_the_resource_as_the_command_is_queued()
    {
        var path = TempDbPath();
        try
        {
            using var store = new SqliteSnapshotStore(path);
            store.PutResource("items", "i1", """{"id":"i1"}""");

            store.ApplyLocalWrite(Cmd("u1", "item_delete", args: """{"id":"i1"}"""), [], [new ResourceKey("items", "i1")]);

            Assert.Empty(store.Load().Resources);
            Assert.Single(store.Load().Outbox);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Command_attempts_state_and_error_survive_a_reopen()
    {
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                var cmd = Cmd("u1", "item_update", args: """{"id":"i1"}""", prior: """{"id":"i1","content":"A"}""");
                store.ApplyLocalWrite(cmd, [], []);

                cmd.Attempts = 3;
                cmd.NoVerdictRounds = 2;
                cmd.State = OutboxState.Failed;
                cmd.LastError = "boom";
                store.UpdateCommand(cmd);
            }

            using (var store = new SqliteSnapshotStore(path))
            {
                var cmd = Assert.Single(store.Load().Outbox);
                Assert.Equal(3, cmd.Attempts);
                Assert.Equal(2, cmd.NoVerdictRounds);
                Assert.Equal(OutboxState.Failed, cmd.State);
                Assert.Equal("boom", cmd.LastError);
                Assert.Equal("""{"id":"i1","content":"A"}""", cmd.PriorJson);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void A_rewritten_prior_survives_a_reopen()
    {
        // Rewritten when the server names something the prior holds by a made-up id. Lost on a
        // restart, a rollback after it would look for the made-up one.
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                var cmd = Cmd("u1", "item_move", args: """{"id":"i1","project_id":"p2"}""", prior: """[{"id":"t-1","project_id":"p1"}]""");
                store.ApplyLocalWrite(cmd, [], []);

                cmd.PriorJson = """[{"id":"i1","project_id":"p1"}]""";
                store.UpdateCommand(cmd);
            }

            using (var store = new SqliteSnapshotStore(path))
                Assert.Equal("""[{"id":"i1","project_id":"p1"}]""", Assert.Single(store.Load().Outbox).PriorJson);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SaveSync_applies_upserts_deletes_and_the_token_together()
    {
        var path = TempDbPath();
        try
        {
            using var store = new SqliteSnapshotStore(path);
            store.PutResource("items", "stays", """{"id":"stays","content":"old"}""");
            store.PutResource("items", "goes", """{"id":"goes"}""");

            store.SaveSync(
                [new StoredResource("items", "stays", """{"id":"stays","content":"new"}"""), new StoredResource("items", "fresh", """{"id":"fresh"}""")],
                [new ResourceKey("items", "goes")],
                "token-2");

            var snapshot = store.Load();
            Assert.Equal(new[] { "fresh", "stays" }, snapshot.Resources.Select(r => r.Id).OrderBy(id => id).ToArray());
            Assert.Contains("new", snapshot.Resources.Single(r => r.Id == "stays").Json);
            Assert.Equal("token-2", snapshot.SyncToken);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SaveSync_writes_the_deletions_still_waiting_with_the_token()
    {
        // Saved apart, a crash between the two left the token past a tombstone nothing remembered.
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.SaveSync([], [], "token-1", [new ResourceKey("items", "a"), new ResourceKey("labels", "b")]);
                store.SaveSync([], [], "token-2", [new ResourceKey("items", "a")]);

                // Not saying leaves them as they were.
                store.SaveSync([], [], "token-3");
            }

            using (var store = new SqliteSnapshotStore(path))
            {
                var snapshot = store.Load();
                Assert.Equal("token-3", snapshot.SyncToken);
                Assert.Equal([new ResourceKey("items", "a")], snapshot.DeferredDeletes);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Rename_and_delete_resources_round_trip()
    {
        var path = TempDbPath();
        try
        {
            using var store = new SqliteSnapshotStore(path);
            store.PutResource("items", "temp", """{"id":"temp"}""");
            store.RenameResource("items", "temp", "real");
            store.PutResource("items", "gone", """{"id":"gone"}""");
            store.DeleteResource("items", "gone");

            Assert.Equal(new[] { "real" }, store.Load().Resources.Select(r => r.Id).ToArray());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Renaming_onto_an_existing_id_replaces_it_instead_of_failing()
    {
        var path = TempDbPath();
        try
        {
            using var store = new SqliteSnapshotStore(path);
            store.PutResource("items", "temp", """{"id":"temp","content":"incoming"}""");
            store.PutResource("items", "real", """{"id":"real","content":"existing"}""");

            store.RenameResource("items", "temp", "real");

            var resource = Assert.Single(store.Load().Resources);
            Assert.Equal("real", resource.Id);
            Assert.Contains("incoming", resource.Json);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Deleted_commands_do_not_return_after_reopen()
    {
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.ApplyLocalWrite(Cmd("keep", "item_close"), [], []);
                store.ApplyLocalWrite(Cmd("drop", "item_delete"), [], []);
                store.DeleteCommands(["drop"]);
            }

            using (var store = new SqliteSnapshotStore(path))
                Assert.Equal("keep", Assert.Single(store.Load().Outbox).Uuid);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Every_kind_of_write_goes_in_a_batch_and_is_kept_once_it_is_committed()
    {
        // A connection with a transaction open hands it to each new command, and refuses one told
        // to run outside it or to begin one of its own. A write that left the batch would throw
        // rather than quietly committing by itself.
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.PutResource("items", "old", """{"id":"old"}""");
                store.ApplyLocalWrite(Cmd("drop", "item_delete"), [], []);
                var updated = Cmd("update", "item_update");
                store.ApplyLocalWrite(updated, [], []);

                using var batch = store.BeginBatch();
                store.ApplyLocalWrite(Cmd("u1", "item_close"), [new StoredResource("items", "i1", """{"id":"i1"}""")], []);
                store.PutResource("items", "i2", """{"id":"i2"}""");
                store.RenameResource("items", "i2", "i3");
                store.DeleteResource("items", "old");
                store.DeleteCommands(["drop"]);
                updated.Attempts = 3;
                store.UpdateCommand(updated);
                store.SaveSync([], [], "token-2");
                batch.Commit();
            }

            using (var store = new SqliteSnapshotStore(path))
            {
                var snapshot = store.Load();
                Assert.Equal(["i1", "i3"], snapshot.Resources.Select(r => r.Id).Order());
                Assert.Equal(["u1", "update"], snapshot.Outbox.Select(c => c.Uuid).Order());
                Assert.Equal(3, snapshot.Outbox.Single(c => c.Uuid == "update").Attempts);
                Assert.Equal("token-2", snapshot.SyncToken);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void A_token_that_doesnt_cover_every_type_asked_for_isnt_used()
    {
        // A sync from it would never bring what was already there of a type added since.
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.SaveSync([new StoredResource("items", "i1", """{"id":"i1"}""")], [], "token-1");
            }

            Sql(path, "UPDATE meta SET value = replace(value, ',workspace_filters', '') WHERE key = 'sync_coverage';");
            Assert.Equal("*", Token());

            // Saved again by this build, it's good for the next start.
            using (var store = new SqliteSnapshotStore(path))
            {
                store.SaveSync([], [], "token-2");
            }

            Assert.Equal("token-2", Token());

            // An older build run since saves a token of its own and knows nothing of what it covers.
            Sql(path, "UPDATE meta SET value = 'token-3' WHERE key = 'sync_token';");
            Assert.Equal("*", Token());
        }
        finally
        {
            Cleanup(path);
        }

        string Token()
        {
            using var store = new SqliteSnapshotStore(path);
            var snapshot = store.Load();
            Assert.Single(snapshot.Resources);
            return snapshot.SyncToken;
        }
    }

    [Fact]
    public void A_batch_never_committed_leaves_nothing_behind()
    {
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                using (store.BeginBatch())
                {
                    store.ApplyLocalWrite(Cmd("u1", "item_close"), [new StoredResource("items", "i1", """{"id":"i1"}""")], []);
                    store.PutResource("items", "i2", """{"id":"i2"}""");
                }

                // And the store carries on taking writes of its own afterwards.
                store.ApplyLocalWrite(Cmd("u2", "item_close"), [], []);
            }

            using (var store = new SqliteSnapshotStore(path))
            {
                var snapshot = store.Load();
                Assert.Empty(snapshot.Resources);
                Assert.Equal("u2", Assert.Single(snapshot.Outbox).Uuid);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void A_file_made_before_the_queue_was_indexed_finds_a_command_by_its_uuid_through_one()
    {
        // Each command taken off the queue by uuid read the whole queue without it, so undoing a
        // thousand tasks deleted together read it a thousand times: 74 ms on disk, and 29 with it.
        var path = TempDbPath();
        try
        {
            using (new SqliteSnapshotStore(path))
            {
            }

            Sql(path, "DROP INDEX outbox_by_uuid;");

            using (new SqliteSnapshotStore(path))
            {
            }

            using var conn = Connect(path);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN DELETE FROM outbox WHERE uuid = 'u1'";
            using var plan = cmd.ExecuteReader();

            var steps = new List<string>();
            while (plan.Read())
            {
                steps.Add(plan.GetString(3));
            }

            Assert.Contains(steps, step => step.Contains("USING INDEX outbox_by_uuid", StringComparison.Ordinal));
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static SqliteConnection Connect(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        return conn;
    }

    private static void Sql(string path, string sql)
    {
        using var conn = Connect(path);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Purge_erases_everything_and_leaves_no_write_ahead_log_behind()
    {
        var path = TempDbPath();
        try
        {
            using (var store = new SqliteSnapshotStore(path))
            {
                store.PutResource("items", "i1", """{"id":"i1","content":"Private"}""");
                store.ApplyLocalWrite(Cmd("u1", "item_update", args: """{"id":"i1"}"""), [], []);
                store.SaveSync([], [], "token-1");

                store.Purge();

                var snapshot = store.Load();
                Assert.Empty(snapshot.Resources);
                Assert.Empty(snapshot.Outbox);
                Assert.Equal("*", snapshot.SyncToken);
            }

            var wal = new FileInfo(path + "-wal");
            Assert.True(!wal.Exists || wal.Length == 0);
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static OutboxCommand Cmd(string uuid, string type, string? tempId = null, string args = "{}", string? prior = null)
        => new() { Uuid = uuid, Type = type, TempId = tempId, ArgsJson = args, PriorJson = prior };

    private static string TempDbPath()
        => Path.Combine(Path.GetTempPath(), "termyn-test-" + Guid.NewGuid().ToString("N") + ".db");

    private static void Cleanup(string path)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }
}
