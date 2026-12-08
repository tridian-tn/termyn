using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Going from a task in a view across projects to the same task in its own project.
/// </summary>
public class ShowInProjectTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    public static TheoryData<ViewSelection, string> AcrossProjects => new()
    {
        { ViewSelection.Of(SmartView.Today), "today" },
        { ViewSelection.Of(SmartView.Upcoming), "soon" },
        { ViewSelection.OfLabel("urgent"), "today" },
        { ViewSelection.OfFilter("f1"), "today" },
    };

    [Theory]
    [MemberData(nameof(AcrossProjects))]
    public void A_view_across_projects_names_the_tasks_own(ViewSelection view, string task)
    {
        var presenter = Account();
        presenter.Select(view);
        Assert.Contains(presenter.Rows, r => r.Id == task);

        Assert.Equal("Work", presenter.ProjectToShow(task));
    }

    public static TheoryData<ViewSelection> WithinAProject => new()
    {
        ViewSelection.OfProject("p1"),
        ViewSelection.OfSection("s1"),
        ViewSelection.Of(SmartView.Inbox),
    };

    [Theory]
    [MemberData(nameof(WithinAProject))]
    public void A_view_of_one_project_names_none_unless_a_search_is_on(ViewSelection view)
    {
        var presenter = Account();
        presenter.Select(view);

        Assert.Null(presenter.ProjectToShow("today"));

        // The results are from the whole account, whichever view is behind them.
        presenter.Search("Due today");
        Assert.Equal("Work", presenter.ProjectToShow("today"));
    }

    [Fact]
    public void Showing_a_task_opens_its_project_and_drops_the_search()
    {
        var presenter = Account();
        presenter.Search("Due today");

        Assert.True(presenter.ShowInProject("today"));

        Assert.Equal(ViewSelection.OfProject("p1"), presenter.Selection);
        Assert.Equal(SidebarKeys.For(SidebarKind.Project, "p1"), presenter.SelectedKey);
        Assert.Empty(presenter.SearchQuery);
        Assert.Contains(presenter.Rows, r => r.Id == "today");
    }

    [Theory]
    [InlineData("filed")]
    [InlineData("loose")]
    public void An_inbox_task_goes_to_the_inbox_view(string task)
    {
        // One has the Inbox's project id and the other has no project at all. Only the view has both.
        var presenter = Account();
        presenter.Select(ViewSelection.OfLabel("urgent"));

        Assert.Equal("Inbox", presenter.ProjectToShow(task));
        Assert.True(presenter.ShowInProject(task));

        Assert.Equal(ViewSelection.Of(SmartView.Inbox), presenter.Selection);
        Assert.Contains(presenter.Rows, r => r.Id == task);
    }

    [Fact]
    public void Every_task_above_it_is_unfolded_and_no_other()
    {
        var presenter = Account();
        presenter.RestoreCollapsed(["top", "middle", "other"]);
        presenter.Select(ViewSelection.OfLabel("urgent"));

        Assert.True(presenter.ShowInProject("deep"));

        Assert.Contains(presenter.Rows, r => r.Id == "deep");
        Assert.Equal(["other"], presenter.CollapsedTasks);
    }

    [Fact]
    public void A_project_grouped_by_a_column_keeps_its_folds()
    {
        // It's laid out flat, so the task has a row whether or not anything's folded.
        var presenter = Account();
        presenter.RestoreCollapsed(["top"]);
        presenter.Select(ViewSelection.OfProject("p1"));
        presenter.GroupBy(TaskColumn.Priority);
        presenter.Select(ViewSelection.OfLabel("urgent"));

        Assert.True(presenter.ShowInProject("deep"));

        Assert.Contains(presenter.Rows, r => r.Id == "deep");
        Assert.Equal(["top"], presenter.CollapsedTasks);
    }

    [Fact]
    public void Tasks_that_are_each_others_parent_dont_hang_it()
    {
        var presenter = Account(store =>
        {
            store.PutResource("items", "x", """{"id":"x","content":"X","project_id":"p1","parent_id":"y","child_order":8}""");
            store.PutResource("items", "y", """{"id":"y","content":"Y","project_id":"p1","parent_id":"x","child_order":9}""");
        });

        Assert.True(presenter.ShowInProject("x"));
    }

    [Theory]
    [InlineData("never-was")]
    [InlineData("archived")]
    [InlineData("orphan")]
    public void A_task_with_no_project_to_open_leaves_the_view_where_it_was(string task)
    {
        // Gone, in an archived project, and in a project the account doesn't hold.
        var presenter = Account(store =>
        {
            store.PutResource("projects", "old", """{"id":"old","name":"Old","child_order":5,"is_archived":true}""");
            store.PutResource("items", "archived", """{"id":"archived","content":"Archived","project_id":"old","child_order":1}""");
            store.PutResource("items", "orphan", """{"id":"orphan","content":"Orphan","project_id":"missing","child_order":1}""");
        });
        presenter.Select(ViewSelection.OfLabel("urgent"));

        Assert.Null(presenter.ProjectToShow(task));
        Assert.False(presenter.ShowInProject(task));
        Assert.Equal(ViewSelection.OfLabel("urgent"), presenter.Selection);
    }

    [Fact]
    public async Task A_completed_task_is_shown_in_its_project_too()
    {
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s1" },
            Completed = _ => new CompletedPage(
                [Json.Change("items", "done", """{"id":"done","content":"Done","checked":true,"project_id":"p1","labels":["urgent"],"completed_at":"2026-07-30T09:00:00Z"}""")],
                null),
        };
        var presenter = Account(api: api);
        presenter.Select(ViewSelection.OfLabel("urgent"));
        await presenter.ToggleCompletedAsync(TestContext.Current.CancellationToken);
        Assert.Contains(presenter.Rows, r => r.Id == "done");

        Assert.Equal("Work", presenter.ProjectToShow("done"));
        Assert.True(presenter.ShowInProject("done"));

        Assert.Equal("p1", presenter.Selection.ProjectId);
        Assert.Contains(presenter.Rows, r => r.Id == "done");
    }

    private static MainPresenter Account(Action<InMemorySnapshotStore>? more = null, FakeApi? api = null)
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "in", """{"id":"in","name":"Inbox","child_order":0,"is_inbox_project":true}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"Next","project_id":"p1","section_order":1}""");
        store.PutResource("labels", "l1", """{"id":"l1","name":"urgent","item_order":1}""");
        store.PutResource("filters", "f1", """{"id":"f1","name":"Pressing","query":"@urgent","item_order":1}""");

        store.PutResource("items", "today", """{"id":"today","content":"Due today","project_id":"p1","child_order":1,"labels":["urgent"],"due":{"date":"2026-07-31"}}""");
        store.PutResource("items", "soon", """{"id":"soon","content":"Due soon","project_id":"p1","child_order":2,"due":{"date":"2026-08-02"}}""");
        store.PutResource("items", "top", """{"id":"top","content":"Top","project_id":"p1","child_order":3}""");
        store.PutResource("items", "middle", """{"id":"middle","content":"Middle","project_id":"p1","parent_id":"top","child_order":1}""");
        store.PutResource("items", "deep", """{"id":"deep","content":"Deep","project_id":"p1","parent_id":"middle","child_order":1,"labels":["urgent"]}""");
        store.PutResource("items", "other", """{"id":"other","content":"Other","project_id":"p1","child_order":4}""");
        store.PutResource("items", "under", """{"id":"under","content":"Under other","project_id":"p1","parent_id":"other","child_order":1}""");
        store.PutResource("items", "filed", """{"id":"filed","content":"Filed","project_id":"in","child_order":1,"labels":["urgent"]}""");
        store.PutResource("items", "loose", """{"id":"loose","content":"Loose","child_order":2,"labels":["urgent"]}""");
        more?.Invoke(store);

        var clock = new FixedClock(Today);
        var engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" }, clock);
        engine.Load();
        return new MainPresenter(engine, new QuickAddParser(clock), clock);
    }
}
