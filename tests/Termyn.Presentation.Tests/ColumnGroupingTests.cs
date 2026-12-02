using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// A view laid out under a heading for each value of a column, and under the section or day
/// headings it already has.
/// </summary>
public class ColumnGroupingTests
{
    /// <summary>A Friday, so the days after it are named rather than numbered alike.</summary>
    private static readonly DateOnly Today = new(2026, 7, 31);

    private static readonly string Work = ViewSelection.OfProject("p").Key;

    // ---- What's shown --------------------------------------------------------------------------

    [Fact]
    public void Off_by_default_a_view_is_not_grouped_by_any_column()
    {
        var presenter = InProject();

        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
        Assert.All(presenter.Rows, r => Assert.False(r.IsHeading));
    }

    [Fact]
    public void Grouped_by_priority_each_priority_is_headed_highest_first()
    {
        var presenter = InProject();

        Assert.True(presenter.GroupBy(TaskColumn.Priority));

        Assert.Equal(TaskColumn.Priority, presenter.GroupedBy);
        Assert.Equal(
            ["Priority 1", "Call bank", "Priority 2", "Oat milk", "Priority 4", "Buy milk", "File taxes"],
            Shown(presenter));
        Assert.Equal(
            [true, false, true, false, true, false, false],
            presenter.Rows.Select(r => r.IsHeading).ToArray());
    }

    [Fact]
    public void A_sub_task_goes_under_its_own_value_and_the_list_is_flat()
    {
        // "Oat milk" is under "Buy milk" in the project, but it's priority 2 to its parent's 4.
        var presenter = InProject();

        presenter.GroupBy(TaskColumn.Priority);

        Assert.All(presenter.Rows, r => Assert.Equal(0, r.Depth));
        Assert.All(presenter.Rows, r => Assert.False(r.HasChildren));
        Assert.False(presenter.CanCollapseAll);
        Assert.False(presenter.CanExpandAll);
    }

    [Fact]
    public void A_task_with_several_labels_shows_under_each_and_is_counted_once()
    {
        var presenter = InProject();

        presenter.GroupBy(TaskColumn.Labels);

        Assert.Equal(
            ["errand", "Buy milk", "phone", "Call bank", "Buy milk", "No labels", "Oat milk", "File taxes"],
            Shown(presenter));
        Assert.StartsWith("4 tasks", presenter.Status);
    }

    [Fact]
    public void Grouped_by_due_date_the_days_come_in_order_and_undated_last()
    {
        using var british = new CultureScope("en-GB");
        var presenter = InProject();

        presenter.GroupBy(TaskColumn.Due);

        Assert.Equal(
            ["1 Aug · Tomorrow", "Call bank", "Buy milk", "No due date", "Oat milk", "File taxes"],
            Shown(presenter));
    }

    [Fact]
    public void A_deadline_in_another_year_names_the_year()
    {
        using var british = new CultureScope("en-GB");
        var presenter = InProject();

        presenter.GroupBy(TaskColumn.Deadline);

        var headings = presenter.Rows.Where(r => r.IsHeading).Select(r => r.Content).ToArray();

        Assert.Equal(3, headings.Length);
        Assert.Equal("3 Aug · Monday", headings[0]);
        Assert.Contains("2027", headings[1], StringComparison.Ordinal);
        Assert.Equal("No deadline", headings[2]);
    }

    [Fact]
    public void Grouped_by_project_each_project_is_headed()
    {
        var presenter = NewPresenter(Store());
        presenter.Select(ViewSelection.Of(SmartView.All));

        presenter.GroupBy(TaskColumn.Project);

        var headings = presenter.Rows.Where(r => r.IsHeading).Select(r => r.Content).ToArray();

        Assert.Equal(["Home", "Work"], headings);
    }

    [Fact]
    public void Two_projects_with_one_name_are_two_groups()
    {
        var store = Store();
        store.PutResource("projects", "r", """{"id":"r","name":"Work","child_order":3}""");
        store.PutResource("items", "w", """{"id":"w","content":"Other work","project_id":"r","child_order":1}""");
        var presenter = NewPresenter(store);
        presenter.Select(ViewSelection.Of(SmartView.All));

        presenter.GroupBy(TaskColumn.Project);

        // Tied on name, they come in the order of their ids, so "p" before "r" every time.
        Assert.Equal(
            ["Home", "Mow lawn", "Work", "Call bank", "Buy milk", "Oat milk", "File taxes", "Work", "Other work"],
            presenter.Rows.Select(r => r.Content));
        Assert.Equal(3, presenter.Rows.Where(r => r.IsHeading).Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void Sorted_the_other_way_by_the_same_column_the_groups_turn_round()
    {
        var presenter = InProject();
        presenter.GroupBy(TaskColumn.Priority);

        presenter.SortBy(new TaskSort(TaskColumn.Priority, Descending: true));

        Assert.Equal(
            ["Priority 4", "Buy milk", "File taxes", "Priority 2", "Oat milk", "Priority 1", "Call bank"],
            Shown(presenter));
    }

    [Fact]
    public void Sorted_by_another_column_the_tasks_are_sorted_within_each_group()
    {
        var presenter = InProject();
        presenter.GroupBy(TaskColumn.Priority);

        presenter.SortBy(new TaskSort(TaskColumn.Content, Descending: true));

        Assert.Equal(
            ["Priority 1", "Call bank", "Priority 2", "Oat milk", "Priority 4", "File taxes", "Buy milk"],
            Shown(presenter));
    }

    // ---- Under other headings ------------------------------------------------------------------

    [Fact]
    public void Under_sections_the_column_groups_each_section_one_level_in()
    {
        // The tasks in no section come first, with no heading over them, so their groups aren't
        // indented. Admin's are.
        var presenter = InProject();
        presenter.SetGroupBySection(true);

        presenter.GroupBy(TaskColumn.Priority);

        Assert.Equal(
            ["Priority 1", "Call bank", "Priority 2", "Oat milk", "Priority 4", "Buy milk", "Admin", "Priority 4", "File taxes"],
            Shown(presenter));
        Assert.Equal(
            [0, 0, 0, 0, 1],
            presenter.Rows.Where(r => r.IsHeading).Select(r => r.Depth).ToArray());

        // Two headings saying the same thing under different sections are still two rows.
        Assert.Equal(presenter.Rows.Count, presenter.Rows.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void In_upcoming_the_column_groups_each_day()
    {
        using var british = new CultureScope("en-GB");
        var presenter = NewPresenter(Store());
        presenter.Select(ViewSelection.Of(SmartView.Upcoming));

        presenter.GroupBy(TaskColumn.Priority);

        Assert.Equal(
            ["1 Aug · Tomorrow", "Priority 1", "Call bank", "Priority 4", "Buy milk", "2 Aug · Sunday", "Priority 1", "Mow lawn"],
            Shown(presenter));
    }

    [Fact]
    public void Upcoming_can_not_be_grouped_by_due_date_since_it_already_is()
    {
        var presenter = NewPresenter(Store());
        presenter.Select(ViewSelection.Of(SmartView.Upcoming));

        Assert.False(presenter.CanGroupBy(TaskColumn.Due));
        Assert.False(presenter.GroupBy(TaskColumn.Due));
        Assert.DoesNotContain(TaskColumn.Due, presenter.GroupableColumns);
        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
    }

    [Fact]
    public void The_task_column_can_not_be_grouped_by()
    {
        var presenter = InProject();

        Assert.False(presenter.CanGroupBy(TaskColumn.Content));
        Assert.False(presenter.GroupBy(TaskColumn.Content));
        Assert.Equal(
            [TaskColumn.Priority, TaskColumn.Project, TaskColumn.Due, TaskColumn.Deadline, TaskColumn.Labels],
            presenter.GroupableColumns);
    }

    // ---- Per view ------------------------------------------------------------------------------

    [Fact]
    public void Each_view_keeps_its_own_grouping()
    {
        var presenter = InProject();
        presenter.GroupBy(TaskColumn.Priority);

        presenter.Select(ViewSelection.OfProject("q"));

        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
        Assert.All(presenter.Rows, r => Assert.False(r.IsHeading));

        presenter.Select(ViewSelection.OfProject("p"));

        Assert.Equal(TaskColumn.Priority, presenter.GroupedBy);
        Assert.Contains(presenter.Rows, r => r.IsHeading);
    }

    [Fact]
    public void Ungrouping_puts_the_outline_back_as_it_was()
    {
        var presenter = InProject();
        var before = Shown(presenter);
        presenter.GroupBy(TaskColumn.Labels);

        Assert.True(presenter.GroupBy(TaskColumn.None));
        Assert.False(presenter.GroupBy(TaskColumn.None));

        Assert.Equal(before, Shown(presenter));
        Assert.Equal(1, presenter.Rows.Single(r => r.Content == "Oat milk").Depth);
        Assert.Empty(presenter.GroupedViews);
    }

    [Fact]
    public void Toggling_the_column_it_is_grouped_by_ungroups_it()
    {
        var presenter = InProject();

        Assert.True(presenter.ToggleGroupBy(TaskColumn.Priority));
        Assert.Equal(TaskColumn.Priority, presenter.GroupedBy);

        Assert.True(presenter.ToggleGroupBy(TaskColumn.Labels));
        Assert.Equal(TaskColumn.Labels, presenter.GroupedBy);

        Assert.True(presenter.ToggleGroupBy(TaskColumn.Labels));
        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
        Assert.Empty(presenter.GroupedViews);
    }

    [Fact]
    public void Grouping_the_same_way_twice_changes_nothing()
    {
        var presenter = InProject();

        Assert.True(presenter.GroupBy(TaskColumn.Priority));
        Assert.False(presenter.GroupBy(TaskColumn.Priority));
    }

    [Fact]
    public void A_grouped_view_can_not_be_dragged_about()
    {
        var presenter = InProject();
        Assert.True(presenter.CanDrag);

        presenter.GroupBy(TaskColumn.Priority);

        Assert.False(presenter.CanDrag);
    }

    // ---- Saving and putting back ---------------------------------------------------------------

    [Fact]
    public void The_groupings_come_out_for_saving_by_view()
    {
        var presenter = InProject();
        presenter.GroupBy(TaskColumn.Labels);

        Assert.Equal(new Dictionary<string, string> { [Work] = "Labels" }, presenter.GroupedViews);
    }

    [Fact]
    public void Putting_back_keeps_the_columns_it_can_group_by_and_drops_the_rest()
    {
        var presenter = InProject();

        presenter.RestoreGroupedViews(new Dictionary<string, string>
        {
            [Work] = "priority",
            [ViewSelection.OfProject("q").Key] = "Content",
            [ViewSelection.Of(SmartView.Today).Key] = "nonsense",
            [ViewSelection.Of(SmartView.Inbox).Key] = "None",
        });

        Assert.Equal(new Dictionary<string, string> { [Work] = "Priority" }, presenter.GroupedViews);
        Assert.Equal(TaskColumn.Priority, presenter.GroupedBy);
        Assert.Equal("Priority 1", presenter.Rows[0].Content);
    }

    [Fact]
    public void Due_put_back_for_upcoming_is_kept_but_does_nothing_there()
    {
        // Kept because the file said so, and it does nothing because Upcoming is already by day.
        var presenter = NewPresenter(Store());
        presenter.RestoreGroupedViews(new Dictionary<string, string> { [ViewSelection.Of(SmartView.Upcoming).Key] = "Due" });

        presenter.Select(ViewSelection.Of(SmartView.Upcoming));

        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
        Assert.Equal(2, presenter.Rows.Count(r => r.IsHeading));
    }

    [Fact]
    public void None_takes_away_a_column_saved_that_the_view_can_not_use()
    {
        var presenter = NewPresenter(Store());
        presenter.RestoreGroupedViews(new Dictionary<string, string> { [ViewSelection.Of(SmartView.Upcoming).Key] = "Due" });
        presenter.Select(ViewSelection.Of(SmartView.Upcoming));

        Assert.True(presenter.GroupBy(TaskColumn.None));

        Assert.Empty(presenter.GroupedViews);
    }

    [Fact]
    public void A_search_in_upcoming_can_not_be_grouped_by_due_date_either()
    {
        // The results are flat while it lasts, but a grouping chosen then is Upcoming's, and would
        // do nothing once the search ended.
        var presenter = NewPresenter(Store());
        presenter.Select(ViewSelection.Of(SmartView.Upcoming));
        presenter.Search("milk");

        Assert.False(presenter.CanGroupBy(TaskColumn.Due));
        Assert.False(presenter.GroupBy(TaskColumn.Due));
        Assert.Empty(presenter.GroupedViews);
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static string[] Shown(MainPresenter presenter) => presenter.Rows.Select(r => r.Content).ToArray();

    private static MainPresenter InProject()
    {
        var presenter = NewPresenter(Store());
        presenter.Select(ViewSelection.OfProject("p"));
        return presenter;
    }

    /// <summary>
    /// Project "Work", holding "Call bank" (priority 1, phone, due tomorrow), "Buy milk" (priority
    /// 4, errand and phone, due tomorrow, deadline on Monday) with "Oat milk" under it (priority 2,
    /// nothing else), and "File taxes" in its "Admin" section (priority 4, deadline next year).
    /// Project "Home" holds "Mow lawn" (priority 1, errand, due on Sunday).
    /// </summary>
    /// <remarks>Todoist numbers its priorities the other way round, so its 4 is priority 1.</remarks>
    private static InMemorySnapshotStore Store()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "inbox", """{"id":"inbox","name":"Inbox","is_inbox_project":true,"child_order":0}""");
        store.PutResource("projects", "p", """{"id":"p","name":"Work","child_order":1}""");
        store.PutResource("projects", "q", """{"id":"q","name":"Home","child_order":2}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"Admin","project_id":"p","section_order":1}""");
        store.PutResource("items", "a", """{"id":"a","content":"Call bank","project_id":"p","child_order":1,"priority":4,"labels":["phone"],"due":{"date":"2026-08-01"}}""");
        store.PutResource("items", "b", """{"id":"b","content":"Buy milk","project_id":"p","child_order":2,"priority":1,"labels":["errand","phone"],"due":{"date":"2026-08-01"},"deadline":{"date":"2026-08-03"}}""");
        store.PutResource("items", "c", """{"id":"c","content":"Oat milk","project_id":"p","parent_id":"b","child_order":1,"priority":3}""");
        store.PutResource("items", "d", """{"id":"d","content":"File taxes","project_id":"p","section_id":"s1","child_order":3,"priority":1,"deadline":{"date":"2027-01-05"}}""");
        store.PutResource("items", "h", """{"id":"h","content":"Mow lawn","project_id":"q","child_order":1,"priority":4,"labels":["errand"],"due":{"date":"2026-08-02"}}""");
        return store;
    }

    private static MainPresenter NewPresenter(InMemorySnapshotStore store)
    {
        var clock = new FixedClock(Today);
        var engine = new SyncEngine(new FakeApi(), store, new FakeSecrets { Stored = "tok" }, clock);
        engine.Load();
        return new MainPresenter(engine, new QuickAddParser(clock), clock);
    }
}
