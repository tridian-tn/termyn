using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// The folders a team keeps its projects in: where they go in the sidebar, what they do there, and
/// what a filter and the move picker make of them.
/// </summary>
public class FolderTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    // ---- The sidebar ---------------------------------------------------------------------------

    [Fact]
    public void A_folder_goes_among_the_projects_with_its_own_set_in_under_it()
    {
        Assert.Equal(
            [
                (SidebarKind.Header, "Acme Ltd", 0),
                (SidebarKind.Project, "Alpha", 1),
                (SidebarKind.Folder, "Launches", 1),
                (SidebarKind.Project, "Spring", 2),
                (SidebarKind.Section, "Drafts", 3),
                (SidebarKind.Project, "Autumn", 2),
                (SidebarKind.Project, "Zeta", 1),
            ],
            NewPresenter(Account()).Sidebar.SkipWhile(n => n.Label != "Acme Ltd").Select(n => (n.Kind, n.Label, n.Depth)));
    }

    [Fact]
    public void One_with_nothing_in_it_isnt_shown_and_a_project_whose_folder_isnt_held_still_is()
    {
        var store = Account();
        store.PutResource("folders", "f2", """{"id":"f2","name":"Empty","workspace_id":"ws1","default_order_key":"a0"}""");
        store.PutResource("projects", "w5", """{"id":"w5","name":"Stray","workspace_id":"ws1","folder_id":"gone","default_order_key":"a9"}""");
        var sidebar = NewPresenter(store).Sidebar;

        Assert.DoesNotContain(sidebar, n => n.Label == "Empty");
        Assert.Equal(1, sidebar.Single(n => n.Label == "Stray").Depth);
    }

    [Fact]
    public void A_folder_isnt_a_view_so_nothing_opens_it_and_moving_through_the_views_passes_over_it()
    {
        var presenter = NewPresenter(Account());
        presenter.Select(ViewSelection.OfProject("w1"));

        Assert.False(presenter.SelectByKey("folder:f1"));
        Assert.Equal("w1", presenter.Selection.ProjectId);

        Assert.True(presenter.SelectAdjacent(1));
        Assert.Equal("w3", presenter.Selection.ProjectId);
        Assert.DoesNotContain(presenter.Palette("Launches"), e => e.Label == "Launches");
    }

    [Fact]
    public void Favourites_go_in_the_order_the_tree_has_them()
    {
        // By the numbers the account's own projects go by, they'd be the other way round.
        var store = Account();
        store.PutResource("projects", "w2", """{"id":"w2","name":"Zeta","workspace_id":"ws1","child_order":1,"default_order_key":"a3","is_favorite":true}""");
        store.PutResource("projects", "w3", """{"id":"w3","name":"Spring","workspace_id":"ws1","folder_id":"f1","child_order":2,"default_order_key":"a5","is_favorite":true}""");

        Assert.Equal(["Spring", "Zeta"], NewPresenter(store).Sidebar.SkipWhile(n => n.Label != "Favourites").Skip(1).TakeWhile(n => n.Kind != SidebarKind.Header).Select(n => n.Label));
    }

    [Fact]
    public void A_favourite_under_another_project_goes_where_the_tree_has_it_and_one_out_of_the_tree_goes_last()
    {
        var store = Account();
        store.PutResource("projects", "w1", """{"id":"w1","name":"Alpha","workspace_id":"ws1","default_order_key":"a1","is_favorite":true}""");
        store.PutResource("projects", "w2", """{"id":"w2","name":"Zeta","workspace_id":"ws1","default_order_key":"a3","is_favorite":true}""");
        store.PutResource("projects", "w5", """{"id":"w5","name":"Under Spring","workspace_id":"ws1","parent_id":"w3","is_favorite":true}""");
        store.PutResource("projects", "w6", """{"id":"w6","name":"Astray","workspace_id":"ws1","parent_id":"gone","is_favorite":true}""");

        Assert.Equal(
            ["Alpha", "Under Spring", "Zeta", "Astray"],
            NewPresenter(store).Sidebar.SkipWhile(n => n.Label != "Favourites").Skip(1).TakeWhile(n => n.Kind != SidebarKind.Header).Select(n => n.Label));
    }

    [Fact]
    public async Task Renaming_one_shows_at_once_goes_in_the_history_and_is_named_if_Todoist_turns_it_down()
    {
        var api = new FakeApi
        {
            Next = commands => new SyncResponse
            {
                SyncToken = "s2",
                SyncStatus = commands.ToDictionary(c => c.Uuid, _ => new CommandResult(false, null, "forbidden", 403)),
            },
        };
        var presenter = NewPresenter(Account(), api);

        presenter.RenameFolder("f1", "Releases");

        Assert.Equal("Releases", presenter.Sidebar.Single(n => n.Kind == SidebarKind.Folder).Label);
        Assert.Contains(presenter.History.Recent(), e => e.Said == "Renamed a folder to “Releases”");

        for (var i = 0; i < 20 && presenter.FailedChanges.Count == 0; i++)
        {
            await presenter.SyncAsync(TestContext.Current.CancellationToken);
        }

        var failed = Assert.Single(presenter.FailedChanges);
        Assert.Equal(("Renaming a folder", "Launches"), (failed.Change, failed.Subject));
    }

    // ---- The order -----------------------------------------------------------------------------

    [Fact]
    public void The_teams_order_goes_by_key_character_by_character_with_the_ones_without_last()
        => Assert.Equal(
            ["C", "B", "A", "D", "E"],
            Order(new Workspace { Id = "ws", Name = "Team" }, Placed("A", "a1V"), Placed("B", "a0"), Placed("C", "Zz"), Placed("E", null, 2), Placed("D", null, 1)));

    [Fact]
    public void With_no_keys_at_all_it_goes_by_the_number()
        => Assert.Equal(["B", "A"], Order(null, Placed("A", null, 10), Placed("B", null, 2)));

    [Fact]
    public void The_accounts_own_order_stands_in_for_the_teams_and_sorting_by_name_for_either()
    {
        Project[] projects = [Placed("B", "a0", own: 3), Placed("a", "a1", own: 2), Placed("C", "a2", own: 1)];

        Assert.Equal(["C", "a", "B"], Order(new Workspace { Id = "ws", Name = "Team", HasOwnOrder = true }, projects));
        Assert.Equal(["a", "B", "C"], Order(new Workspace { Id = "ws", Name = "Team", HasOwnOrder = true, Sort = WorkspaceSort.ByName }, projects));
        Assert.Equal(["C", "B", "a"], Order(new Workspace { Id = "ws", Name = "Team", Sort = WorkspaceSort.ByNameReversed }, projects));
    }

    [Fact]
    public void A_folder_is_placed_by_its_own_name_and_its_projects_are_sorted_the_same_way()
    {
        var entries = WorkspaceTree.Of(
            new Workspace { Id = "ws", Name = "Team", Sort = WorkspaceSort.ByName },
            [Placed("Zeta", "a0"), Placed("Yarn", "a1", folder: "f"), Placed("Bee", "a2", folder: "f"), Placed("Ant", "a3")],
            [new Folder { Id = "f", Name = "Middle" }]);

        Assert.Equal(["Ant", "Middle: Bee, Yarn", "Zeta"], entries.Select(e =>
            (e.Folder is { } folder ? folder.Name + ": " : string.Empty) + string.Join(", ", e.Projects.Select(p => p.Name))));
    }

    // ---- Filters and moving --------------------------------------------------------------------

    [Fact]
    public void A_filter_naming_a_folder_shows_the_tasks_in_its_projects()
    {
        var store = Account();
        store.PutResource("filters", "q", """{"id":"q","name":"Launches","query":"##Launches"}""");
        var presenter = NewPresenter(store);

        presenter.Select(ViewSelection.OfFilter("q"));

        Assert.Null(presenter.UnsupportedFilter);
        Assert.Equal(["Book it", "Plan it"], presenter.Rows.Select(r => r.Content).Order());
    }

    [Fact]
    public void The_move_picker_names_the_folder_in_the_path_without_setting_the_project_in()
    {
        // There's no row for the folder in the picker, so set in under it a project would look as
        // though it were part of the one above.
        var destinations = NewPresenter(Account()).DestinationsFor("i0").Where(d => d.Path.StartsWith("Acme", StringComparison.Ordinal));

        Assert.Equal(
            [
                ("Acme Ltd / Alpha", 0),
                ("Acme Ltd / Launches / Spring", 0),
                ("Acme Ltd / Launches / Spring / Drafts", 1),
                ("Acme Ltd / Launches / Autumn", 0),
                ("Acme Ltd / Zeta", 0),
            ],
            destinations.Select(d => (d.Path, d.Depth)));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static Project Placed(string name, string? key, int number = 0, int own = 0, string? folder = null)
        => new() { Id = name, Name = name, WorkspaceId = "ws", FolderId = folder, ChildOrder = own, TeamOrder = new TeamOrder(key, number) };

    private static IEnumerable<string> Order(Workspace? workspace, params Project[] projects)
        => WorkspaceTree.Of(workspace, projects, []).Select(e => Assert.Single(e.Projects).Name);

    /// <summary>
    /// "Acme Ltd", a workspace with "Alpha", then the folder "Launches" holding "Spring" and "Autumn",
    /// then "Zeta". A task in each of the folder's two, and one in the Inbox.
    /// </summary>
    private static InMemorySnapshotStore Account()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Acme Ltd","project_sort_preference":"MANUAL"}""");
        store.PutResource("folders", "f1", """{"id":"f1","name":"Launches","workspace_id":"ws1","default_order_key":"a2"}""");
        store.PutResource("projects", "w1", """{"id":"w1","name":"Alpha","workspace_id":"ws1","default_order_key":"a1"}""");
        store.PutResource("projects", "w2", """{"id":"w2","name":"Zeta","workspace_id":"ws1","default_order_key":"a3"}""");
        store.PutResource("projects", "w3", """{"id":"w3","name":"Spring","workspace_id":"ws1","folder_id":"f1","default_order_key":"a5"}""");
        store.PutResource("projects", "w4", """{"id":"w4","name":"Autumn","workspace_id":"ws1","folder_id":"f1","default_order_key":"a6"}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"Drafts","project_id":"w3"}""");
        store.PutResource("items", "i0", """{"id":"i0","content":"In the Inbox"}""");
        store.PutResource("items", "i1", """{"id":"i1","content":"Plan it","project_id":"w3"}""");
        store.PutResource("items", "i2", """{"id":"i2","content":"Book it","project_id":"w4"}""");
        store.PutResource("items", "i3", """{"id":"i3","content":"Elsewhere","project_id":"w1"}""");
        return store;
    }

    private static MainPresenter NewPresenter(InMemorySnapshotStore store, FakeApi? api = null)
    {
        var clock = new FixedClock(Today);
        var engine = new SyncEngine(api ?? new FakeApi(), store, new FakeSecrets { Stored = "tok" }, clock);
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(clock), clock);
        presenter.Select(ViewSelection.Of(SmartView.All));
        return presenter;
    }
}
