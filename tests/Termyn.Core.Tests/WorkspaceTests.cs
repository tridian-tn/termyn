using Termyn.Core.Api;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.TestSupport;

namespace Termyn.Core.Tests;

/// <summary>
/// Team workspaces: their projects arrive with the account's own, and the workspaces themselves
/// arrive alongside, for their names.
/// </summary>
public class WorkspaceTests
{
    [Fact]
    public async Task A_workspace_and_its_projects_arrive_with_the_sync()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse
            {
                SyncToken = "s2",
                Changes =
                [
                    new ResourceChange("workspaces", "ws1", false, Json.Object("""{"id":"ws1","name":"Team"}""")),
                    new ResourceChange("projects", "w1", false, Json.Object("""{"id":"w1","name":"Launch","workspace_id":"ws1"}""")),
                    new ResourceChange("projects", "p1", false, Json.Object("""{"id":"p1","name":"Home"}""")),
                ],
            },
        };
        var engine = Loaded(new InMemorySnapshotStore(), api);

        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var snapshot = engine.Snapshot();
        Assert.Equal("Team", snapshot.Workspaces.Single().Name);
        Assert.Equal("ws1", snapshot.Projects.Single(p => p.Id == "w1").WorkspaceId);
        Assert.Null(snapshot.Projects.Single(p => p.Id == "p1").WorkspaceId);
    }

    [Fact]
    public async Task A_folder_arrives_with_its_place_and_a_tombstone_takes_it_away()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse
            {
                SyncToken = "s2",
                Changes =
                [
                    new ResourceChange("workspaces", "ws1", false, Json.Object("""{"id":"ws1","name":"Team","project_sort_preference":"Z_TO_A","user_sorting_applied":true}""")),
                    new ResourceChange("folders", "f1", false, Json.Object("""{"id":"f1","name":"Launches","workspace_id":"ws1","child_order":3,"default_order":2,"default_order_key":"a1V"}""")),
                    new ResourceChange("projects", "w1", false, Json.Object("""{"id":"w1","name":"Launch","workspace_id":"ws1","folder_id":"f1","default_order":5,"default_order_key":"a2"}""")),
                    new ResourceChange("projects", "p1", false, Json.Object("""{"id":"p1","name":"Home","folder_id":null}""")),
                ],
            },
        };
        var engine = Loaded(new InMemorySnapshotStore(), api);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var snapshot = engine.Snapshot();
        var folder = snapshot.Folders.Single();
        Assert.Equal(("Launches", "ws1", 3, new TeamOrder("a1V", 2)), (folder.Name, folder.WorkspaceId, folder.ChildOrder, folder.TeamOrder));

        var launch = snapshot.Projects.Single(p => p.Id == "w1");
        Assert.Equal(("f1", new TeamOrder("a2", 5)), (launch.FolderId, launch.TeamOrder));
        Assert.Null(snapshot.Projects.Single(p => p.Id == "p1").FolderId);
        Assert.Equal((WorkspaceSort.ByNameReversed, true), (snapshot.Workspaces.Single().Sort, snapshot.Workspaces.Single().HasOwnOrder));

        api.Response = new SyncResponse
        {
            SyncToken = "s3",
            Changes = [new ResourceChange("folders", "f1", true, Json.Object("""{"id":"f1"}"""))],
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Empty(engine.Snapshot().Folders);
    }

    [Fact]
    public async Task A_folders_new_name_goes_with_its_workspace_and_holds_until_Todoist_answers()
    {
        var api = new FakeApi();
        var engine = Loaded(WithFolder(), api);

        engine.RenameFolder("f1", "Releases");

        var sent = Assert.Single(engine.Outbox);
        var args = Json.Object(sent.ArgsJson);
        Assert.Equal(("folder_update", "f1", "Releases", "ws1"), (sent.Type, args["id"]!.ToString(), args["name"]!.ToString(), args["workspace_id"]!.ToString()));

        // The server's copy, sent before it has ruled on the rename, doesn't take the new name away.
        api.Response = new SyncResponse
        {
            SyncToken = "s2",
            Changes = [new ResourceChange("folders", "f1", false, Json.Object("""{"id":"f1","name":"Launches","workspace_id":"ws1","child_order":4}"""))],
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        var folder = engine.Snapshot().Folders.Single();
        Assert.Equal(("Releases", 4), (folder.Name, folder.ChildOrder));
    }

    [Fact]
    public async Task A_rename_Todoist_turns_down_puts_the_folders_old_name_back()
    {
        var api = new FakeApi
        {
            Next = commands => new SyncResponse
            {
                SyncToken = "s2",
                SyncStatus = commands.ToDictionary(c => c.Uuid, _ => new CommandResult(false, null, "forbidden", 403)),
            },
        };
        var engine = Loaded(WithFolder(), api);
        engine.RenameFolder("f1", "Releases");

        for (var i = 0; i < 20 && engine.Outbox.Any(c => c.State == OutboxState.Pending); i++)
        {
            await engine.SyncAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(OutboxState.Failed, Assert.Single(engine.Outbox).State);
        Assert.Equal("Launches", engine.Snapshot().Folders.Single().Name);
    }

    [Fact]
    public void Renaming_a_folder_that_has_gone_queues_nothing()
    {
        var engine = Loaded(new InMemorySnapshotStore(), new FakeApi());

        engine.RenameFolder("f1", "Releases");

        Assert.Empty(engine.Outbox);
    }

    private static InMemorySnapshotStore WithFolder()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Team"}""");
        store.PutResource("folders", "f1", """{"id":"f1","name":"Launches","workspace_id":"ws1","child_order":3}""");
        return store;
    }

    [Theory]
    [InlineData("A_TO_Z", WorkspaceSort.ByName)]
    [InlineData("MANUAL", WorkspaceSort.Manual)]
    [InlineData("SOMETHING_NEW", WorkspaceSort.Manual)]
    public void A_workspaces_sort_is_read_off_what_Todoist_calls_it(string sent, WorkspaceSort sort)
        => Assert.Equal(sort, Projections.ToWorkspace(Json.Object($$"""{"id":"ws1","name":"Team","project_sort_preference":"{{sent}}"}""")).Sort);

    [Fact]
    public async Task A_teams_filters_arrive_apart_from_the_accounts_own_and_a_tombstone_takes_one_away()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse
            {
                SyncToken = "s2",
                Changes =
                [
                    // The same id twice, since the two are numbered apart.
                    new ResourceChange("filters", "7", false, Json.Object("""{"id":"7","name":"Mine","query":"today"}""")),
                    new ResourceChange("workspace_filters", "7", false, Json.Object("""{"id":"7","workspace_id":"ws1","name":"Ours","query":"p1","order_key":"a1V","is_favorite":true,"color":"red"}""")),
                ],
            },
        };
        var engine = Loaded(new InMemorySnapshotStore(), api);
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("Mine", engine.Snapshot().Filters.Single().Name);
        var ours = engine.Snapshot().WorkspaceFilters.Single();
        Assert.Equal(("Ours", "p1", "ws1", "a1V", true, "red"), (ours.Name, ours.Query, ours.WorkspaceId, ours.OrderKey, ours.IsFavorite, ours.Color));

        api.Response = new SyncResponse
        {
            SyncToken = "s3",
            Changes = [new ResourceChange("workspace_filters", "7", true, Json.Object("""{"id":"7"}"""))],
        };
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Empty(engine.Snapshot().WorkspaceFilters);
        Assert.Single(engine.Snapshot().Filters);
    }

    [Fact]
    public void A_workspace_project_with_no_workspace_held_means_the_cache_predates_them()
    {
        // The project came in with the ordinary projects before workspaces were asked for, and an
        // incremental sync would never send the workspace it belongs to.
        var store = Synced();
        store.PutResource("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}""");
        store.SaveSync([], [], "s-old");

        Assert.Equal("*", Loaded(store).SyncToken);
    }

    [Fact]
    public void A_workspace_held_means_the_cache_is_up_to_date()
    {
        var store = Synced();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Team"}""");
        store.PutResource("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}""");
        store.SaveSync([], [], "s-old");

        Assert.Equal("s-old", Loaded(store).SyncToken);
    }

    [Fact]
    public void An_account_with_no_workspace_projects_isnt_resynced()
    {
        // Most accounts have no workspace at all, and they'd otherwise full-sync on every start.
        var store = Synced();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Home"}""");
        store.SaveSync([], [], "s-old");

        Assert.Equal("s-old", Loaded(store).SyncToken);
    }

    [Fact]
    public void One_workspace_missing_beside_another_isnt_resynced()
    {
        // A workspace the server never sends would otherwise mean a full sync on every start.
        var store = Synced();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Team"}""");
        store.PutResource("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}""");
        store.PutResource("projects", "w2", """{"id":"w2","name":"Elsewhere","workspace_id":"ws2"}""");
        store.SaveSync([], [], "s-old");

        Assert.Equal("s-old", Loaded(store).SyncToken);
    }

    /// <summary>A store holding the singletons every synced account has, so only workspaces are in question.</summary>
    private static InMemorySnapshotStore Synced()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("user", "user", """{"id":"u"}""");
        store.PutResource("user_plan_limits", "user_plan_limits", """{"current":{"plan_name":"pro","reminders":true}}""");
        return store;
    }

    private static SyncEngine Loaded(InMemorySnapshotStore store, FakeApi? api = null)
    {
        var engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();
        return engine;
    }
}
