using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.TestSupport;

namespace Termyn.Core.Tests;

/// <summary>
/// What the account's role in a workspace's project lets it do, and that the engine refuses the
/// rest before anything is changed.
/// </summary>
public class ProjectPermissionTests
{
    private const ProjectActions EditOnly = ProjectActions.All & ~(ProjectActions.EditProject | ProjectActions.Delete);

    // ---- What a role amounts to ----------------------------------------------------------------

    [Theory]
    [InlineData("CREATOR", ProjectActions.All)]
    [InlineData("ADMIN", ProjectActions.All & ~ProjectActions.Delete)]
    [InlineData("READ_WRITE", ProjectActions.All & ~ProjectActions.Delete)]
    [InlineData("EDIT_ONLY", EditOnly)]
    [InlineData("COMPLETE_ONLY", ProjectActions.CompleteAssigned | ProjectActions.Comment | ProjectActions.Remind)]
    public void Each_role_allows_what_Todoist_gives_it(string role, ProjectActions allowed)
        => Assert.Equal(allowed, ProjectAccess.Of(Team(role), "MEMBER"));

    [Theory]
    [InlineData(null)]
    [InlineData("SOMETHING_NEW")]
    public void A_role_that_isnt_known_allows_everything(string? role)
        => Assert.Equal(ProjectActions.All, ProjectAccess.Of(Team(role), "MEMBER"));

    [Theory]
    [InlineData("ADMIN", true)]
    [InlineData(null, true)]
    [InlineData("MEMBER", false)]
    [InlineData("GUEST", false)]
    public void A_workspace_admin_can_change_and_delete_its_projects_whatever_their_role_in_them(string? workspaceRole, bool can)
    {
        var allowed = ProjectAccess.Of(Team("COMPLETE_ONLY"), workspaceRole);

        Assert.Equal(can, allowed.HasFlag(ProjectActions.Rename));
        Assert.Equal(can, allowed.HasFlag(ProjectActions.EditProject));
        Assert.Equal(can, allowed.HasFlag(ProjectActions.Delete));
        Assert.False(allowed.HasFlag(ProjectActions.EditTasks));
    }

    [Fact]
    public void A_role_counts_for_nothing_in_the_accounts_own_project()
        => Assert.Equal(ProjectActions.All, ProjectAccess.Of(new Project { Id = "p", Name = "Home", Role = "COMPLETE_ONLY" }, null));

    [Fact]
    public void A_frozen_project_can_only_be_deleted_and_only_by_someone_who_could_before()
    {
        Assert.Equal(ProjectActions.Delete, ProjectAccess.Of(new Project { Id = "p", Name = "Home", IsFrozen = true }, null));
        Assert.Equal(ProjectActions.None, ProjectAccess.Of(new Project { Id = "p", Name = "Team", WorkspaceId = "ws", Role = "READ_WRITE", IsFrozen = true }, "MEMBER"));
    }

    [Fact]
    public void The_fields_are_read_off_what_Todoist_sends_and_absent_ones_rule_nothing_out()
    {
        var said = Projections.ToProject(Json.Object("""{"id":"p","name":"P","role":"EDIT_ONLY","is_frozen":true,"can_comment":false}"""));
        Assert.Equal(("EDIT_ONLY", true, false), (said.Role, said.IsFrozen, said.CanComment));

        var unsaid = Projections.ToProject(Json.Object("""{"id":"p","name":"P"}"""));
        Assert.Equal((null, false, true), (unsaid.Role, unsaid.IsFrozen, unsaid.CanComment));
    }

    // ---- What the engine refuses ---------------------------------------------------------------

    [Fact]
    public void Every_way_of_changing_a_task_or_section_is_refused_to_someone_who_can_only_complete()
    {
        var (engine, store) = Loaded("COMPLETE_ONLY");

        Refused(engine, store, () => engine.AddItem(new JsonObject { ["content"] = "New", ["project_id"] = "w" }));
        Refused(engine, store, () => engine.AddItem(new JsonObject { ["content"] = "New", ["section_id"] = "s1" }));
        Refused(engine, store, () => engine.AddItem(new JsonObject { ["content"] = "New", ["parent_id"] = "mine" }));
        Refused(engine, store, () => engine.UpdateItem("mine", new JsonObject { ["content"] = "Changed" }));
        Refused(engine, store, () => engine.SetItemLabels("mine", ["x"]));
        Refused(engine, store, () => engine.SetItemDueString("mine", "every day", recurring: true));
        Refused(engine, store, () => engine.DeleteItem("mine"));
        Refused(engine, store, () => engine.MoveItem("mine", 1));
        Refused(engine, store, () => engine.IndentItem("theirs"));
        Refused(engine, store, () => engine.OutdentItem("under"));
        Refused(engine, store, () => engine.PlaceItem("mine", "theirs", after: true));
        Refused(engine, store, () => engine.NestItem("mine", "theirs"));
        Refused(engine, store, () => engine.AddSection("New", "w"));
        Refused(engine, store, () => engine.RenameSection("s1", "Changed"));
        Refused(engine, store, () => engine.MoveSection("s1", 1));
        Refused(engine, store, () => engine.DeleteSection("s1"));
    }

    [Fact]
    public void A_task_can_only_leave_and_only_go_where_its_projects_let_it()
    {
        var (engine, store) = Loaded("COMPLETE_ONLY");

        Refused(engine, store, () => engine.MoveItemToProject("mine", "home"));
        Refused(engine, store, () => engine.MoveItemToProject("own", "w"));
        Refused(engine, store, () => engine.MoveItemToSection("own", "s1"));
        Refused(engine, store, () => engine.NestItem("own", "mine"));

        Assert.True(engine.MoveItemToProject("own", "other"));
    }

    [Fact]
    public void The_questions_a_menu_and_a_drag_ask_give_the_same_answers()
    {
        var (limited, _) = Loaded("COMPLETE_ONLY");
        var (full, _) = Loaded("EDIT_ONLY");

        foreach (var (engine, can) in new[] { (limited, false), (full, true) })
        {
            Assert.Equal(can, engine.CanMoveItem("mine", 1));
            Assert.Equal(can, engine.CanIndentItem("theirs"));
            Assert.Equal(can, engine.CanOutdentItem("under"));
            Assert.Equal(can, engine.CanPlaceItem("mine", "theirs", after: true));
            Assert.Equal(can, engine.CanPlaceItem("own", "theirs", after: true));
            Assert.Equal(can, engine.CanNestItem("mine", "theirs"));
            Assert.Equal(can, engine.CanNestItem("own", "mine"));
            Assert.Equal(can, engine.CanMoveItemToProject("mine", "home"));
            Assert.Equal(can, engine.CanMoveItemToProject("own", "w"));
            Assert.Equal(can, engine.CanMoveItemToSection("own", "s1"));
            Assert.Equal(can, engine.CanMoveSection("s1", 1));
            Assert.Equal(can, engine.CanPlaceSection("s1", "s2", after: true));
        }
    }

    [Fact]
    public void Someone_who_can_only_complete_can_tick_off_and_put_back_their_own_tasks_and_no_others()
    {
        var (engine, store) = Loaded("COMPLETE_ONLY");

        Assert.NotNull(engine.CompleteItem("mine"));
        engine.ReopenItem("mine");
        Assert.False(Item(engine, "mine").Completed);

        Assert.Equal("In Team you can only complete tasks assigned to you.", Refused(engine, store, () => engine.CompleteItem("theirs")));
        Refused(engine, store, () => engine.CompleteItem("under"));
    }

    [Fact]
    public void Several_tasks_with_one_that_cant_be_changed_are_all_left_alone()
    {
        var (engine, store) = Loaded("COMPLETE_ONLY");

        Refused(engine, store, () => engine.CompleteItems(["own", "mine", "theirs"]));

        Assert.False(Item(engine, "own").Completed);
        Assert.False(Item(engine, "mine").Completed);
    }

    [Fact]
    public void Someone_who_can_edit_tasks_can_rename_the_project_but_not_describe_or_delete_it()
    {
        var (engine, store) = Loaded("EDIT_ONLY");

        Assert.True(engine.UpdateItem("theirs", new JsonObject { ["content"] = "Changed" }));
        engine.RenameProject("w", "Renamed");

        Assert.Equal(
            "Your role in Renamed doesn't let you change the project.",
            Refused(engine, store, () => engine.SetProjectDescription("w", "Changed")));
        Assert.Equal(
            "Your role in Renamed doesn't let you delete the project.",
            Refused(engine, store, () => engine.DeleteProject("w")));
    }

    [Fact]
    public void A_star_and_a_reminder_are_left_to_every_role()
    {
        var (engine, _) = Loaded("COMPLETE_ONLY");

        engine.SetProjectFavorite("w", true);
        Assert.NotNull(engine.AddAbsoluteReminder("mine", new DateOnly(2026, 12, 24), new TimeOnly(9, 0)));

        Assert.Equal(2, engine.PendingCount);
    }

    [Fact]
    public void Comments_go_by_whether_the_project_takes_them()
    {
        var (allowed, _) = Loaded("COMPLETE_ONLY");
        Assert.True(allowed.CanComment("theirs"));
        Assert.NotNull(allowed.AddComment("theirs", "Said"));

        var (engine, store) = Loaded("CREATOR", ""","can_comment":false""");
        Assert.False(engine.CanComment("theirs"));
        Assert.False(engine.CanComment("w"));
        Assert.True(engine.CanComment("own"));

        Assert.Equal("You can't comment in Team.", Refused(engine, store, () => engine.AddComment("theirs", "Said")));
        Refused(engine, store, () => engine.AddComment("w", "Said"));
        Refused(engine, store, () => engine.EditComment("n1", "Changed"));
        Refused(engine, store, () => engine.DeleteComment("n1"));
        Refused(engine, store, () => engine.DeleteComment("pn1"));
    }

    [Fact]
    public async Task A_file_for_a_project_that_takes_no_comments_isnt_uploaded()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("CREATOR", ""","can_comment":false""", api);

        await Assert.ThrowsAsync<NotPermittedException>(() => engine.AddCommentWithFileAsync(
            "theirs", string.Empty, new MemoryStream([1]), "a.txt", TestContext.Current.CancellationToken));

        Assert.Empty(api.Uploaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_uploaded_while_the_project_stopped_taking_comments_is_deleted_again(bool goneOffline)
    {
        var sent = new TaskCompletionSource();
        var api = new FakeApi { TransferHold = sent.Task };
        var (engine, _) = Loaded("CREATOR", api: api);
        api.Upload = name =>
        {
            if (goneOffline) api.TransferThrow = new TodoistNetworkException("gone");
            return new JsonObject { ["file_name"] = name, ["file_url"] = "https://files.todoist.test/a.txt" };
        };

        var posting = engine.AddCommentWithFileAsync("theirs", string.Empty, new MemoryStream([1]), "a.txt", TestContext.Current.CancellationToken);
        api.Next = FakeApi.Naming(new Dictionary<string, string>(), new ResourceChange(
            "projects", "w", false, Json.Object("""{"id":"w","name":"Team","workspace_id":"ws","role":"CREATOR","can_comment":false}""")));
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        sent.SetResult();

        // The refusal's what's said, whether or not the file could be deleted.
        var refused = await Assert.ThrowsAsync<NotPermittedException>(() => posting);
        Assert.Equal("You can't comment in Team.", refused.Message);
        Assert.Equal(["https://files.todoist.test/a.txt"], api.DeletedUploads);
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void A_frozen_project_says_so_whatever_was_tried()
    {
        var (engine, store) = Loaded("CREATOR", ""","is_frozen":true""");

        foreach (var change in new Action[]
        {
            () => engine.CompleteItem("mine"),
            () => engine.UpdateItem("mine", new JsonObject { ["content"] = "Changed" }),
            () => engine.AddComment("mine", "Said"),
            () => engine.RenameProject("w", "Changed"),
            () => engine.SetProjectDescription("w", "Changed"),
            () => engine.AddRelativeReminder("mine", 30),
            () => engine.DeleteReminder("r1"),
        })
        {
            Assert.Equal("Team is frozen, so it can only be viewed.", Refused(engine, store, change));
        }

        engine.DeleteProject("w");
        Assert.DoesNotContain(engine.Snapshot().Projects, p => p.Id == "w");
    }

    // ---- A role that changes -------------------------------------------------------------------

    [Fact]
    public async Task An_undo_the_role_no_longer_allows_is_refused_once_and_then_out_of_the_way()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        engine.CompleteItem("own");
        engine.UpdateItem("theirs", new JsonObject { ["content"] = "Changed" });
        await Demote(engine, api);

        Assert.False(engine.Undo(out var refusal));
        Assert.Equal(CantChange, refusal);
        Assert.Equal("Changed", Item(engine, "theirs").Content);

        // The one before it, in a project that still allows everything.
        Assert.True(engine.Undo(out refusal));
        Assert.Null(refusal);
        Assert.False(Item(engine, "own").Completed);
    }

    [Fact]
    public async Task An_undo_that_passed_over_one_with_nothing_left_to_take_back_still_lets_go_of_the_refused_one()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        engine.CompleteItem("own");
        engine.UpdateItem("theirs", new JsonObject { ["content"] = "Changed" });
        engine.UpdateItem("mine", new JsonObject { ["content"] = "Changed" });

        // Deleted on another device, so there's nothing to take the newest back from.
        await Demote(engine, api, new ResourceChange("items", "mine", true, Json.Object("""{"id":"mine"}""")));

        Assert.False(engine.Undo(out var refusal));
        Assert.Equal(CantChange, refusal);

        Assert.True(engine.Undo(out refusal));
        Assert.Null(refusal);
        Assert.False(Item(engine, "own").Completed);
    }

    [Fact]
    public async Task An_undo_of_several_ticked_off_puts_back_the_ones_it_can_and_says_why_it_left_the_rest()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        engine.CompleteItems(["own", "theirs", "mine"]);
        await Demote(engine, api);

        Assert.True(engine.Undo(out var refusal));

        Assert.Equal("In Team you can only complete tasks assigned to you.", refusal);
        Assert.False(Item(engine, "own").Completed);
        Assert.False(Item(engine, "mine").Completed);
        Assert.True(Item(engine, "theirs").Completed);
        Assert.False(engine.CanUndo);

        // And done again, it's only the ones that were put back.
        Assert.True(engine.Redo(out var ticked, out refusal));
        Assert.Null(refusal);
        Assert.Equal(["mine", "own"], ticked.Keys.Order());
    }

    [Fact]
    public async Task An_undo_of_several_edits_puts_back_the_ones_it_can_and_says_why_it_left_the_rest()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        engine.Together(() =>
        {
            engine.UpdateItem("own", new JsonObject { ["content"] = "Changed" });
            engine.UpdateItem("theirs", new JsonObject { ["content"] = "Changed" });
        });
        await Demote(engine, api);

        Assert.True(engine.Undo(out var refusal));

        Assert.Equal(CantChange, refusal);
        Assert.Equal("Own", Item(engine, "own").Content);
        Assert.Equal("Changed", Item(engine, "theirs").Content);
    }

    [Fact]
    public async Task An_edit_that_never_went_is_taken_back_whatever_the_role_has_become()
    {
        // Taking it back is only letting go of it, which isn't something to ask Todoist for.
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        api.Next = commands => new SyncResponse
        {
            SyncToken = "s2",
            Changes = [new ResourceChange("projects", "w", false, Json.Object("""{"id":"w","name":"Team","workspace_id":"ws","role":"COMPLETE_ONLY"}"""))],
            SyncStatus = commands.ToDictionary(c => c.Uuid, _ => new CommandResult(false, null, "busy", 503)),
        };
        engine.UpdateItem("theirs", new JsonObject { ["content"] = "Changed" });
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, engine.PendingCount);

        Assert.True(engine.Undo(out var refusal));

        Assert.Null(refusal);
        Assert.Equal("Theirs", Item(engine, "theirs").Content);
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public async Task Putting_back_a_task_of_ones_own_leaves_somebody_elses_under_it_ticked_off()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);
        Assert.True(engine.NestItem("theirs", "mine"));
        engine.CompleteItem("mine");
        await Demote(engine, api);
        Assert.True(Item(engine, "theirs").Completed);

        engine.ReopenItem("mine");

        Assert.False(Item(engine, "mine").Completed);
        Assert.True(Item(engine, "theirs").Completed);
        Assert.Equal(["item_uncomplete"], engine.Outbox.Select(c => c.Type));
    }

    [Fact]
    public async Task A_redo_the_role_no_longer_allows_is_refused_once_and_then_let_go()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        engine.UpdateItem("theirs", new JsonObject { ["content"] = "Changed" });
        engine.CompleteItem("own");
        engine.Undo();
        engine.Undo();
        await Demote(engine, api);

        Assert.False(engine.Redo(out _, out var refusal));
        Assert.Equal(CantChange, refusal);
        Assert.Equal("Theirs", Item(engine, "theirs").Content);
        Assert.False(Item(engine, "own").Completed);

        // The one after it, in a project that still allows everything.
        Assert.True(engine.Redo(out _, out refusal));
        Assert.Null(refusal);
        Assert.True(Item(engine, "own").Completed);
        Assert.False(engine.CanRedo);
    }

    [Fact]
    public async Task A_redo_of_several_does_the_ones_it_can_and_says_why_it_left_the_rest()
    {
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);

        engine.CompleteItems(["own", "theirs"]);
        engine.Undo();
        await Demote(engine, api);

        Assert.True(engine.Redo(out var ticked, out var refusal));

        Assert.Equal("In Team you can only complete tasks assigned to you.", refusal);
        Assert.Equal(["own"], ticked.Keys);
        Assert.True(Item(engine, "own").Completed);
        Assert.False(Item(engine, "theirs").Completed);
    }

    [Fact]
    public async Task A_sync_can_send_again_what_the_role_no_longer_allows()
    {
        // A drop to another level is a move and a reorder. When the reorder lands and the move
        // doesn't, the sync queues the reorder again itself, and a role lost since mustn't stop it.
        var api = new FakeApi();
        var (engine, _) = Loaded("EDIT_ONLY", api: api);
        Assert.True(engine.PlaceItem("under", "mine", after: false));

        api.Next = commands => Answer(commands, landed: null, new ResourceChange(
            "projects", "w", false, Json.Object("""{"id":"w","name":"Team","workspace_id":"ws","role":"COMPLETE_ONLY"}""")));
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.False(engine.CanMoveItem("mine", 1));

        api.Next = commands => Answer(commands, landed: "item_reorder");
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["item_move", "item_reorder"], engine.Outbox.Select(c => c.Type));

        static SyncResponse Answer(IReadOnlyList<Command> commands, string? landed, params ResourceChange[] changes) => new()
        {
            SyncToken = "s2",
            Changes = changes,
            SyncStatus = commands.ToDictionary(c => c.Uuid, c => c.Type == landed ? new CommandResult(true, null, null) : new CommandResult(false, null, "err")),
        };
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private const string CantChange = "Your role in Team doesn't let you change its tasks or sections.";

    private static Project Team(string? role) => new() { Id = "w", Name = "Team", WorkspaceId = "ws", Role = role };

    private static TaskItem Item(SyncEngine engine, string id) => engine.Snapshot().Items.Single(i => i.Id == id);

    /// <summary>Sends what's queued, and has the answer bring the project back with less of a role in it.</summary>
    /// <param name="engine">The engine to sync</param>
    /// <param name="api">The server it syncs with</param>
    /// <param name="more">Anything else the answer brings</param>
    private static async Task Demote(SyncEngine engine, FakeApi api, params ResourceChange[] more)
    {
        api.Next = FakeApi.Naming(
            new Dictionary<string, string>(),
            [new ResourceChange("projects", "w", false, Json.Object("""{"id":"w","name":"Team","workspace_id":"ws","role":"COMPLETE_ONLY"}""")), .. more]);

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal("COMPLETE_ONLY", engine.Snapshot().Projects.Single(p => p.Id == "w").Role);
        Assert.Equal(0, engine.PendingCount);
    }

    /// <summary>
    /// Checks a change is refused, and that it left nothing behind: nothing queued, here or in the
    /// store, and the account as it was.
    /// </summary>
    /// <returns>The reason it gave</returns>
    private static string Refused(SyncEngine engine, InMemorySnapshotStore store, Action change)
    {
        var before = Held(engine);
        var queued = engine.Outbox.Count;

        var refused = Assert.Throws<NotPermittedException>(change);

        Assert.Equal(before, Held(engine));
        Assert.Equal(queued, engine.Outbox.Count);
        Assert.Equal(queued, store.Load().Outbox.Count);
        return refused.Message;
    }

    private static string Held(SyncEngine engine)
    {
        var snapshot = engine.Snapshot();
        return string.Join(
            "\n",
            snapshot.Items.Select(i => $"{i.Id} {i.Content} {i.ProjectId} {i.SectionId} {i.ParentId} {i.ChildOrder} {i.Completed}").Order()
                .Concat(snapshot.Sections.Select(s => $"{s.Id} {s.Name} {s.SectionOrder}").Order())
                .Concat(snapshot.Projects.Select(p => $"{p.Id} {p.Name} {p.Description}").Order())
                .Concat(snapshot.CommentCounts.Select(c => $"{c.Key} {c.Value}").Order()));
    }

    /// <summary>
    /// An account, "u", with "Home" and "Other" of its own and "Team" in a workspace it's a member of.
    /// "own" is in Home. In Team, "mine" is assigned to the account, "theirs" isn't, and "under" is a
    /// sub-task of "theirs".
    /// </summary>
    /// <param name="role">The account's role in Team</param>
    /// <param name="more">Anything else to say of Team, as JSON fields with a comma before them</param>
    /// <param name="api">The server, for a test that syncs</param>
    private static (SyncEngine Engine, InMemorySnapshotStore Store) Loaded(string role, string more = "", FakeApi? api = null)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("user", "user", """{"id":"u"}""");
        store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
        store.PutResource("projects", "home", """{"id":"home","name":"Home","child_order":1}""");
        store.PutResource("projects", "other", """{"id":"other","name":"Other","child_order":2}""");
        store.PutResource("projects", "w", $$"""{"id":"w","name":"Team","workspace_id":"ws","role":"{{role}}"{{more}}}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"First","project_id":"w","section_order":1}""");
        store.PutResource("sections", "s2", """{"id":"s2","name":"Second","project_id":"w","section_order":2}""");
        store.PutResource("items", "own", """{"id":"own","content":"Own","project_id":"home","child_order":1}""");
        store.PutResource("items", "mine", """{"id":"mine","content":"Mine","project_id":"w","responsible_uid":"u","child_order":1}""");
        store.PutResource("items", "theirs", """{"id":"theirs","content":"Theirs","project_id":"w","responsible_uid":"v","child_order":2}""");
        store.PutResource("items", "under", """{"id":"under","content":"Under","project_id":"w","parent_id":"theirs","child_order":1}""");
        store.PutResource("reminders", "r1", """{"id":"r1","item_id":"mine","type":"relative","minute_offset":10}""");
        store.PutResource("notes", "n1", """{"id":"n1","item_id":"theirs","content":"Hello"}""");
        store.PutResource("project_notes", "pn1", """{"id":"pn1","project_id":"w","content":"Hello"}""");

        var engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" });
        engine.Load();
        return (engine, store);
    }
}
