using System.Text;
using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Sync;
using Termyn.TestSupport;

namespace Termyn.Core.Tests;

/// <summary>
/// Putting a file on a comment, and taking one off.
/// </summary>
/// <remarks>
/// The one write in Termyn that isn't purely a queued command. The upload has to finish before the
/// <c>note_add</c> that references it can be queued, because the command needs the url the upload
/// returns — so there is nothing to write down until the network has answered, and a failure has to
/// leave nothing behind.
/// </remarks>
public class AttachmentWriteTests
{
    private static readonly DateOnly Today = new(2026, 8, 14);

    private static Stream File(string content = "a file") => new MemoryStream(Encoding.UTF8.GetBytes(content));

    // ---- Adding ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_comment_with_a_file_carries_what_the_upload_gave_back()
    {
        var (engine, api) = Seeded();

        await engine.AddCommentWithFileAsync("i1", "here it is", File(), "agenda.pdf", TestContext.Current.CancellationToken);

        var comment = Assert.Single(engine.CommentsFor("i1"));
        Assert.Equal("here it is", comment.Content);
        Assert.Equal("agenda.pdf", comment.Attachment!.FileName);
        Assert.Equal("https://files.todoist.test/agenda.pdf", comment.Attachment.FileUrl);
        Assert.False(comment.Attachment.Pending);

        var args = Json.Object(Assert.Single(engine.Outbox).ArgsJson);
        Assert.Equal("note_add", Assert.Single(engine.Outbox).Type);
        Assert.NotNull(args["file_attachment"]);
    }

    [Fact]
    public async Task The_file_is_uploaded_before_the_command_is_queued()
    {
        // Not an ordering nicety: the command needs the url the upload returns, so there is nothing
        // to queue until it has answered.
        var (engine, api) = Seeded();

        await engine.AddCommentWithFileAsync("i1", string.Empty, File("the bytes"), "a.txt", TestContext.Current.CancellationToken);

        Assert.Equal("the bytes", Encoding.UTF8.GetString(Assert.Single(api.Uploaded)));
    }

    [Fact]
    public async Task A_file_on_its_own_with_nothing_said_is_allowed()
    {
        var (engine, _) = Seeded();

        await engine.AddCommentWithFileAsync("i1", string.Empty, File(), "agenda.pdf", TestContext.Current.CancellationToken);

        var comment = Assert.Single(engine.CommentsFor("i1"));
        Assert.Equal(string.Empty, comment.Content);
        Assert.Equal("agenda.pdf", comment.Attachment!.FileName);
    }

    [Fact]
    public async Task An_upload_called_off_as_it_comes_back_posts_nothing()
    {
        // Called off after the file had gone up but before the comment was queued: the window going,
        // or the account being let go of, with the engine about to hold another account's tasks.
        var (engine, api) = Seeded();
        using var stopping = new CancellationTokenSource();
        api.Upload = name =>
        {
            stopping.Cancel();
            return new JsonObject { ["file_name"] = name, ["file_url"] = $"https://files.todoist.test/{name}", ["upload_state"] = "completed" };
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.AddCommentWithFileAsync("i1", "here it is", File(), "agenda.pdf", stopping.Token));

        Assert.Empty(engine.CommentsFor("i1"));
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public async Task A_failed_upload_queues_nothing_at_all()
    {
        // A comment queued without its file would sync as one that quietly lost its attachment,
        // which is worse than one that never happened.
        var (engine, api) = Seeded();
        api.TransferThrow = new TodoistNetworkException("offline");

        await Assert.ThrowsAsync<TodoistNetworkException>(
            () => engine.AddCommentWithFileAsync("i1", "here it is", File(), "agenda.pdf", TestContext.Current.CancellationToken));

        Assert.Empty(engine.Outbox);
        Assert.Empty(engine.CommentsFor("i1"));
    }

    [Fact]
    public async Task Attaching_while_signed_out_is_refused_before_anything_is_sent()
    {
        var (engine, api) = Seeded(token: null);

        await Assert.ThrowsAsync<TodoistAuthException>(
            () => engine.AddCommentWithFileAsync("i1", "here it is", File(), "agenda.pdf", TestContext.Current.CancellationToken));

        Assert.Empty(api.Uploaded);
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public async Task A_task_deleted_while_the_upload_was_in_flight_queues_nothing()
    {
        // The upload happens outside the lock and can take a minute on a large file. The task it
        // was going on may not be there by the time it comes back.
        var (engine, api) = Seeded();
        api.Upload = name =>
        {
            engine.DeleteItem("i1");
            return new JsonObject { ["file_name"] = name, ["file_url"] = "https://files.todoist.test/x" };
        };

        var added = await engine.AddCommentWithFileAsync("i1", "here it is", File(), "agenda.pdf", TestContext.Current.CancellationToken);

        Assert.Null(added);
        Assert.DoesNotContain(engine.Outbox, c => c.Type == "note_add");
    }

    [Fact]
    public async Task Commenting_with_a_file_on_something_not_held_uploads_nothing()
    {
        var (engine, api) = Seeded();

        Assert.Null(await engine.AddCommentWithFileAsync("gone", "here it is", File(), "agenda.pdf", TestContext.Current.CancellationToken));
        Assert.Empty(api.Uploaded);
    }

    // ---- Whose plan limits it ---------------------------------------------------------------------

    [Theory]
    [InlineData("i2")]
    [InlineData("w1")]
    public async Task A_file_for_a_workspace_project_is_uploaded_naming_the_project(string owner)
    {
        // Todoist holds an upload to the account's own limit unless it's told the project.
        var (engine, api) = Seeded(InWorkspace);

        await engine.AddCommentWithFileAsync(owner, string.Empty, File(), "agenda.pdf", TestContext.Current.CancellationToken);

        Assert.Equal("w1", Assert.Single(api.UploadProjects));
    }

    [Fact]
    public async Task A_file_for_one_of_the_accounts_own_projects_names_none()
    {
        var (engine, api) = Seeded(InWorkspace);

        await engine.AddCommentWithFileAsync("i1", string.Empty, File(), "agenda.pdf", TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(api.UploadProjects));
    }

    // ---- Taking one off ---------------------------------------------------------------------------

    [Fact]
    public void Detaching_leaves_what_was_said()
    {
        var (engine, _) = Seeded((
            "notes",
            "n1",
            """{"id":"n1","item_id":"i1","content":"see attached","file_attachment":{"file_name":"a.pdf","file_url":"https://files.todoist.test/a"}}"""));

        Assert.True(engine.DetachFile("n1"));

        var comment = Assert.Single(engine.CommentsFor("i1"));
        Assert.Equal("see attached", comment.Content);
        Assert.Null(comment.Attachment);
    }

    [Fact]
    public void Detaching_sends_the_field_as_cleared_rather_than_leaving_it_out()
    {
        // A command that simply omits the field is a command that changes nothing — field-level
        // writes are a patch, so clearing has to be said explicitly.
        var (engine, _) = Seeded((
            "notes",
            "n1",
            """{"id":"n1","item_id":"i1","content":"see attached","file_attachment":{"file_name":"a.pdf","file_url":"https://files.todoist.test/a"}}"""));

        engine.DetachFile("n1");

        var args = Json.Object(Assert.Single(engine.Outbox).ArgsJson);
        Assert.True(args.ContainsKey("file_attachment"));
        Assert.Null(args["file_attachment"]);
    }

    [Fact]
    public void Detaching_from_a_comment_with_no_file_does_nothing()
    {
        var (engine, _) = Seeded(("notes", "n1", """{"id":"n1","item_id":"i1","content":"words only"}"""));

        Assert.False(engine.DetachFile("n1"));
        Assert.Empty(engine.Outbox);
    }

    /// <summary>A comment with an uploaded file on it.</summary>
    private static readonly (string Type, string Id, string Json) WithFile = (
        "notes",
        "n1",
        """{"id":"n1","item_id":"i1","content":"see attached","file_attachment":{"file_name":"a.pdf","file_url":"https://files.todoist.test/a"}}""");

    /// <summary>A server that gives every write the same verdict.</summary>
    private static Func<IReadOnlyList<Command>, SyncResponse> Answering(CommandResult verdict)
        => commands => new SyncResponse { SyncToken = "s1", SyncStatus = commands.ToDictionary(c => c.Uuid, _ => verdict) };

    private static readonly CommandResult Ok = new(true, null, null);

    [Fact]
    public async Task The_upload_goes_only_once_the_comments_change_has_been_accepted()
    {
        var (engine, api) = Seeded(WithFile);
        engine.DetachFile("n1");

        // No verdict on it yet, which isn't a yes.
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Empty(api.DeletedUploads);

        api.Next = Answering(new CommandResult(false, null, "busy") { HttpCode = 503 });
        _clock.Advance(TimeSpan.FromMinutes(10));
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Empty(api.DeletedUploads);

        api.Next = Answering(Ok);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["https://files.todoist.test/a"], api.DeletedUploads);

        // And once only.
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Single(api.DeletedUploads);
    }

    [Fact]
    public async Task A_refused_change_puts_the_file_back_and_its_upload_is_kept()
    {
        // Deleted straight away, as it was, the attachment came back with its file already gone.
        var store = new InMemorySnapshotStore();
        var (engine, api) = Seeded(store, WithFile);
        engine.DetachFile("n1");
        api.Next = Answering(new CommandResult(false, null, "not allowed") { HttpCode = 403 });

        for (var i = 0; i < 20 && engine.Outbox.Any(c => c.State == OutboxState.Pending); i++)
            await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(OutboxState.Failed, Assert.Single(engine.Outbox).State);
        Assert.NotNull(Assert.Single(engine.CommentsFor("i1")).Attachment);
        Assert.Empty(api.DeletedUploads);
        Assert.Single(store.Load().Resources, r => r.Type == "notes");
        Assert.DoesNotContain(store.Load().Resources, r => r.Id == "https://files.todoist.test/a");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restart_still_deletes_the_upload(bool accepted)
    {
        var store = new InMemorySnapshotStore();
        var (before, api) = Seeded(store, WithFile);
        before.DetachFile("n1");

        if (accepted)
        {
            // The change landed, and the connection went before the upload could.
            api.Next = Answering(Ok);
            api.TransferThrow = new TodoistNetworkException("no route");
            await before.SyncAsync(TestContext.Current.CancellationToken);
            Assert.Empty(before.Outbox);
        }

        var again = new FakeApi { Next = Answering(Ok) };
        var engine = new SyncEngine(again, store, new FakeSecrets(), _clock);
        engine.Load();
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["https://files.todoist.test/a"], again.DeletedUploads);
        Assert.DoesNotContain(store.Load().Resources, r => r.Id == "https://files.todoist.test/a");
    }

    [Fact]
    public async Task An_upload_that_couldnt_be_deleted_is_tried_again_later_and_the_sync_still_counts()
    {
        var (engine, api) = Seeded(WithFile);
        engine.DetachFile("n1");
        api.Next = Answering(Ok);
        api.TransferThrow = new TodoistNetworkException("busy", 503);

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Single(api.DeletedUploads);

        api.TransferThrow = null;
        _clock.Advance(TimeSpan.FromMinutes(1));
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, api.DeletedUploads.Count);
    }

    [Fact]
    public async Task An_upload_Todoist_wont_delete_isnt_asked_about_for_ever()
    {
        var (engine, api) = Seeded(WithFile);
        engine.DetachFile("n1");
        api.Next = Answering(Ok);
        api.TransferThrow = new TodoistNetworkException("no", 400);

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromHours(1));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Single(api.DeletedUploads);
    }

    [Fact]
    public async Task A_token_turned_away_at_the_upload_puts_the_account_on_hold_and_the_upload_goes_with_the_next_one()
    {
        var (engine, api) = Seeded(WithFile, ("user", "user", """{"id":"me"}"""));
        engine.DetachFile("n1");
        api.Next = Answering(Ok);
        api.TransferThrow = new TodoistAuthException("rejected");

        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Empty(engine.Outbox);
        Assert.True(engine.AwaitingToken);

        api.TransferThrow = null;
        engine.AcceptToken("fresh", "me");
        await engine.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, api.DeletedUploads.Count);
    }

    [Fact]
    public async Task Signing_out_forgets_an_upload_waiting_to_go()
    {
        var store = new InMemorySnapshotStore();
        var (engine, api) = Seeded(store, WithFile);
        engine.DetachFile("n1");
        api.Next = Answering(Ok);
        api.TransferThrow = new TodoistNetworkException("no route");
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        engine.SignOut();
        engine.AcceptToken("other", "somebody else");
        api.TransferThrow = null;
        api.DeletedUploads.Clear();
        _clock.Advance(TimeSpan.FromHours(1));
        await engine.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Empty(api.DeletedUploads);
        Assert.Empty(store.Load().Resources);
    }

    [Fact]
    public async Task Deleting_the_upload_itself_goes_straight_to_the_server()
    {
        // Todoist has no command for it, so the outbox has nowhere to put it — which makes it the
        // one write here that simply fails when there is no connection rather than waiting for one.
        var (engine, api) = Seeded();

        await engine.DeleteUploadAsync("https://files.todoist.test/a", TestContext.Current.CancellationToken);

        Assert.Equal("https://files.todoist.test/a", Assert.Single(api.DeletedUploads));
        Assert.Empty(engine.Outbox);
    }

    [Fact]
    public async Task Deleting_the_upload_offline_fails_rather_than_queueing()
    {
        var (engine, api) = Seeded();
        api.TransferThrow = new TodoistNetworkException("offline");

        await Assert.ThrowsAsync<TodoistNetworkException>(() => engine.DeleteUploadAsync("https://files.todoist.test/a", TestContext.Current.CancellationToken));

        Assert.Empty(engine.Outbox);
    }

    // ---- Setup ------------------------------------------------------------------------------------

    /// <summary>A workspace's project, and a task in it.</summary>
    private static readonly (string Type, string Id, string Json)[] InWorkspace =
    [
        ("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}"""),
        ("items", "i2", """{"id":"i2","content":"Plan it","project_id":"w1"}"""),
    ];

    private readonly FixedClock _clock = new(Today);

    private (SyncEngine Engine, FakeApi Api) Seeded(params (string Type, string Id, string Json)[] resources)
        => Seeded("tok", resources);

    private (SyncEngine Engine, FakeApi Api) Seeded(string? token, params (string Type, string Id, string Json)[] resources)
        => Seeded(new InMemorySnapshotStore(), token, resources);

    private (SyncEngine Engine, FakeApi Api) Seeded(InMemorySnapshotStore store, params (string Type, string Id, string Json)[] resources)
        => Seeded(store, "tok", resources);

    private (SyncEngine Engine, FakeApi Api) Seeded(InMemorySnapshotStore store, string? token, (string Type, string Id, string Json)[] resources)
    {
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up","project_id":"p1"}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Home"}""");

        foreach (var (type, id, json) in resources)
            store.PutResource(type, id, json);

        var api = new FakeApi();
        var engine = new SyncEngine(api, store, new FakeSecrets { Stored = token }, _clock);
        engine.Load();
        return (engine, api);
    }
}
