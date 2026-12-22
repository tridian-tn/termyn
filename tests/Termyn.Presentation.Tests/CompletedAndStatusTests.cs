using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Platform;
using Termyn.Core.Sync;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

public class CompletedViewTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    [Fact]
    public async Task Completed_tasks_are_hidden_until_they_are_asked_for()
    {
        var presenter = await Loaded(WithCompleted(Done("c1", "Book dentist")));

        Assert.False(presenter.ShowingCompleted);
        Assert.DoesNotContain(presenter.Rows, r => r.Id == "c1");
    }

    [Fact]
    public async Task Toggling_fetches_them_and_marks_them_as_done()
    {
        var api = WithCompleted(Done("c1", "Book dentist"));
        var presenter = await Loaded(api);

        Assert.True(await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken));

        Assert.True(presenter.ShowingCompleted);
        var row = Assert.Single(presenter.Rows, r => r.Id == "c1");
        Assert.True(row.Completed);
        Assert.Single(api.CompletedQueries, q => !q.ByDueDate);
    }

    [Fact]
    public async Task Toggling_again_while_they_are_on_their_way_turns_them_off()
    {
        // Ctrl+H twice, quickly. The second press used to start a second fetch rather than change
        // its mind, and both landed showing them.
        var api = new HeldCompleted(WithCompleted(Done("c1", "Book dentist")));
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)), new FixedClock(Today));
        presenter.Select(ViewSelection.Of(SmartView.All));

        var first = presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);
        Assert.True(presenter.FetchingCompleted);

        Assert.True(await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken));
        Assert.True(await first);

        Assert.False(presenter.FetchingCompleted);
        Assert.False(presenter.ShowingCompleted);
        Assert.DoesNotContain(presenter.Rows, r => r.Id == "c1");
        Assert.Equal(1, api.Fetches);
    }

    /// <summary>A server whose completed fetch waits until it's called off.</summary>
    private sealed class HeldCompleted(FakeApi inner) : ITodoistApi
    {
        public int Fetches;

        public async Task<CompletedPage> GetCompletedAsync(string token, CompletedQuery query, CancellationToken ct = default)
        {
            Fetches++;
            await Task.Delay(Timeout.Infinite, ct);
            return await inner.GetCompletedAsync(token, query, ct);
        }

        public Task<SyncResponse> SyncAsync(string token, string syncToken, IReadOnlyList<string> resourceTypes, IReadOnlyList<Command> commands, CancellationToken ct = default)
            => inner.SyncAsync(token, syncToken, resourceTypes, commands, ct);

        public Task<TokenProbe> ValidateTokenAsync(string token, CancellationToken ct = default) => inner.ValidateTokenAsync(token, ct);

        public Task DownloadAsync(string token, string fileUrl, Stream destination, IProgress<long>? progress = null, CancellationToken ct = default)
            => inner.DownloadAsync(token, fileUrl, destination, progress, ct);

        public Task<System.Text.Json.Nodes.JsonObject> UploadAsync(string token, Stream content, string fileName, string? projectId, CancellationToken ct = default)
            => inner.UploadAsync(token, content, fileName, projectId, ct);

        public Task DeleteUploadAsync(string token, string fileUrl, CancellationToken ct = default) => inner.DeleteUploadAsync(token, fileUrl, ct);
    }

    [Fact]
    public async Task Toggling_off_drops_them_without_another_round_trip()
    {
        var api = WithCompleted(Done("c1", "Book dentist"));
        var presenter = await Loaded(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.True(await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken));

        Assert.False(presenter.ShowingCompleted);
        Assert.DoesNotContain(presenter.Rows, r => r.Id == "c1");
        Assert.Single(api.CompletedQueries, q => !q.ByDueDate);
    }

    [Fact]
    public async Task Completed_tasks_come_after_the_active_ones_most_recent_first()
    {
        var api = WithCompleted(
            Done("old", "Older", "2026-07-01T09:00:00Z"),
            Done("new", "Newer", "2026-07-29T09:00:00Z"));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes = [Json.Change("items", "a", """{"id":"a","content":"Active"}""")],
        };
        var presenter = await Loaded(api);

        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["a", "new", "old"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task A_completed_task_is_only_shown_in_the_view_it_belongs_to()
    {
        var api = WithCompleted(
            Done("cw", "Work one", project: "p1"),
            Done("ch", "Home one", project: "p2"));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes =
            [
                Json.Change("projects", "p1", """{"id":"p1","name":"Work"}"""),
                Json.Change("projects", "p2", """{"id":"p2","name":"Home"}"""),
            ],
        };
        var presenter = await Loaded(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Select(ViewSelection.OfProject("p1"));

        // One account-wide fetch serves every view; which of them shows is decided locally.
        Assert.Equal(["cw"], presenter.Rows.Select(r => r.Id).ToArray());
        Assert.Single(api.CompletedQueries, q => !q.ByDueDate);
    }

    [Fact]
    public async Task Today_shows_only_the_completed_tasks_due_today()
    {
        // Today takes in overdue tasks, and its completed list used to take them in the same way,
        // so everything finished late in the last three months turned up under today's tasks.
        // Todoist's own Today drops an overdue task once it's done, even one done today.
        var api = WithCompleted(
            Done("due", "Due today", "2026-07-30T12:00:00Z", due: "2026-07-31"),
            Done("late", "Overdue, done today", "2026-07-31T12:00:00Z", due: "2026-07-28"),
            Done("old", "Overdue, done in May", "2026-05-09T12:00:00Z", due: "2026-05-02"));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes = [Json.Change("user", "user", """{"id":"u","tz_info":{"timezone":"UTC"}}""")],
        };
        var presenter = await Loaded(api);
        presenter.Select(ViewSelection.Of(SmartView.Today));

        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["due"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task Upcoming_shows_the_completed_tasks_due_in_the_week_ahead()
    {
        var api = WithCompleted(
            Done("soon", "Due tomorrow, done early", "2026-07-30T12:00:00Z", due: "2026-08-01"),
            Done("today", "Due today", "2026-07-30T12:00:00Z", due: "2026-07-31"),
            Done("later", "Due in a fortnight, done early", "2026-07-30T12:00:00Z", due: "2026-08-14"),
            Done("deadline", "No due date, deadline tomorrow", "2026-07-30T12:00:00Z", deadline: "2026-08-01"));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes = [Json.Change("user", "user", """{"id":"u","tz_info":{"timezone":"UTC"}}""")],
        };
        var presenter = await Loaded(api);
        presenter.Select(ViewSelection.Of(SmartView.Upcoming));

        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["soon"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task A_filter_asking_for_overdue_tasks_leaves_out_the_completed_ones()
    {
        // "today | overdue" is how Todoist suggests rebuilding the Today view as a filter, and it
        // listed every task finished late in the last three months.
        var api = WithCompleted(
            Done("due", "Due today", "2026-07-30T12:00:00Z", due: "2026-07-31"),
            Done("old", "Overdue, done in May", "2026-05-09T12:00:00Z", due: "2026-05-02"));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes =
            [
                Json.Change("user", "user", """{"id":"u","tz_info":{"timezone":"UTC"}}"""),
                Json.Change("filters", "f1", """{"id":"f1","name":"Today and late","query":"today | overdue"}"""),
                Json.Change("items", "a", """{"id":"a","content":"Still late","due":{"date":"2026-07-28"}}"""),
            ],
        };
        var presenter = await Loaded(api);
        presenter.Select(ViewSelection.OfFilter("f1"));

        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["a", "due"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task A_completed_task_reaches_a_label_view_too()
    {
        var api = WithCompleted(Json.Change("items", "c1", """{"id":"c1","content":"Done","checked":true,"labels":["urgent"]}"""));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes = [Json.Change("labels", "l1", """{"id":"l1","name":"urgent"}""")],
        };
        var presenter = await Loaded(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Select(ViewSelection.OfLabel("urgent"));

        Assert.Equal(["c1"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task Reopening_moves_it_back_among_the_active_tasks()
    {
        var presenter = await Loaded(WithCompleted(Done("c1", "Book dentist")));
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Reopen("c1");

        var row = Assert.Single(presenter.Rows, r => r.Id == "c1");
        Assert.False(row.Completed);
    }

    [Fact]
    public async Task A_fetch_that_cannot_be_made_leaves_the_toggle_off()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            CompletedThrow = new TodoistNetworkException("offline"),
        };
        var presenter = await Loaded(api);

        Assert.False(await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken));

        // Switched on and empty would read as "you have completed nothing".
        Assert.False(presenter.ShowingCompleted);
        Assert.True(presenter.IsOffline);
    }

    [Fact]
    public async Task A_fetch_says_whether_it_was_refused_or_couldnt_reach_Todoist()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            CompletedThrow = new TodoistRateLimitException("slow down", TimeSpan.FromSeconds(30)),
        };
        var presenter = await Loaded(api);

        Assert.Equal(CompletedToggle.RateLimited, await presenter.ShowOrHideCompletedAsync(TestContext.Current.CancellationToken));

        // Asked again while that pause still stands, and the network's gone now: it says so,
        // whatever the status left by the first one says.
        api.CompletedThrow = new TodoistNetworkException("offline");
        Assert.Equal(CompletedToggle.Offline, await presenter.ShowOrHideCompletedAsync(TestContext.Current.CancellationToken));

        api.CompletedThrow = null;
        Assert.Equal(CompletedToggle.Done, await presenter.ShowOrHideCompletedAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_fetch_Todoist_refuses_with_a_403_reads_as_refused_rather_than_offline()
    {
        // "Completed tasks need a connection" would send the user to check a network that's fine.
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            CompletedThrow = new TodoistNetworkException("no", 403),
        };
        var presenter = await Loaded(api);

        Assert.Equal(CompletedToggle.Refused, await presenter.ShowOrHideCompletedAsync(TestContext.Current.CancellationToken));
        Assert.False(presenter.ShowingCompleted);
        Assert.Equal(SyncState.Refused, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_truncated_history_says_so_in_the_status_line()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage([Done("c1", "One")], "more"),
        };
        var presenter = await Loaded(api);

        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.True(presenter.CompletedTruncated);
        Assert.Contains("most recent completed only", presenter.Status);
    }

    [Fact]
    public async Task Turning_it_off_takes_the_truncation_notice_with_it()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage([Done("c1", "One")], "more"),
        };
        var presenter = await Loaded(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.False(presenter.CompletedTruncated);
        Assert.DoesNotContain("most recent", presenter.Status);
    }

    [Fact]
    public async Task Searching_reaches_completed_tasks_once_they_are_loaded()
    {
        var presenter = await Loaded(WithCompleted(Done("c1", "Book dentist")));
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Search("dentist");

        Assert.Equal(["c1"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task A_task_ticked_off_here_goes_to_the_top_of_the_completed_list()
    {
        // It has no completed_at until the server acks, and it was finished a moment ago — so it
        // belongs above three months of history, not below it.
        var api = WithCompleted(Done("old", "Older", "2026-07-01T09:00:00Z"));
        api.Response = new SyncResponse
        {
            SyncToken = "s1",
            Changes = [Json.Change("items", "a", """{"id":"a","content":"Active"}""")],
        };
        var presenter = await Loaded(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Complete("a");

        Assert.Equal(["a", "old"], presenter.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task A_rejected_token_during_the_fetch_keeps_the_rows_and_asks_for_another()
    {
        // The account is held, read-only, for the next token, so the rows stay on screen.
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1", Changes = [Json.Change("items", "a", """{"id":"a","content":"Kept"}""")] },
            CompletedThrow = new TodoistAuthException("rejected"),
        };
        var presenter = await Loaded(api);
        Assert.NotEmpty(presenter.Rows);

        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken));

        Assert.NotEmpty(presenter.Rows);
        Assert.Equal(SyncState.ReconnectNeeded, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_rate_limited_fetch_is_not_reported_as_offline()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            CompletedThrow = new TodoistRateLimitException("slow down", TimeSpan.FromSeconds(30)),
        };
        var presenter = await Loaded(api);

        Assert.False(await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken));

        Assert.False(presenter.ShowingCompleted);
        Assert.False(presenter.IsOffline); // being refused is not being unreachable
        Assert.Equal(SyncState.Paused, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_sync_arriving_while_completed_are_shown_leaves_them_shown()
    {
        var api = WithCompleted(Done("c1", "Book dentist"));
        var presenter = await Loaded(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        api.Response = new SyncResponse
        {
            SyncToken = "s2",
            Changes = [Json.Change("items", "new", """{"id":"new","content":"Arrived"}""")],
        };
        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(presenter.ShowingCompleted);
        Assert.Contains(presenter.Rows, r => r.Id == "c1");
    }

    // ---- Helpers -----------------------------------------------------------------------------------

    private static async Task<MainPresenter> Loaded(FakeApi api)
    {
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)), new FixedClock(Today));
        presenter.Select(ViewSelection.Of(SmartView.All));
        await presenter.LoadAsync();
        return presenter;
    }

    private static FakeApi WithCompleted(params ResourceChange[] items) => new()
    {
        Response = new SyncResponse { SyncToken = "s1" },
        Completed = _ => new CompletedPage(items, null),
    };

    private static ResourceChange Done(string id, string content, string? at = null, string? project = null, string? due = null, string? deadline = null)
    {
        var fields = new List<string> { $"\"id\":\"{id}\"", $"\"content\":\"{content}\"", "\"checked\":true" };
        if (at is not null)
            fields.Add($"\"completed_at\":\"{at}\"");
        if (project is not null)
            fields.Add($"\"project_id\":\"{project}\"");
        if (due is not null)
            fields.Add($"\"due\":{{\"date\":\"{due}\"}}");
        if (deadline is not null)
            fields.Add($"\"deadline\":{{\"date\":\"{deadline}\"}}");
        return Json.Change("items", id, "{" + string.Join(",", fields) + "}");
    }
}

public class SyncStatusTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    [Fact]
    public void Nothing_synced_yet_says_so()
        => Assert.Equal("Not synced yet", new SyncStatus(SyncState.Never).Describe());

    [Fact]
    public void A_recent_sync_reads_in_the_coarsest_unit_that_says_something()
    {
        Assert.Equal("just now", SyncStatus.Ago(TimeSpan.FromSeconds(2)));
        Assert.Equal("12s ago", SyncStatus.Ago(TimeSpan.FromSeconds(12)));
        Assert.Equal("3m ago", SyncStatus.Ago(TimeSpan.FromMinutes(3.5)));
        Assert.Equal("2h ago", SyncStatus.Ago(TimeSpan.FromHours(2.5)));
        Assert.Equal("4d ago", SyncStatus.Ago(TimeSpan.FromDays(4.2)));
    }

    [Fact]
    public void A_clock_that_stepped_backwards_does_not_produce_a_negative_age()
        => Assert.Equal("just now", SyncStatus.Ago(TimeSpan.FromSeconds(-30)));

    [Fact]
    public void A_pause_counts_down_in_whole_seconds()
    {
        Assert.Equal("Paused (retry in 42s)", new SyncStatus(SyncState.Paused, RetryIn: TimeSpan.FromSeconds(42)).Describe());

        // Under a second is still a wait, so it rounds up rather than down to none.
        Assert.Equal("Paused (retry in 1s)", new SyncStatus(SyncState.Paused, RetryIn: TimeSpan.FromMilliseconds(200)).Describe());
    }

    [Fact]
    public void Outstanding_work_is_appended_to_whatever_the_state_is()
    {
        var status = new SyncStatus(SyncState.Offline, Pending: 3, Failed: 1);

        Assert.Equal("Offline (showing cached) · 3 pending · 1 failed", status.Describe());
    }

    [Fact]
    public async Task A_successful_sync_reports_how_long_ago_it_was()
    {
        var clock = new SteppableClock(Today);
        var presenter = Presenter(new FakeApi { Response = new SyncResponse { SyncToken = "s1" } }, clock);

        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(20));
        presenter.PublishStatus();

        Assert.Equal(SyncState.Synced, presenter.SyncStatus.State);
        Assert.Contains("Synced 20s ago", presenter.Status);
    }

    [Fact]
    public async Task A_sync_in_flight_says_so_and_then_stops_saying_it()
    {
        var clock = new SteppableClock(Today);
        var seen = new List<SyncState>();
        var api = new FakeApi { Response = new SyncResponse { SyncToken = "s1" } };
        var presenter = Presenter(api, clock);
        presenter.StatusChanged += () => seen.Add(presenter.SyncStatus.State);

        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal([SyncState.Syncing], seen);
        Assert.Equal(SyncState.Synced, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_rate_limit_pauses_for_as_long_as_the_server_asked()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistRateLimitException("slow down", TimeSpan.FromSeconds(30)) };
        var presenter = Presenter(api, clock);

        var outcome = await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromSeconds(30), outcome.PauseFor);
        Assert.False(outcome.MoreQueued);
        Assert.Equal(SyncState.Paused, presenter.SyncStatus.State);
        Assert.False(presenter.IsOffline); // being refused is not being unreachable
        Assert.Contains("Paused (retry in 30s)", presenter.Status);
    }

    [Fact]
    public async Task A_rate_limit_with_no_advice_backs_off_and_keeps_backing_off()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistRateLimitException("slow down", null) };
        var presenter = Presenter(api, clock);

        var first = (await presenter.SyncAsync(TestContext.Current.CancellationToken)).PauseFor!.Value;
        var second = (await presenter.SyncAsync(TestContext.Current.CancellationToken)).PauseFor!.Value;

        Assert.True(first >= TimeSpan.FromSeconds(2), $"first wait was {first}");
        Assert.True(second > first, $"{second} should be longer than {first}");
        Assert.True(second <= TimeSpan.FromSeconds(375), $"{second} is beyond the ceiling"); // 300s + 25% jitter
    }

    [Fact]
    public async Task A_sync_that_succeeds_clears_the_pause_and_the_backoff()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistRateLimitException("slow down", null) };
        var presenter = Presenter(api, clock);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        api.Throw = null;
        api.Response = new SyncResponse { SyncToken = "s1" };
        Assert.Null((await presenter.SyncAsync(TestContext.Current.CancellationToken)).PauseFor);

        // Back to the first step, not the third, so one bad patch doesn't punish the next one.
        api.Throw = new TodoistRateLimitException("slow down", null);
        Assert.True((await presenter.SyncAsync(TestContext.Current.CancellationToken)).PauseFor < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_rejected_token_says_reconnect_and_keeps_saying_it()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistAuthException("rejected") };
        var presenter = Presenter(api, clock);

        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(SyncState.ReconnectNeeded, presenter.SyncStatus.State);
        Assert.Contains("Reconnect needed", presenter.Status);
    }

    [Fact]
    public async Task Losing_the_network_reads_as_offline_rather_than_stale()
    {
        var clock = new SteppableClock(Today);
        var presenter = Presenter(new FakeApi { Throw = new TodoistNetworkException("offline") }, clock);

        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SyncState.Offline, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_403_that_isn_t_about_the_token_reads_as_refused_rather_than_offline()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistNetworkException("offline") };
        var presenter = Presenter(api, clock);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SyncState.Offline, presenter.SyncStatus.State);

        // Already offline when the refusal comes, which mustn't leave it saying offline.
        api.Throw = new TodoistNetworkException("no", 403);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SyncState.Refused, presenter.SyncStatus.State);

        // And back again once it's only the network.
        api.Throw = new TodoistNetworkException("offline");
        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SyncState.Offline, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_pause_that_has_elapsed_stops_reading_as_paused()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistRateLimitException("slow down", TimeSpan.FromSeconds(30)) };
        var presenter = Presenter(api, clock);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SyncState.Paused, presenter.SyncStatus.State);

        clock.Advance(TimeSpan.FromSeconds(31));
        presenter.PublishStatus();

        // Otherwise the bar sits on "Paused (retry in -412s)" until something else happens.
        Assert.NotEqual(SyncState.Paused, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_wait_the_server_asks_for_is_capped()
    {
        // Nothing wakes the loop out of a pause, so an unbounded Retry-After from a misbehaving proxy
        // would park sync — and F5 with it — for the rest of the session.
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistRateLimitException("slow down", TimeSpan.FromDays(40)) };
        var presenter = Presenter(api, clock);

        var outcome = await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromMinutes(5), outcome.PauseFor);
    }

    [Fact]
    public async Task A_retry_after_of_nothing_does_not_pause_the_loop()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistRateLimitException("slow down", TimeSpan.Zero) };
        var presenter = Presenter(api, clock);

        var outcome = await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.Zero, outcome.PauseFor);
        Assert.NotEqual(SyncState.Paused, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task Coming_back_from_offline_reads_as_synced()
    {
        var clock = new SteppableClock(Today);
        var api = new FakeApi { Throw = new TodoistNetworkException("offline") };
        var presenter = Presenter(api, clock);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SyncState.Offline, presenter.SyncStatus.State);

        api.Throw = null;
        api.Response = new SyncResponse { SyncToken = "s1" };
        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.False(presenter.IsOffline);
        Assert.Equal(SyncState.Synced, presenter.SyncStatus.State);
    }

    [Fact]
    public async Task A_status_only_refresh_changes_the_status_without_touching_the_rows()
    {
        var clock = new SteppableClock(Today);
        var presenter = Presenter(new FakeApi { Response = new SyncResponse { SyncToken = "s1" } }, clock);
        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        var rowPublishes = 0;
        presenter.RowsChanged += () => rowPublishes++;
        var statusPublishes = 0;
        presenter.StatusChanged += () => statusPublishes++;

        clock.Advance(TimeSpan.FromSeconds(20));
        presenter.PublishStatus();

        Assert.Equal(0, rowPublishes); // repainting the outline to change one word is the point of this
        Assert.Equal(1, statusPublishes);
        Assert.Contains("20s ago", presenter.Status);
    }

    private static MainPresenter Presenter(FakeApi api, IClock clock)
    {
        var engine = new SyncEngine(api, new InMemorySnapshotStore(), new FakeSecrets { Stored = "tok" }, clock);
        engine.Load();
        return new MainPresenter(engine, new QuickAddParser(clock), clock);
    }

    /// <summary>A clock that only moves when a test moves it, so "12s ago" is a fact rather than a race.</summary>
    private sealed class SteppableClock : IClock
    {
        private DateTimeOffset _now;

        public SteppableClock(DateOnly today) => _now = new DateTimeOffset(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        public DateOnly Today => DateOnly.FromDateTime(_now.UtcDateTime);

        public DateTimeOffset UtcNow => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
