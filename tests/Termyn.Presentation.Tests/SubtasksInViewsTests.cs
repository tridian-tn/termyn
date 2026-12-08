using System.Text.Json.Nodes;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Today, Upcoming, a label or a filter showing the sub-tasks of the tasks it picks.
/// </summary>
public class SubtasksInViewsTests
{
    /// <summary>A Friday, so the days after it are named rather than numbered alike.</summary>
    private static readonly DateOnly Today = new(2026, 7, 31);

    private const string Tomorrow = "2026-08-01";
    private const string Sunday = "2026-08-02";
    private const string Monday = "2026-08-03";

    // ---- Which tasks are shown -----------------------------------------------------------------

    [Fact]
    public void Off_by_default_a_view_shows_only_the_tasks_it_picks()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));

        Assert.False(presenter.ShowingSubtasks);
        Assert.Equal(["Trip"], Shown(presenter));
        Assert.False(presenter.Rows[0].HasChildren);
    }

    [Fact]
    public void Today_shows_everything_under_a_task_due_today()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));

        Assert.True(presenter.SetShowSubtasks(true));

        Assert.Equal(["Trip", "  Pack", "    Socks"], Shown(presenter));
        Assert.Equal([false, true, true], presenter.Rows.Select(r => r.BroughtIn).ToArray());
    }

    [Fact]
    public void A_label_shows_everything_under_a_task_wearing_it()
    {
        var presenter = Opened(
            ViewSelection.OfLabel("fun"),
            Item("a", "Trip", label: "fun"),
            Item("b", "Pack", parent: "a"),
            Item("c", "Socks", parent: "b", label: "fun"),
            Item("d", "Tax"),
            Item("e", "Receipts", parent: "d"));

        Assert.Equal(["Trip", "Socks"], Shown(presenter));

        presenter.SetShowSubtasks(true);

        Assert.Equal(["Trip", "  Pack", "    Socks"], Shown(presenter));
    }

    [Fact]
    public void A_filter_shows_everything_under_a_task_it_matches()
    {
        var store = Store(Item("a", "Trip", priority: 4), Item("b", "Pack", parent: "a"), Item("c", "Tax"));
        store.PutResource("filters", "f", """{"id":"f","name":"Urgent","query":"p1","item_order":1}""");
        var presenter = Opened(ViewSelection.OfFilter("f"), store);

        presenter.SetShowSubtasks(true);

        Assert.Equal(["Trip", "  Pack"], Shown(presenter));
    }

    [Fact]
    public void A_filter_that_cannot_be_read_still_shows_nothing()
    {
        var store = Store(Item("a", "Trip"), Item("b", "Pack", parent: "a"));
        store.PutResource("filters", "f", """{"id":"f","name":"Broken","query":"((","item_order":1}""");
        var presenter = Opened(ViewSelection.OfFilter("f"), store);

        presenter.SetShowSubtasks(true);

        Assert.Empty(presenter.Rows);
    }

    [Fact]
    public void A_parent_is_not_brought_in_by_its_sub_task()
    {
        var presenter = Opened(
            ViewSelection.Of(SmartView.Today),
            Item("a", "Trip"),
            Item("b", "Pack", parent: "a", due: "2026-07-31"),
            Item("c", "Book", parent: "a"));

        presenter.SetShowSubtasks(true);

        Assert.Equal(["Pack"], Shown(presenter));
    }

    [Fact]
    public void A_finished_sub_task_is_not_brought_in()
    {
        var presenter = Opened(
            ViewSelection.Of(SmartView.Today),
            Item("a", "Trip", due: "2026-07-31"),
            Item("b", "Pack", parent: "a", done: true),
            Item("c", "Book", parent: "a"));

        presenter.SetShowSubtasks(true);

        Assert.Equal(["Trip", "  Book"], Shown(presenter));
    }

    [Fact]
    public void One_ticked_off_here_stays_under_its_parent_for_a_moment()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Upcoming), Family(Tomorrow));
        presenter.SetShowSubtasks(true);

        presenter.Complete("c");

        Assert.Equal(["Trip", "  Pack", "    Socks"], Shown(presenter)[1..]);
        Assert.True(presenter.Rows[^1].Completed);
    }

    [Fact]
    public void A_task_above_itself_in_the_data_is_still_shown()
    {
        var presenter = Opened(
            ViewSelection.Of(SmartView.Today),
            Item("a", "Trip", due: "2026-07-31"),
            Item("b", "Pack", parent: "a"),
            Item("x", "Loop", parent: "y", due: "2026-07-31"),
            Item("y", "Loop back", parent: "x"));

        presenter.SetShowSubtasks(true);

        Assert.Equal(["Trip", "  Pack", "Loop", "  Loop back"], Shown(presenter));
    }

    [Fact]
    public void The_sidebar_counts_what_the_view_picks_and_the_status_bar_what_is_shown()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));

        presenter.SetShowSubtasks(true);

        Assert.Equal(1, presenter.Sidebar.Single(n => n.View == SmartView.Today).Count);
        Assert.Equal(1, presenter.DueToday);
        Assert.StartsWith("3 tasks", presenter.Status);
    }

    // ---- Upcoming's days -----------------------------------------------------------------------

    [Fact]
    public void In_upcoming_a_sub_task_due_on_another_day_goes_under_that_day_alone()
    {
        using var british = new CultureScope("en-GB");
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Party", due: Monday),
            Item("b", "Venue", parent: "a", due: Tomorrow),
            Item("c", "Guests", parent: "a"),
            Item("d", "Cake", parent: "a", due: Monday));

        presenter.SetShowSubtasks(true);

        Assert.Equal(
            ["# 1 Aug · Tomorrow", "Venue", "# 3 Aug · Monday", "Party", "  Guests", "  Cake"],
            Shown(presenter));
    }

    [Theory]
    [InlineData("2026-07-01")]
    [InlineData("2026-07-31")]
    [InlineData("2026-09-01")]
    public void In_upcoming_a_sub_task_due_outside_the_week_ahead_stays_under_its_parent(string due)
    {
        using var british = new CultureScope("en-GB");
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Party", due: Monday),
            Item("b", "Venue", parent: "a", due: due));

        presenter.SetShowSubtasks(true);

        Assert.Equal(["# 3 Aug · Monday", "Party", "  Venue"], Shown(presenter));
    }

    [Fact]
    public void A_sub_task_on_its_own_day_brings_what_is_under_it()
    {
        using var british = new CultureScope("en-GB");
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Party", due: Monday),
            Item("b", "Venue", parent: "a", due: Tomorrow),
            Item("c", "Deposit", parent: "b"));

        presenter.SetShowSubtasks(true);

        Assert.Equal(["# 1 Aug · Tomorrow", "Venue", "  Deposit", "# 3 Aug · Monday", "Party"], Shown(presenter));
        Assert.False(presenter.Rows[^1].HasChildren);
    }

    [Fact]
    public void A_task_back_on_its_grandparents_day_does_not_take_the_next_sub_task()
    {
        using var british = new CultureScope("en-GB");
        // "Deposit" is due the same day as "Party", but its own parent is under another day. Put
        // down where it was found, it'd be above "Guests", which would then read as under it.
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Party", due: Monday),
            Item("b", "Venue", parent: "a", due: Tomorrow, order: 1),
            Item("c", "Deposit", parent: "b", due: Monday),
            Item("d", "Guests", parent: "a", order: 2));

        presenter.SetShowSubtasks(true);

        Assert.Equal(
            ["# 1 Aug · Tomorrow", "Venue", "# 3 Aug · Monday", "Party", "  Guests", "Deposit"],
            Shown(presenter));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sorted_a_day_is_in_order_whatever_is_due_above_its_tasks(bool subtasks)
    {
        using var british = new CultureScope("en-GB");
        // "Socks" and "Visa" are under "Trip", which sorts last. On Sunday they're tasks like any
        // other, and go where their own priorities put them.
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Trip", due: Monday, priority: 1),
            Item("b", "Pack", parent: "a", order: 1),
            Item("c", "Socks", parent: "b", due: Sunday, priority: 4),
            Item("d", "Visa", parent: "a", due: Sunday, priority: 3, order: 2),
            Item("e", "Other", due: Sunday, priority: 2));
        presenter.SetShowSubtasks(subtasks);

        presenter.SortBy(TaskColumn.Priority);

        Assert.Equal(["# 2 Aug · Sunday", "Socks", "Visa", "Other", "# 3 Aug · Monday", "Trip"], Shown(presenter).Where(r => r != "  Pack").ToArray());
    }

    // ---- Under a column's headings -------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sorted_a_group_is_in_order_whatever_its_tasks_are_under(bool subtasks)
    {
        // "Trip" sorts last by name, and "Apply" is under it but in a group it isn't in.
        var presenter = Opened(
            ViewSelection.Of(SmartView.Today),
            Item("a", "Trip", due: "2026-07-31", priority: 4),
            Item("b", "Apply", parent: "a", due: "2026-07-31", priority: 1),
            Item("c", "Bank", due: "2026-07-31", priority: 1));
        presenter.SetShowSubtasks(subtasks);
        presenter.GroupBy(TaskColumn.Priority);

        presenter.SortBy(TaskColumn.Content);

        Assert.Equal(["# Priority 1", "Trip", "# Priority 4", "Apply", "Bank"], Shown(presenter));
    }

    [Fact]
    public void Grouped_by_a_column_a_sub_task_stays_with_its_parent_unless_the_view_picks_it()
    {
        // "Pack" is priority 2 but isn't due today, so it isn't in the view for its own sake.
        // "Book" is, and it goes under its own priority.
        var presenter = Opened(
            ViewSelection.Of(SmartView.Today),
            Item("a", "Trip", due: "2026-07-31", priority: 4),
            Item("b", "Pack", parent: "a", priority: 3, order: 1),
            Item("c", "Book", parent: "a", due: "2026-07-31", priority: 1, order: 2),
            Item("d", "Visa", parent: "a", due: "2026-07-31", priority: 4, order: 3));
        presenter.SetShowSubtasks(true);

        presenter.GroupBy(TaskColumn.Priority);

        Assert.Equal(["# Priority 1", "Trip", "  Pack", "  Visa", "# Priority 4", "Book"], Shown(presenter));
    }

    [Fact]
    public void Grouped_by_label_a_task_brings_its_sub_tasks_under_each_of_its_labels()
    {
        var presenter = Opened(
            ViewSelection.Of(SmartView.Today),
            Item("a", "Trip", due: "2026-07-31", labels: ["fun", "money"]),
            Item("b", "Pack", parent: "a", order: 1),
            Item("c", "Book", parent: "a", due: "2026-07-31", label: "money", order: 2));
        presenter.SetShowSubtasks(true);

        presenter.GroupBy(TaskColumn.Labels);

        Assert.Equal(["# fun", "Trip", "  Pack", "# money", "Trip", "  Pack", "  Book"], Shown(presenter));
        Assert.StartsWith("3 tasks", presenter.Status);
    }

    [Fact]
    public void Grouped_by_label_a_sub_task_with_none_goes_under_no_labels_with_its_parent()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));
        presenter.SetShowSubtasks(true);

        presenter.GroupBy(TaskColumn.Labels);

        Assert.Equal(["# No labels", "Trip", "  Pack", "    Socks"], Shown(presenter));
    }

    [Fact]
    public void Folding_a_task_under_a_day_leaves_the_next_heading_showing()
    {
        using var british = new CultureScope("en-GB");
        // The column's headings are indented under the day's, so by depth alone the second looks
        // like something under "Trip".
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Trip", due: Tomorrow, priority: 4),
            Item("b", "Pack", parent: "a"),
            Item("c", "Tax", due: Tomorrow, priority: 1));
        presenter.SetShowSubtasks(true);
        presenter.GroupBy(TaskColumn.Priority);

        presenter.SetCollapsed("a", collapsed: true);

        Assert.Equal(
            ["# 1 Aug · Tomorrow", "  # Priority 1", "Trip", "  # Priority 4", "Tax"],
            Shown(presenter));
    }

    // ---- Folding -------------------------------------------------------------------------------

    [Fact]
    public void Folding_in_upcoming_hides_what_is_under_the_task_and_nothing_on_other_days()
    {
        using var british = new CultureScope("en-GB");
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Party", due: Tomorrow),
            Item("b", "Guests", parent: "a"),
            Item("c", "Venue", parent: "a", due: Sunday));
        presenter.SetShowSubtasks(true);
        Assert.True(presenter.CanCollapseAll);

        Assert.True(presenter.FoldAll(collapsed: true));

        Assert.Equal(["# 1 Aug · Tomorrow", "Party", "# 2 Aug · Sunday", "Venue"], Shown(presenter));
        Assert.True(presenter.Rows[1].Collapsed);
        Assert.False(presenter.CanCollapseAll);
        Assert.True(presenter.CanExpandAll);
        Assert.Equal("a", presenter.NearestShown("b"));
    }

    [Fact]
    public void A_fold_made_in_the_project_does_not_hide_a_task_the_view_picks()
    {
        using var british = new CultureScope("en-GB");
        var presenter = Opened(
            ViewSelection.OfProject("p"),
            Item("a", "Party", due: Tomorrow),
            Item("b", "Guests", parent: "a", order: 1),
            Item("c", "Cake", parent: "a", due: Tomorrow, order: 2));
        presenter.SetCollapsed("a", collapsed: true);
        Assert.Equal(["Party"], Shown(presenter));

        presenter.Select(ViewSelection.Of(SmartView.Upcoming));
        presenter.SetShowSubtasks(true);

        Assert.Equal(["# 1 Aug · Tomorrow", "Party", "  Cake"], Shown(presenter));
    }

    [Fact]
    public void A_task_the_view_picks_comes_out_from_under_a_hidden_one_with_what_it_brought()
    {
        var presenter = Opened(
            ViewSelection.OfLabel("fun"),
            Item("a", "Trip", label: "fun"),
            Item("b", "Pack", parent: "a", order: 1),
            Item("c", "Socks", parent: "b", label: "fun"),
            Item("d", "Wool ones", parent: "c"),
            Item("e", "Book", parent: "a", order: 2));
        presenter.SetShowSubtasks(true);

        presenter.SetCollapsed("a", collapsed: true);

        Assert.Equal(["Trip", "  Socks", "    Wool ones"], Shown(presenter));

        // And "Socks" has a fold of its own.
        presenter.SetCollapsed("c", collapsed: true);

        Assert.Equal(["Trip", "  Socks"], Shown(presenter));
    }

    [Fact]
    public void A_task_with_only_picked_ones_under_it_has_nothing_to_fold()
    {
        var presenter = Opened(
            ViewSelection.OfLabel("fun"),
            Item("a", "Trip", label: "fun"),
            Item("b", "Pack", parent: "a", label: "fun"));
        presenter.SetShowSubtasks(true);

        Assert.Equal(["Trip", "  Pack"], Shown(presenter));
        Assert.All(presenter.Rows, r => Assert.False(r.HasChildren));
        Assert.False(presenter.CanCollapseAll);
    }

    [Fact]
    public void Once_they_stop_showing_a_sub_tasks_place_is_taken_by_the_task_that_brought_it()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));
        presenter.SetShowSubtasks(true);

        presenter.SetShowSubtasks(false);

        Assert.Equal("a", presenter.NearestShown("c"));
    }

    [Fact]
    public void There_is_nothing_to_fold_when_the_only_sub_task_is_on_another_day()
    {
        var presenter = Opened(
            ViewSelection.Of(SmartView.Upcoming),
            Item("a", "Party", due: Tomorrow),
            Item("b", "Venue", parent: "a", due: Sunday));
        presenter.SetShowSubtasks(true);

        Assert.False(presenter.CanCollapseAll);
        Assert.False(presenter.FoldAll(collapsed: true));
        Assert.Empty(presenter.CollapsedTasks);
    }

    // ---- The setting ---------------------------------------------------------------------------

    [Fact]
    public void Each_view_keeps_its_own()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));
        presenter.SetShowSubtasks(true);

        presenter.Select(ViewSelection.Of(SmartView.Upcoming));
        Assert.False(presenter.ShowingSubtasks);

        presenter.Select(ViewSelection.Of(SmartView.Today));
        Assert.True(presenter.ShowingSubtasks);
        Assert.Equal([ViewSelection.Of(SmartView.Today).Key], presenter.SubtaskViews);
    }

    [Fact]
    public void Turned_off_again_the_view_goes_back_to_what_it_picks()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));
        presenter.SetShowSubtasks(true);

        Assert.False(presenter.SetShowSubtasks(true));
        Assert.True(presenter.SetShowSubtasks(false));

        Assert.Equal(["Trip"], Shown(presenter));
        Assert.Empty(presenter.SubtaskViews);
    }

    [Fact]
    public void Put_back_from_the_last_session_it_takes_effect()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));

        presenter.RestoreSubtaskViews([ViewSelection.Of(SmartView.Today).Key]);

        Assert.True(presenter.ShowingSubtasks);
        Assert.Equal(["Trip", "  Pack", "    Socks"], Shown(presenter));
    }

    [Fact]
    public void It_is_not_offered_where_every_sub_task_shows_anyway()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Inbox), Family("2026-07-31"));

        foreach (var view in new[] { ViewSelection.Of(SmartView.Inbox), ViewSelection.Of(SmartView.All), ViewSelection.OfProject("p") })
        {
            presenter.Select(view);

            Assert.False(presenter.CanShowSubtasks);
            Assert.False(presenter.SetShowSubtasks(true));
        }

        Assert.Empty(presenter.SubtaskViews);
    }

    [Fact]
    public void A_search_stays_flat_and_does_not_offer_it()
    {
        var presenter = Opened(ViewSelection.Of(SmartView.Today), Family("2026-07-31"));
        presenter.SetShowSubtasks(true);

        presenter.Search("p");

        Assert.False(presenter.CanShowSubtasks);
        Assert.Equal(["Trip", "Pack"], Shown(presenter).Where(r => r is "Trip" or "Pack").ToArray());
        Assert.All(presenter.Rows, r => Assert.Equal(0, r.Depth));

        presenter.Search(string.Empty);

        Assert.Equal(["Trip", "  Pack", "    Socks"], Shown(presenter));
    }

    [Fact]
    public void The_menu_entry_is_ticked_while_they_show_and_greyed_where_it_would_do_nothing()
    {
        var on = Commands.StateOf(AppCommand.ToggleSubtasks, new CommandContext(ShowingSubtasks: true, CanShowSubtasks: true));
        var off = Commands.StateOf(AppCommand.ToggleSubtasks, new CommandContext(CanShowSubtasks: true));
        var elsewhere = Commands.StateOf(AppCommand.ToggleSubtasks, CommandContext.Empty);

        Assert.Equal("Sub-tasks", on.Label);
        Assert.Equal((true, true), (on.Enabled, on.Checked));
        Assert.Equal((true, false), (off.Enabled, off.Checked));
        Assert.Equal((false, false), (elsewhere.Enabled, elsewhere.Checked));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>What's on screen, each row indented by its depth and a heading marked with a hash.</summary>
    private static string[] Shown(MainPresenter presenter)
        => presenter.Rows.Select(r => new string(' ', r.Depth * 2) + (r.IsHeading ? "# " : string.Empty) + r.Content).ToArray();

    /// <summary>"Trip" due on a day, "Pack" under it and "Socks" under that, neither of them dated.</summary>
    private static (string Id, string Json)[] Family(string due)
        => [Item("a", "Trip", due: due), Item("b", "Pack", parent: "a"), Item("c", "Socks", parent: "b")];

    /// <summary>A task in project "p". Todoist numbers its priorities the other way round, so 4 is priority 1.</summary>
    private static (string Id, string Json) Item(
        string id,
        string content,
        string? due = null,
        string? parent = null,
        int priority = 1,
        string? label = null,
        string[]? labels = null,
        int order = 0,
        bool done = false)
    {
        var item = new JsonObject
        {
            ["id"] = id,
            ["content"] = content,
            ["project_id"] = "p",
            ["priority"] = priority,
            ["child_order"] = order,
            ["checked"] = done,
            ["labels"] = new JsonArray((labels ?? (label is null ? [] : [label])).Select(l => (JsonNode)l).ToArray()),
        };

        if (parent is not null) item["parent_id"] = parent;
        if (due is not null) item["due"] = new JsonObject { ["date"] = due };

        return (id, item.ToJsonString());
    }

    private static InMemorySnapshotStore Store(params (string Id, string Json)[] items)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "inbox", """{"id":"inbox","name":"Inbox","is_inbox_project":true,"child_order":0}""");
        store.PutResource("projects", "p", """{"id":"p","name":"Work","child_order":1}""");
        store.PutResource("labels", "l1", """{"id":"l1","name":"fun","item_order":1}""");
        store.PutResource("labels", "l2", """{"id":"l2","name":"money","item_order":2}""");
        foreach (var (id, json) in items) store.PutResource("items", id, json);

        return store;
    }

    private static MainPresenter Opened(ViewSelection view, params (string Id, string Json)[] items) => Opened(view, Store(items));

    private static MainPresenter Opened(ViewSelection view, InMemorySnapshotStore store)
    {
        var clock = new FixedClock(Today);
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" }, clock);
        engine.Load();

        var presenter = new MainPresenter(engine, new QuickAddParser(clock), clock);
        presenter.Select(view);
        return presenter;
    }
}
