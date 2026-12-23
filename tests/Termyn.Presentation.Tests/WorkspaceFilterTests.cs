using Termyn.Core;
using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Filters and team workspaces: one of the account's own asking for a workspace's tasks, and the
/// filters a team shares, which are listed under its name and otherwise work like any other.
/// </summary>
public class WorkspaceFilterTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    [Fact]
    public void A_filter_naming_a_workspace_shows_its_tasks_and_My_projects_shows_the_rest()
    {
        var store = Account();
        store.PutResource("filters", "f1", """{"id":"f1","name":"Work","query":"workspace: Acme Ltd"}""");
        store.PutResource("filters", "f2", """{"id":"f2","name":"Own","query":"workspace: My projects"}""");
        var presenter = NewPresenter(store);

        presenter.Select(ViewSelection.OfFilter("f1"));
        Assert.Equal(["Ship it", "Under it"], presenter.Rows.Select(r => r.Content));

        presenter.Select(ViewSelection.OfFilter("f2"));
        Assert.Equal(["In the Inbox", "Water plants"], presenter.Rows.Select(r => r.Content));
        Assert.Null(presenter.UnsupportedFilter);
    }

    [Fact]
    public void Each_teams_filters_are_listed_last_under_its_name()
    {
        var store = Account();
        store.PutResource("workspaces", "ws2", """{"id":"ws2","name":"Zenith"}""");
        store.PutResource("filters", "f1", """{"id":"f1","name":"Own","query":"today"}""");
        Shared(store, "b", "Second", "p1", ""","item_order":2""");
        Shared(store, "a", "First", "p1", ""","item_order":10""");
        Shared(store, "c", "Theirs", "p1", workspace: "ws2");

        // Its workspace hasn't synced, so there's nothing to call it yet.
        Shared(store, "d", "Whose", "p1", workspace: "ws3");

        Assert.Equal(
            [
                (SidebarKind.Header, "Filters"),
                (SidebarKind.Filter, "Own"),
                (SidebarKind.Header, "Acme Ltd filters"),
                (SidebarKind.WorkspaceFilter, "Second"),
                (SidebarKind.WorkspaceFilter, "First"),
                (SidebarKind.Header, "Workspace filters"),
                (SidebarKind.WorkspaceFilter, "Whose"),
                (SidebarKind.Header, "Zenith filters"),
                (SidebarKind.WorkspaceFilter, "Theirs"),
            ],
            NewPresenter(store).Sidebar.SkipWhile(n => n.Label != "Filters").Select(n => (n.Kind, n.Label)));
    }

    [Fact]
    public void With_no_number_to_go_by_they_go_by_their_keys_character_by_character()
    {
        // Compared by the language's own rules, "a" would come before "Z".
        var store = Account();
        Shared(store, "1", "Third", "p1", ",\"order_key\":\"a1V\"");
        Shared(store, "2", "Second", "p1", ",\"order_key\":\"a0\"");
        Shared(store, "3", "First", "p1", ",\"order_key\":\"Zz\"");

        Assert.Equal(["First", "Second", "Third"], NewPresenter(store).Sidebar.Where(n => n.Kind == SidebarKind.WorkspaceFilter).Select(n => n.Label));
    }

    [Fact]
    public void One_sharing_an_id_with_the_accounts_own_is_a_row_and_a_view_of_its_own()
    {
        var store = Account();
        store.PutResource("filters", "7", """{"id":"7","name":"Own","query":"workspace: My projects","is_favorite":true}""");
        Shared(store, "7", "Ours", "workspace: Acme Ltd", ""","is_favorite":true""");
        var presenter = NewPresenter(store);

        Assert.Equal(["Own", "Ours"], presenter.Sidebar.SkipWhile(n => n.Label != "Favourites").Skip(1).TakeWhile(n => n.Kind != SidebarKind.Header).Select(n => n.Label));
        Assert.Equal(presenter.Sidebar.Count, presenter.Sidebar.Select(n => n.Key).Distinct().Count());

        // By each of its rows, the way a click opens it.
        foreach (var row in presenter.Sidebar.Where(n => n.Label == "Ours").ToList())
        {
            presenter.Select(ViewSelection.Of(SmartView.Today));
            presenter.SelectByKey(row.Key);

            Assert.Equal(["Ship it", "Under it"], presenter.Rows.Select(r => r.Content));
            Assert.Equal(["Ours"], presenter.Breadcrumbs.Select(c => c.Label));
        }
    }

    [Fact]
    public void One_that_cant_be_read_says_so_and_leads_to_the_page_listing_them()
    {
        // Not to a page of its own, whose address isn't known. As one of the account's own it could
        // open somebody's personal filter with the same id.
        var store = Account();
        Shared(store, "7", "Ours", "assigned to: Sam");
        var presenter = NewPresenter(store);

        presenter.Select(ViewSelection.OfWorkspaceFilter("7"));

        Assert.Empty(presenter.Rows);
        Assert.Equal("assigned to: Sam", presenter.UnsupportedFilter!.Query);
        Assert.Equal("https://app.todoist.com/app/filters-labels", Links.Openable(presenter.UnsupportedFilter.Link));

        var node = presenter.Sidebar.Single(n => n.Label == "Ours");
        var show = Commands.StateOf(AppCommand.ShowSelectionInTodoist, new CommandContext(Selection: node, SelectionAbilities: presenter.SelectionAbilitiesFor(node)));
        Assert.Equal(("Show filter in Todoist", false), (show.Label, show.Enabled));
    }

    [Fact]
    public void It_offers_sub_tasks_and_the_palette_finds_it_as_any_filter_would()
    {
        var store = Account();
        Shared(store, "7", "Ours", "p1", ""","is_favorite":true""");
        var presenter = NewPresenter(store);

        presenter.Select(ViewSelection.OfWorkspaceFilter("7"));
        Assert.True(presenter.CanShowSubtasks);

        var entry = Assert.Single(presenter.Palette("Ours"), e => e.Label == "Ours");
        Assert.Equal(PaletteKind.Filter, entry.Kind);
        Assert.Equal(ViewSelection.OfWorkspaceFilter("7"), entry.Selection);
    }

    [Fact]
    public void One_named_the_same_as_another_says_whose_it_is_where_theres_no_heading_to()
    {
        var store = Account();
        store.PutResource("filters", "f1", """{"id":"f1","name":"Urgent","query":"p1"}""");
        Shared(store, "7", "Urgent", "p1", ""","is_favorite":true""");
        var presenter = NewPresenter(store);

        Assert.Equal(["Acme Ltd filter", "filter"], presenter.Palette("Urgent").Where(e => e.Label == "Urgent").Select(e => e.Hint).Order());

        // From either of its rows.
        foreach (var row in presenter.Sidebar.Where(n => n is { Kind: SidebarKind.WorkspaceFilter }).ToList())
        {
            presenter.SelectByKey(row.Key);
            presenter.SelectByKey("filter:f1");
            presenter.Select(ViewSelection.Of(SmartView.Today));

            Assert.Equal(["Urgent", "Acme Ltd › Urgent"], presenter.RecentViews.Take(2).Select(v => v.Label));
        }
    }

    [Fact]
    public async Task One_deleted_while_its_open_gives_way_to_Today()
    {
        var store = Account();
        Shared(store, "7", "Ours", "p1");
        var api = new FakeApi
        {
            Response = new SyncResponse { SyncToken = "s2", Changes = [new ResourceChange("workspace_filters", "7", true, Json.Object("""{"id":"7"}"""))] },
        };
        var presenter = NewPresenter(store, api);
        presenter.Select(ViewSelection.OfWorkspaceFilter("7"));

        await presenter.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SmartView.Today, presenter.Selection.View);
        Assert.DoesNotContain(presenter.Sidebar, n => n.Label == "Acme Ltd filters");
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>Adds a filter a team shares.</summary>
    /// <param name="store">The account to add it to</param>
    /// <param name="id">Its id</param>
    /// <param name="name">What it's called</param>
    /// <param name="query">What it asks for</param>
    /// <param name="more">Anything else to say of it, as JSON fields with a comma before them</param>
    /// <param name="workspace">The workspace it's in</param>
    private static void Shared(InMemorySnapshotStore store, string id, string name, string query, string more = "", string workspace = "ws1")
        => store.PutResource("workspace_filters", id, $$"""{"id":"{{id}}","workspace_id":"{{workspace}}","name":"{{name}}","query":"{{query}}"{{more}}}""");

    /// <summary>An Inbox and "Home" of the account's own, and "Launch" in the workspace "Acme Ltd", with a task or two in each.</summary>
    private static InMemorySnapshotStore Account()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("workspaces", "ws1", """{"id":"ws1","name":"Acme Ltd"}""");
        store.PutResource("projects", "p1", """{"id":"p1","name":"Home","child_order":1}""");
        store.PutResource("projects", "w1", """{"id":"w1","name":"Launch","workspace_id":"ws1"}""");
        store.PutResource("items", "i0", """{"id":"i0","content":"In the Inbox","child_order":1}""");
        store.PutResource("items", "i1", """{"id":"i1","content":"Water plants","project_id":"p1","child_order":1}""");
        store.PutResource("items", "i2", """{"id":"i2","content":"Ship it","project_id":"w1","child_order":1}""");
        store.PutResource("items", "i3", """{"id":"i3","content":"Under it","project_id":"w1","parent_id":"i2","child_order":1}""");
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
