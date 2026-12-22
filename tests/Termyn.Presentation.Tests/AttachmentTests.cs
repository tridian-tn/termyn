using Termyn.Core.Api;
using Termyn.Core.Attachments;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>What the comments pane is told about a file, and what it can ask to be done with one.</summary>
public sealed class AttachmentTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 8, 14);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "termyn-attach-tests", Guid.NewGuid().ToString("N"));

    private readonly FakeApi _api = new() { FileBytes = [1, 2, 3, 4] };

    private readonly FakeSecrets _secrets = new() { Stored = "tok" };

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    // ---- How a file reads ------------------------------------------------------------------------

    [Theory]
    [InlineData(512, "agenda.pdf (512 B)")]
    [InlineData(2048, "agenda.pdf (2 KB)")]
    [InlineData(5 * 1024 * 1024, "agenda.pdf (5 MB)")]
    [InlineData(3L * 1024 * 1024 * 1024, "agenda.pdf (3 GB)")]
    public void A_file_is_named_with_its_size_as_somebody_would_say_it(long bytes, string expected)
    {
        var row = new CommentRow("n1", "see attached", "12 Aug", new FileAttachment("agenda.pdf", bytes, "application/pdf", "https://x/a", false));

        Assert.Equal(expected, row.AttachmentLabel);
    }

    [Fact]
    public void A_size_between_two_whole_units_keeps_a_decimal_place()
    {
        using var culture = new CultureScope("en-GB");

        var row = new CommentRow("n1", "see attached", "12 Aug", new FileAttachment("agenda.pdf", 1536, "application/pdf", "https://x/a", false));

        Assert.Equal("agenda.pdf (1.5 KB)", row.AttachmentLabel);
    }

    [Fact]
    public void One_still_being_processed_says_so_rather_than_giving_a_size()
    {
        var row = new CommentRow("n1", string.Empty, "12 Aug", new FileAttachment("agenda.pdf", 0, string.Empty, string.Empty, true));

        Assert.Equal("agenda.pdf (still processing)", row.AttachmentLabel);
    }

    [Fact]
    public void A_comment_with_no_file_has_nothing_to_say_about_one()
        => Assert.Null(new CommentRow("n1", "words only", "12 Aug", null).AttachmentLabel);

    [Fact]
    public void A_file_reaches_the_pane_from_the_account()
    {
        var presenter = Seeded((
            "notes",
            "n1",
            """{"id":"n1","item_id":"i1","content":"see attached","file_attachment":{"file_name":"a.pdf","file_size":2048,"file_url":"https://files/a","upload_state":"completed"}}"""));

        var row = Assert.Single(presenter.CommentsOn("i1"));
        Assert.Equal("a.pdf", row.Attachment!.FileName);
        Assert.Equal(2048, row.Attachment.FileSize);
        Assert.False(row.Attachment.Pending);
    }

    [Fact]
    public void An_attachment_from_outside_todoist_is_not_read_as_still_processing()
    {
        // Nothing uploaded it, so there is no upload_state on it at all. Reading "not completed" as
        // "not ready" would leave it marked as processing for ever and refuse to open it.
        var presenter = Seeded((
            "notes",
            "n1",
            """{"id":"n1","item_id":"i1","content":"","file_attachment":{"file_name":"a.pdf","file_url":"https://elsewhere/a"}}"""));

        Assert.False(Assert.Single(presenter.CommentsOn("i1")).Attachment!.Pending);
    }

    // ---- Plan limits -----------------------------------------------------------------------------

    [Fact]
    public void A_file_over_what_the_plan_takes_is_refused_before_anything_is_sent()
    {
        var presenter = Seeded(planLimits: """{"current":{"plan_name":"free","upload_limit_mb":5}}""");

        Assert.Null(presenter.UploadRefusal("i1", "a.pdf", 5 * Mb));
        Assert.Equal("a.pdf is 6 MB, and this Todoist plan takes files up to 5 MB.", presenter.UploadRefusal("i1", "a.pdf", 6 * Mb));
    }

    [Theory]
    [InlineData((5 * Mb) + 1, "5.1")]
    [InlineData((5 * Mb) + (Mb / 2), "5.5")]
    public void A_file_only_just_over_isnt_said_to_be_the_limits_own_size(long bytes, string size)
    {
        var presenter = Seeded(planLimits: """{"current":{"plan_name":"free","upload_limit_mb":5}}""");

        using var _ = new CultureScope("en-GB");
        Assert.Equal($"a.pdf is {size} MB, and this Todoist plan takes files up to 5 MB.", presenter.UploadRefusal("i1", "a.pdf", bytes));
    }

    [Theory]
    [InlineData("i2")]
    [InlineData("w1")]
    public void A_workspace_project_takes_files_up_to_its_workspaces_limit_and_not_the_accounts(string owner)
    {
        var presenter = Seeded(ProPlan, resources: InWorkspace("""{"current":{"upload_limit_mb":5},"next":{"upload_limit_mb":100}}"""));

        Assert.Null(presenter.UploadRefusal(owner, "a.pdf", 5 * Mb));
        Assert.Equal("a.pdf is 6 MB, and this project's workspace takes files up to 5 MB.", presenter.UploadRefusal(owner, "a.pdf", 6 * Mb));

        // The account's own project, beside it, still goes by the account's plan.
        Assert.Null(presenter.UploadRefusal("i1", "a.pdf", 25 * Mb));
    }

    [Fact]
    public void A_workspace_on_a_bigger_plan_takes_more_than_the_account_does()
    {
        var presenter = Seeded("""{"current":{"plan_name":"free","upload_limit_mb":5}}""", resources: InWorkspace("""{"current":{"upload_limit_mb":100}}"""));

        Assert.Null(presenter.UploadRefusal("i2", "a.pdf", 50 * Mb));
        Assert.NotNull(presenter.UploadRefusal("i1", "a.pdf", 50 * Mb));
    }

    [Fact]
    public void A_workspace_that_hasnt_said_its_limit_isnt_held_to_the_accounts()
    {
        // The account's could be too low as easily as too high, so the server's left to answer.
        var unsaid = Seeded(ProPlan, resources: InWorkspace(limits: null));
        var unheld = Seeded(ProPlan, resources: InWorkspace(limits: null)[1..]);

        Assert.Null(unsaid.UploadRefusal("i2", "a.pdf", 500 * Mb));
        Assert.Null(unheld.UploadRefusal("i2", "a.pdf", 500 * Mb));
    }

    [Fact]
    public void Not_knowing_the_limit_lets_the_server_be_the_one_to_refuse()
    {
        // Unlike reminders, where not knowing has to count as not allowed. Refusing every upload
        // until the first sync lands would make attachments unusable on a fresh install.
        var presenter = Seeded();

        Assert.Null(presenter.UploadRefusal("i1", "a.pdf", 500 * Mb));
    }

    // ---- Fetching --------------------------------------------------------------------------------

    [Fact]
    public async Task A_file_is_fetched_and_then_held()
    {
        var presenter = Seeded();
        var file = new FileAttachment("a.pdf", 4, "application/pdf", "https://files/a", false);

        Assert.False(presenter.IsAttachmentHeld(file));

        var result = await presenter.FetchAttachmentAsync(file, ct: TestContext.Current.CancellationToken);

        Assert.Equal(FetchOutcome.Ready, result.Outcome);
        Assert.True(presenter.IsAttachmentHeld(file));
    }

    [Fact]
    public async Task Without_a_download_folder_the_pane_is_told_so_rather_than_left_waiting()
    {
        // A presenter built without a fetcher — which is how most of the tests here run.
        var presenter = Seeded(withFetcher: false);

        var file = new FileAttachment("a.pdf", 4, string.Empty, "https://files/a", false);
        var fetched = await presenter.FetchAttachmentAsync(file, ct: TestContext.Current.CancellationToken);
        var saved = await presenter.SaveAttachmentAsync(file, _directory, ct: TestContext.Current.CancellationToken);

        Assert.Equal(FetchOutcome.Failed, fetched.Outcome);
        Assert.Equal("Downloads aren't available in this window.", fetched.Message);
        Assert.Equal(FetchOutcome.Failed, saved.Outcome);
        Assert.Equal("Downloads aren't available in this window.", saved.Message);
    }

    [Fact]
    public void Nothing_is_held_when_there_is_no_file_to_hold()
        => Assert.False(Seeded().IsAttachmentHeld(null));

    // ---- Taking a file off ---------------------------------------------------------------------------

    [Fact]
    public async Task Taking_a_file_off_says_nothing_when_the_upload_goes_with_it()
    {
        var presenter = Seeded(WithFile);

        Assert.Null(await presenter.DetachFileAsync("n1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Taking_a_file_off_offline_says_the_upload_is_still_on_Todoist()
    {
        // The comment's change waits in the outbox like any other, but Todoist has no command for
        // deleting an upload, so that half needs the connection there and then.
        var presenter = Seeded(WithFile);
        _api.TransferThrow = new TodoistNetworkException("no route");

        var said = await presenter.DetachFileAsync("n1", TestContext.Current.CancellationToken);

        Assert.Equal("The file was taken off the comment, but Todoist couldn't be reached to delete the upload itself.", said);
        Assert.Null(Assert.Single(presenter.CommentsOn("i1")).Attachment);
    }

    [Fact]
    public async Task Taking_a_file_off_while_the_token_is_out_of_reach_leaves_it_on_to_try_again()
    {
        // Taken off first, the comment had let go of the upload by the time its delete found the
        // token out of reach, and the file was left on Todoist with nothing to try again from.
        var presenter = Seeded(WithFile);
        _secrets.Unreachable = true;

        var thrown = await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.DetachFileAsync("n1", TestContext.Current.CancellationToken));

        Assert.True(thrown.Unreachable);
        Assert.NotNull(Assert.Single(presenter.CommentsOn("i1")).Attachment);
        Assert.Empty(_api.DeletedUploads);
    }

    // ---- Emptying the cache -----------------------------------------------------------------------

    [Fact]
    public async Task Clearing_the_downloads_takes_them_all()
    {
        var presenter = Seeded();
        await presenter.FetchAttachmentAsync(new FileAttachment("a.pdf", 4, string.Empty, "https://files/a", false), ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, presenter.ClearDownloads());
        Assert.Equal(0, presenter.ClearDownloads());
    }

    [Fact]
    public async Task Tightening_the_caps_sweeps_at_once_rather_than_at_the_next_start()
    {
        var presenter = Seeded();
        await presenter.FetchAttachmentAsync(new FileAttachment("a.pdf", 4, string.Empty, "https://files/a", false), ct: TestContext.Current.CancellationToken);

        presenter.SetDownloadLimits(new CacheLimits(1, TimeSpan.FromDays(14)));

        Assert.False(presenter.IsAttachmentHeld(new FileAttachment("a.pdf", 4, string.Empty, "https://files/a", false)));
    }

    // ---- Setup ------------------------------------------------------------------------------------

    private const long Mb = 1024 * 1024;

    private const string ProPlan = """{"current":{"plan_name":"pro","upload_limit_mb":25}}""";

    /// <summary>A workspace, with a project of its own and a task in it.</summary>
    /// <param name="limits">What the workspace says its limits are, or null for one that says nothing</param>
    private static (string Type, string Id, string Json)[] InWorkspace(string? limits) =>
    [
        ("workspaces", "ws1", limits is null ? """{"id":"ws1","name":"Team"}""" : $$"""{"id":"ws1","name":"Team","limits":{{limits}}}"""),
        ("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}"""),
        ("items", "i2", """{"id":"i2","content":"Plan it","project_id":"w1"}"""),
    ];

    /// <summary>A comment on the task with an uploaded file on it.</summary>
    private static readonly (string Type, string Id, string Json) WithFile = (
        "notes",
        "n1",
        """{"id":"n1","item_id":"i1","content":"see attached","file_attachment":{"file_name":"a.pdf","file_size":2048,"file_url":"https://files/a","upload_state":"completed"}}""");

    private MainPresenter Seeded(
        params (string Type, string Id, string Json)[] resources)
        => Seeded(null, true, resources);

    private MainPresenter Seeded(string? planLimits = null, bool withFetcher = true, params (string Type, string Id, string Json)[] resources)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("items", "i1", """{"id":"i1","content":"Write it up","project_id":"p1"}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Home"}""");

        if (planLimits is not null)
            store.PutResource("user_plan_limits", "user_plan_limits", planLimits);

        foreach (var (type, id, json) in resources)
            store.PutResource(type, id, json);

        var engine = new SyncEngine(_api, store, _secrets, new FixedClock(Today));
        engine.Load();

        var fetcher = withFetcher
            ? new AttachmentFetcher(_api, _secrets, new AttachmentCache(_directory))
            : null;

        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)), fetcher: fetcher);
        presenter.Select(ViewSelection.Of(SmartView.All));
        return presenter;
    }
}
