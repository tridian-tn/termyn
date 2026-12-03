using System.Globalization;
using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>Ordering the outline by a column, and getting back to the account's own order.</summary>
public class SortingTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    // ---- What a click asks for -----------------------------------------------------------------

    [Fact]
    public void A_first_click_orders_by_that_column_from_the_top()
        => Assert.Equal(new TaskSort(TaskColumn.Due), TaskSort.Default.Clicked(TaskColumn.Due));

    [Fact]
    public void Clicking_the_same_column_again_turns_it_round()
    {
        var once = TaskSort.Default.Clicked(TaskColumn.Due);
        var twice = once.Clicked(TaskColumn.Due);

        Assert.True(twice.Descending);
        Assert.Equal(TaskColumn.Due, twice.Column);

        // And a third time comes back up rather than falling out of the sort altogether: nothing
        // else on Windows undoes a sort on the third click, and the menu is the way back.
        Assert.Equal(once, twice.Clicked(TaskColumn.Due));
    }

    [Fact]
    public void Clicking_a_different_column_starts_at_the_top_of_that_one()
    {
        var descending = new TaskSort(TaskColumn.Due, Descending: true);

        Assert.Equal(new TaskSort(TaskColumn.Project), descending.Clicked(TaskColumn.Project));
    }

    // ---- The order it produces -----------------------------------------------------------------

    [Fact]
    public void The_outline_starts_in_the_account_order()
    {
        var presenter = Seeded();

        Assert.True(presenter.Sort.IsDefault);
        Assert.Equal(["Beta", "Zulu sub", "Alpha sub", "Alpha"], Contents(presenter));
    }

    [Fact]
    public void Sorting_orders_the_top_level_and_each_set_of_sub_tasks_within_it()
    {
        var presenter = Seeded();

        presenter.SortBy(TaskColumn.Content);

        // Alpha before Beta at the top; Beta's own two in order beneath it, not ranked against the
        // whole list — "Alpha sub" sorts first of everything by name and still belongs to Beta.
        Assert.Equal(["Alpha", "Beta", "Alpha sub", "Zulu sub"], Contents(presenter));
    }

    [Fact]
    public void A_sort_leaves_the_nesting_where_it_was()
    {
        var presenter = Seeded();

        presenter.SortBy(TaskColumn.Content);

        Assert.Equal([0, 0, 1, 1], presenter.Rows.Select(r => r.Depth).ToArray());
    }

    [Fact]
    public void A_sub_task_stays_under_its_own_parent_however_the_column_points()
    {
        var presenter = Seeded();

        presenter.SortBy(TaskColumn.Content);
        presenter.SortBy(TaskColumn.Content);

        // Reversed at both levels, and the two sub-tasks still follow Beta rather than Alpha.
        Assert.Equal(["Beta", "Zulu sub", "Alpha sub", "Alpha"], Contents(presenter));
        Assert.Equal([0, 1, 1, 0], presenter.Rows.Select(r => r.Depth).ToArray());
    }

    [Fact]
    public void Sorting_by_priority_leads_with_the_most_urgent()
    {
        var presenter = new Fixture()
            .Task("a", "Middling", priority: 2)   // API 2 is P3
            .Task("b", "Urgent", priority: 4)     // API 4 is P1
            .Task("c", "Whenever", priority: 1)   // API 1 is P4
            .Presenter();

        presenter.SortBy(TaskColumn.Priority);

        Assert.Equal(["Urgent", "Middling", "Whenever"], Contents(presenter));
    }

    [Fact]
    public void Sorting_by_due_date_uses_the_day_it_falls_on_not_the_words_it_shows()
    {
        // A repeat reads "every Monday" in the column, which sorts nowhere near a Monday among a
        // list of dates. The day behind it is what the order is built on.
        var presenter = new Fixture()
            .Task("a", "Later", due: """{"date":"2026-09-01"}""")
            .Task("b", "Repeating", due: """{"date":"2026-08-01","string":"every Monday","is_recurring":true}""")
            .Task("c", "Soonest", due: """{"date":"2026-07-31"}""")
            .Presenter();

        presenter.SortBy(TaskColumn.Due);

        Assert.Equal(["Soonest", "Repeating", "Later"], Contents(presenter));
    }

    [Fact]
    public void An_undated_task_sits_at_the_bottom_whichever_way_the_column_points()
    {
        var presenter = new Fixture()
            .Task("a", "Undated")
            .Task("b", "Earlier", due: """{"date":"2026-07-31"}""")
            .Task("c", "Later", due: """{"date":"2026-09-01"}""")
            .Presenter();

        presenter.SortBy(TaskColumn.Due);
        Assert.Equal(["Earlier", "Later", "Undated"], Contents(presenter));

        // Undated is not "furthest away" — it isn't on the calendar at all, so turning the column
        // round must not lift it to the top.
        presenter.SortBy(TaskColumn.Due);
        Assert.Equal(["Later", "Earlier", "Undated"], Contents(presenter));
    }

    [Fact]
    public void A_task_with_no_labels_sits_at_the_bottom_of_a_label_sort()
    {
        var presenter = new Fixture()
            .Task("a", "Bare")
            .Task("b", "Tagged", labels: """["zebra"]""")
            .Presenter();

        presenter.SortBy(TaskColumn.Labels);
        Assert.Equal(["Tagged", "Bare"], Contents(presenter));

        presenter.SortBy(TaskColumn.Labels);
        Assert.Equal(["Tagged", "Bare"], Contents(presenter));
    }

    [Fact]
    public async Task Completed_tasks_stay_below_the_outstanding_ones()
    {
        // Sorting by priority is not a request to have last month's finished work back among this
        // week's, so the two groups are ordered but not mixed.
        var done = Json.Change(
            "items",
            "done",
            """{"id":"done","content":"Urgent and done","project_id":"p","priority":4,"checked":true,"completed_at":"2026-07-30T09:00:00Z"}""");

        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage([done], null),
        };

        var presenter = new Fixture().Task("a", "Whenever", priority: 1).Presenter(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.SortBy(TaskColumn.Priority);

        Assert.Equal(["Whenever", "Urgent and done"], Contents(presenter));
    }

    [Fact]
    public void Ties_come_out_the_same_way_twice()
    {
        // Everything in one project, so the column being sorted on says nothing about the order.
        var presenter = new Fixture()
            .Task("c", "Third")
            .Task("a", "First")
            .Task("b", "Second")
            .Presenter();

        presenter.SortBy(TaskColumn.Project);
        var once = Contents(presenter);

        presenter.SortBy(TaskColumn.Content);
        presenter.SortBy(TaskColumn.Project);

        Assert.Equal(once, Contents(presenter));
    }

    // ---- The columns that start hidden ---------------------------------------------------------

    [Fact]
    public void A_row_carries_the_name_of_its_section()
    {
        var presenter = new Fixture()
            .Section("s1", "Next")
            .Task("a", "Filed", section: "s1")
            .Task("b", "Loose")
            .Presenter();

        Assert.Equal(["Next", string.Empty], presenter.Rows.Select(r => r.Section).ToArray());
    }

    [Fact]
    public void Sorting_by_section_puts_tasks_in_none_at_the_bottom()
    {
        var presenter = new Fixture()
            .Section("s1", "Zulu")
            .Section("s2", "Alpha")
            .Task("a", "Loose")
            .Task("b", "In zulu", section: "s1")
            .Task("c", "In alpha", section: "s2")
            .Presenter();

        presenter.SortBy(TaskColumn.Section);
        Assert.Equal(["In alpha", "In zulu", "Loose"], Contents(presenter));

        presenter.SortBy(TaskColumn.Section);
        Assert.Equal(["In zulu", "In alpha", "Loose"], Contents(presenter));
    }

    [Fact]
    public void A_row_shows_the_day_it_was_added()
    {
        var presenter = new Fixture()
            .Task("a", "This year", added: "2026-07-02T09:15:00Z")
            .Task("b", "Last year", added: "2025-12-30T09:15:00Z")
            .Task("c", "Unknown")
            .Presenter();

        var culture = CultureInfo.CurrentCulture;
        Assert.Equal(
            [DisplayDates.DayMonth(new DateOnly(2026, 7, 2), culture), DisplayDates.DayMonthYear(new DateOnly(2025, 12, 30), culture), string.Empty],
            presenter.Rows.Select(r => r.CreatedDate).ToArray());
    }

    [Fact]
    public void Sorting_by_created_goes_by_the_moment_not_the_day()
    {
        // Two on the same day, which the column writes the same: the one added first comes first.
        var presenter = new Fixture()
            .Task("a", "Undated")
            .Task("b", "Afternoon", added: "2026-07-02T15:00:00Z")
            .Task("c", "Morning", added: "2026-07-02T09:00:00Z")
            .Task("d", "Earlier", added: "2026-06-01T09:00:00Z")
            .Presenter();

        presenter.SortBy(TaskColumn.Created);
        Assert.Equal(["Earlier", "Morning", "Afternoon", "Undated"], Contents(presenter));

        presenter.SortBy(TaskColumn.Created);
        Assert.Equal(["Afternoon", "Morning", "Earlier", "Undated"], Contents(presenter));
    }

    [Fact]
    public async Task A_completed_row_shows_the_day_it_was_ticked_off_and_an_open_one_none()
    {
        var done = Json.Change(
            "items",
            "done",
            """{"id":"done","content":"Finished","project_id":"p","checked":true,"completed_at":"2026-07-30T09:00:00Z"}""");

        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage([done], null),
        };

        var presenter = new Fixture().Task("a", "Open").Presenter(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [string.Empty, DisplayDates.DayMonth(new DateOnly(2026, 7, 30), CultureInfo.CurrentCulture)],
            presenter.Rows.Select(r => r.CompletedDate).ToArray());
    }

    [Fact]
    public async Task A_task_ticked_off_here_and_not_yet_acked_sorts_as_the_latest_finished()
    {
        var done = Json.Change(
            "items",
            "done",
            """{"id":"done","content":"Yesterday's","project_id":"p","checked":true,"completed_at":"2026-07-30T09:00:00Z"}""");

        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage([done], null),
        };

        var clock = new FixedClock(Today);
        var presenter = new Fixture().Task("a", "Open").Task("b", "Just now").Presenter(api, clock);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        // Long enough that it's no longer kept where it stood, and has gone down among the rest.
        presenter.Complete("b");
        clock.Advance(TimeSpan.FromMinutes(1));
        presenter.DropTicked();

        presenter.SortBy(new TaskSort(TaskColumn.Completed, Descending: true));

        Assert.Equal(["Open", "Just now", "Yesterday's"], Contents(presenter));
        Assert.Equal(DisplayDates.DayMonth(Today, CultureInfo.CurrentCulture), presenter.Rows[1].CompletedDate);
    }

    [Fact]
    public async Task Tasks_ticked_off_offline_keep_the_moment_they_were_ticked()
    {
        // No sync answers, so neither tick is acked: a day on, each is still dated when it was
        // ticked off, and the later one is still the later.
        var clock = new FixedClock(Today);
        var presenter = new Fixture().Task("a", "First").Task("b", "Second").Presenter(new FakeApi(), clock);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        presenter.Complete("a");
        clock.Advance(TimeSpan.FromMinutes(10));
        presenter.Complete("b");
        clock.Advance(TimeSpan.FromMinutes(1));
        presenter.DropTicked();
        clock.Advance(TimeSpan.FromDays(1));

        presenter.SortBy(new TaskSort(TaskColumn.Completed, Descending: true));

        Assert.Equal(["Second", "First"], Contents(presenter));
        Assert.All(presenter.Rows, r => Assert.Equal(DisplayDates.DayMonth(Today, CultureInfo.CurrentCulture), r.CompletedDate));
    }

    [Theory]
    [InlineData("America/Los_Angeles", "2026-07-03T02:00:00Z", 2026, 7, 2)]
    [InlineData("America/Los_Angeles", "2026-01-01T03:00:00.791288Z", 2025, 12, 31)]
    [InlineData("Asia/Tokyo", "2026-07-02T20:00:00Z", 2026, 7, 3)]
    public async Task The_created_and_completed_days_are_the_account_s_not_utc(string zone, string at, int year, int month, int day)
    {
        var done = Json.Change(
            "items",
            "done",
            $$"""{"id":"done","content":"Finished","project_id":"p","checked":true,"completed_at":"{{at}}"}""");

        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage([done], null),
        };

        var presenter = new Fixture().Zone(zone).Task("a", "Added", added: at).Presenter(api);
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);

        // The year's only shown when the day it lands on in the account's zone isn't in this one.
        var date = new DateOnly(year, month, day);
        var culture = CultureInfo.CurrentCulture;
        var shown = year == Today.Year ? DisplayDates.DayMonth(date, culture) : DisplayDates.DayMonthYear(date, culture);

        Assert.Equal(shown, presenter.Rows.Single(r => r.Id == "a").CreatedDate);
        Assert.Equal(shown, presenter.Rows.Single(r => r.Id == "done").CompletedDate);
    }

    // ---- Getting back --------------------------------------------------------------------------

    [Fact]
    public void Clearing_the_sort_puts_the_tree_back_as_it_was()
    {
        var presenter = Seeded();
        var original = Contents(presenter);
        var depths = presenter.Rows.Select(r => r.Depth).ToArray();

        presenter.SortBy(TaskColumn.Content);
        Assert.True(presenter.ClearSort());

        Assert.Equal(original, Contents(presenter));
        Assert.Equal(depths, presenter.Rows.Select(r => r.Depth).ToArray());
        Assert.True(presenter.Sort.IsDefault);
    }

    [Fact]
    public void Clearing_a_sort_that_was_never_applied_changes_nothing()
        => Assert.False(Seeded().ClearSort());

    // ---- Naming the order outright, as the Mac's Sort By menu does -----------------------------

    [Fact]
    public void Naming_a_column_and_direction_orders_it_as_two_clicks_would()
    {
        var named = Seeded();
        Assert.True(named.SortBy(new TaskSort(TaskColumn.Priority, Descending: true)));

        var clicked = Seeded();
        clicked.SortBy(TaskColumn.Priority);
        clicked.SortBy(TaskColumn.Priority);

        Assert.Equal(clicked.Sort, named.Sort);
        Assert.Equal(Contents(clicked), Contents(named));
    }

    [Fact]
    public void Naming_the_order_already_in_use_changes_nothing()
    {
        var presenter = Seeded();
        presenter.SortBy(new TaskSort(TaskColumn.Due));

        Assert.False(presenter.SortBy(new TaskSort(TaskColumn.Due)));
        Assert.False(Seeded().SortBy(TaskSort.Default));
    }

    [Fact]
    public void Naming_no_column_is_the_account_order_whichever_way_it_points()
    {
        var presenter = Seeded();
        var original = Contents(presenter);
        presenter.SortBy(TaskColumn.Content);

        Assert.True(presenter.SortBy(new TaskSort(TaskColumn.None, Descending: true)));

        Assert.Equal(TaskSort.Default, presenter.Sort);
        Assert.Equal(original, Contents(presenter));
    }

    [Fact]
    public void A_sort_survives_a_sync_bringing_new_rows()
    {
        // The order is the user's, not the publish's: a background sync every 45 seconds must not
        // quietly put the outline back the way the account has it.
        var presenter = Seeded();
        presenter.SortBy(TaskColumn.Content);

        presenter.AddProject("Anything, to force a publish");

        Assert.Equal(TaskColumn.Content, presenter.Sort.Column);
        Assert.Equal(["Alpha", "Beta", "Alpha sub", "Zulu sub"], Contents(presenter));
    }

    [Fact]
    public void A_search_within_a_sorted_outline_stays_sorted()
    {
        var presenter = Seeded();
        presenter.SortBy(TaskColumn.Content);

        presenter.Search("a");

        Assert.Equal(Contents(presenter).OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase), Contents(presenter));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static string[] Contents(MainPresenter presenter)
        => presenter.Rows.Select(r => r.Content).ToArray();

    /// <summary>
    /// Tasks in one project, in the order they are written here — which is the account's own order,
    /// and so the one every sort has to be visibly different from.
    /// </summary>
    private sealed class Fixture
    {
        private readonly InMemorySnapshotStore _store = new();
        private int _order;

        public Fixture Task(
            string id,
            string content,
            int priority = 1,
            string? due = null,
            string? labels = null,
            string? parent = null,
            string? section = null,
            string? added = null)
        {
            var fields = new List<string>
            {
                $"\"id\":\"{id}\"",
                $"\"content\":\"{content}\"",
                "\"project_id\":\"p\"",
                $"\"priority\":{priority}",
                $"\"child_order\":{++_order}",
            };

            if (due is not null) fields.Add($"\"due\":{due}");
            if (labels is not null) fields.Add($"\"labels\":{labels}");
            if (parent is not null) fields.Add($"\"parent_id\":\"{parent}\"");
            if (section is not null) fields.Add($"\"section_id\":\"{section}\"");
            if (added is not null) fields.Add($"\"added_at\":\"{added}\"");

            _store.PutResource("items", id, "{" + string.Join(",", fields) + "}");
            return this;
        }

        /// <summary>Gives the account a timezone, which its dates are shown in.</summary>
        public Fixture Zone(string zone)
        {
            _store.PutResource("user", "user", $$$"""{"id":"u","tz_info":{"timezone":"{{{zone}}}"}}""");
            return this;
        }

        public Fixture Section(string id, string name)
        {
            _store.PutResource("sections", id, $$"""{"id":"{{id}}","name":"{{name}}","project_id":"p","section_order":1}""");
            return this;
        }

        /// <summary>A presenter over these tasks, showing all of them.</summary>
        public MainPresenter Presenter(FakeApi? api = null, FixedClock? clock = null)
        {
            clock ??= new FixedClock(Today);
            var engine = new SyncEngine(api ?? new FakeApi(), _store, new FakeSecrets { Stored = "tok" }, clock);
            engine.Load();

            var presenter = new MainPresenter(engine, new QuickAddParser(clock), clock);
            presenter.Select(ViewSelection.Of(SmartView.All));
            return presenter;
        }
    }

    /// <summary>
    /// Beta with two sub-tasks, then Alpha. Both levels are out of alphabetical order to begin
    /// with, so a sort that only reached the top level would be caught by it.
    /// </summary>
    private static MainPresenter Seeded() => new Fixture()
        .Task("b", "Beta")
        .Task("b2", "Zulu sub", parent: "b")
        .Task("b1", "Alpha sub", parent: "b")
        .Task("a", "Alpha")
        .Presenter();
}
