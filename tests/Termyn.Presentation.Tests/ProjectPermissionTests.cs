using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// What's offered in a project the account's role limits: what a menu greys, where a task can be
/// sent, what drags, and what a capture and the panel say.
/// </summary>
/// <remarks>What each role allows is Core's, and tested there. These use the most limited one.</remarks>
public class ProjectPermissionTests
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    // ---- Commands ------------------------------------------------------------------------------

    [Theory]
    [InlineData("mine", true)]
    [InlineData("theirs", false)]
    public void A_task_that_cant_be_changed_offers_only_what_doesnt_change_it(string id, bool completes)
    {
        var presenter = NewPresenter();
        var context = Over(presenter, id);

        Assert.Equal(completes, Enabled(AppCommand.ToggleComplete, context));
        Assert.True(Enabled(AppCommand.Reminders, context));
        Assert.True(Enabled(AppCommand.ShowInTodoist, context));

        foreach (var command in new[]
        {
            AppCommand.Rename, AppCommand.NewSubtask, AppCommand.Due, AppCommand.DueToday, AppCommand.Deadline, AppCommand.Priority1,
            AppCommand.Labels, AppCommand.MoveTo, AppCommand.MoveDown, AppCommand.Delete,
        })
        {
            Assert.False(Enabled(command, context), command.ToString());
        }
    }

    [Fact]
    public void Several_tasks_offer_only_what_every_one_of_them_allows()
    {
        var presenter = NewPresenter();

        var own = Over(presenter, "own", "own2");
        Assert.True(Enabled(AppCommand.ToggleComplete, own));
        Assert.True(Enabled(AppCommand.Priority1, own));

        var withMine = Over(presenter, "own", "mine");
        Assert.True(Enabled(AppCommand.ToggleComplete, withMine));
        Assert.False(Enabled(AppCommand.Priority1, withMine));
        Assert.False(Enabled(AppCommand.MoveTo, withMine));

        Assert.False(Enabled(AppCommand.ToggleComplete, Over(presenter, "own", "theirs")));
    }

    [Fact]
    public void A_project_and_its_sections_grey_what_the_role_doesnt_stretch_to()
    {
        var presenter = NewPresenter();

        var project = On(presenter, "project:w");
        Assert.False(Enabled(AppCommand.RenameSelection, project));
        Assert.False(Enabled(AppCommand.DeleteSelection, project));
        Assert.False(Enabled(AppCommand.NewSection, project));
        Assert.False(Enabled(AppCommand.NewTask, project));
        Assert.True(Enabled(AppCommand.ToggleFavourite, project));
        Assert.True(Enabled(AppCommand.QuickAdd, project));

        var section = On(presenter, "section:s1");
        Assert.False(Enabled(AppCommand.RenameSelection, section));
        Assert.False(Enabled(AppCommand.DeleteSelection, section));
        Assert.False(Enabled(AppCommand.MoveSelectionDown, section));

        var own = On(presenter, "project:p");
        Assert.True(Enabled(AppCommand.RenameSelection, own));
        Assert.True(Enabled(AppCommand.DeleteSelection, own));
        Assert.True(Enabled(AppCommand.NewSection, own));
        Assert.True(Enabled(AppCommand.NewTask, own));
    }

    [Fact]
    public void A_task_command_goes_by_its_task_and_not_by_the_row_in_the_sidebar()
    {
        var presenter = NewPresenter();

        Assert.True(Enabled(AppCommand.Rename, Over(presenter, "own") with { SelectionAbilities = Abilities(presenter, "project:w"), Selection = Row(presenter, "project:w") }));
        Assert.False(Enabled(AppCommand.Rename, Over(presenter, "mine") with { SelectionAbilities = Abilities(presenter, "project:p"), Selection = Row(presenter, "project:p") }));
    }

    [Fact]
    public void A_key_that_skipped_the_menu_gets_the_reason_and_one_that_could_run_gets_none()
    {
        var presenter = NewPresenter();

        Assert.Equal("Your role in Team doesn't let you change its tasks or sections.", presenter.RefusalFor(AppCommand.Due, "mine"));
        Assert.Equal("In Team you can only complete tasks assigned to you.", presenter.RefusalFor(AppCommand.ToggleComplete, "own", "theirs"));
        Assert.Equal("Your role in Team doesn't let you delete the project.", presenter.RefusalFor(AppCommand.DeleteSelection, Row(presenter, "project:w")));
        Assert.Equal("Your role in Team doesn't let you change its tasks or sections.", presenter.RefusalFor(AppCommand.RenameSelection, Row(presenter, "section:s1")));

        Assert.Null(presenter.RefusalFor(AppCommand.ToggleComplete, "mine"));
        Assert.Null(presenter.RefusalFor(AppCommand.Due, "own"));
        Assert.Null(presenter.RefusalFor(AppCommand.ShowInTodoist, "mine"));
        Assert.Null(presenter.RefusalFor(AppCommand.DeleteSelection, Row(presenter, "project:p")));
        Assert.Null(presenter.RefusalFor(AppCommand.ToggleFavourite, Row(presenter, "project:w")));
        Assert.Null(presenter.RefusalFor(AppCommand.RenameSelection, Row(presenter, "label:followup")));
    }

    [Fact]
    public void Reminders_are_offered_whatever_the_role_unless_the_project_is_frozen()
    {
        var presenter = NewPresenter();
        Assert.True(Enabled(AppCommand.Reminders, Over(presenter, "theirs")));
        Assert.Null(presenter.RefusalFor(AppCommand.Reminders, "theirs"));

        var frozen = NewPresenter(""","is_frozen":true""");
        Assert.False(Enabled(AppCommand.Reminders, Over(frozen, "mine")));
        Assert.Equal("Team is frozen, so it can only be viewed.", frozen.RefusalFor(AppCommand.Reminders, "mine"));
    }

    // ---- Moving --------------------------------------------------------------------------------

    [Fact]
    public void The_move_picker_leaves_out_a_project_that_cant_be_added_to_and_its_sections()
    {
        var presenter = NewPresenter();

        Assert.Equal(["Home", "Home / Next"], presenter.DestinationsFor("own").Select(d => d.Path));
        Assert.Equal(["Home", "Home / Next"], presenter.DestinationsFor(["own", "own2"]).Select(d => d.Path));
    }

    [Fact]
    public void The_move_picker_keeps_the_place_a_task_already_is()
    {
        var here = Assert.Single(NewPresenter().DestinationsFor("mine"), d => d.Id == "w");

        Assert.True(here.Here);
    }

    [Fact]
    public void Nothing_drags_in_a_project_whose_tasks_cant_be_changed_and_nothing_drops_on_it()
    {
        var presenter = NewPresenter();
        Assert.True(presenter.CanDrag);
        Assert.False(presenter.CanDropTaskOn("own", Row(presenter, "project:w")));
        Assert.False(presenter.CanDropTaskOn("own", Row(presenter, "section:s1")));

        presenter.Select(ViewSelection.OfProject("w"));
        Assert.False(presenter.CanDrag);
        Assert.False(presenter.CanDragInSidebar(Row(presenter, "section:s1")));

        presenter.Select(ViewSelection.OfSection("s1"));
        Assert.False(presenter.CanDrag);

        presenter.Select(ViewSelection.Of(SmartView.Inbox));
        Assert.True(presenter.CanDrag);
    }

    // ---- Capture and the panel -----------------------------------------------------------------

    [Fact]
    public async Task A_capture_into_a_project_that_cant_be_added_to_is_handed_back_with_the_reason()
    {
        var presenter = NewPresenter();
        var noted = presenter.History.Recent().Count;

        var named = await Assert.ThrowsAsync<CaptureRefusedException>(() => presenter.CaptureAsync("Buy milk #Team", TestContext.Current.CancellationToken));
        Assert.Equal("Your role in Team doesn't let you change its tasks or sections.", named.Message);

        // Named by nothing but the view it was typed over.
        presenter.Select(ViewSelection.OfProject("w"));
        await Assert.ThrowsAsync<CaptureRefusedException>(() => presenter.CaptureAsync("Buy milk", TestContext.Current.CancellationToken));

        Assert.Throws<CaptureRefusedException>(() => presenter.AddSubtask("mine", "Buy milk"));

        Assert.Equal(noted, presenter.History.Recent().Count);
        Assert.Equal(["Mine", "Theirs"], presenter.Rows.Select(r => r.Content));
    }

    [Fact]
    public async Task A_project_frozen_as_a_capture_goes_in_doesnt_get_the_task_without_its_reminder()
    {
        // The sync runs the moment something's queued. Between the task and its reminder, it'd have
        // the reminder refused, and the words handed back to add the task over again.
        var api = new FakeApi();
        var presenter = NewPresenter("EDIT_ONLY", api, out var engine);
        api.Next = FakeApi.Naming(
            new Dictionary<string, string>(),
            new ResourceChange("projects", "w", false, Json.Object("""{"id":"w","name":"Team","workspace_id":"ws","role":"EDIT_ONLY","is_frozen":true}""")));

        Task? sync = null;
        engine.Queued += () => sync ??= engine.SyncAsync(TestContext.Current.CancellationToken);

        await presenter.CaptureAsync("Buy milk #Team !30m", TestContext.Current.CancellationToken);
        await sync!;

        Assert.True(engine.Snapshot().Projects.Single(p => p.Id == "w").IsFrozen);
        Assert.Single(engine.Snapshot().Items, i => i.Content == "Buy milk");
        Assert.Single(engine.Snapshot().Reminders);
    }

    [Fact]
    public void A_description_is_shown_and_not_written_to_where_the_role_wont_have_it()
    {
        var presenter = NewPresenter();

        Assert.Equal(DescriptionAccess.ReadOnly, presenter.AccessToDescriptionOf(SubjectKind.Task, "mine"));
        Assert.Equal(DescriptionAccess.ReadOnly, presenter.AccessToDescriptionOf(SubjectKind.Project, "w"));
        Assert.Equal(DescriptionAccess.Writable, presenter.AccessToDescriptionOf(SubjectKind.Task, "own"));
        Assert.Equal(DescriptionAccess.Writable, presenter.AccessToDescriptionOf(SubjectKind.Project, "p"));
    }

    [Fact]
    public void Comments_say_why_only_where_its_the_project_that_wont_have_them()
    {
        Assert.True(NewPresenter().CanCommentOn("theirs"));
        Assert.Null(NewPresenter().CommentRefusal("theirs"));

        var silent = NewPresenter(""","can_comment":false""");
        Assert.False(silent.CanCommentOn("theirs"));
        Assert.Equal("You can't comment in Team.", silent.CommentRefusal("theirs"));
        Assert.Equal("You can't comment in Team.", silent.CommentRefusal("w"));
        Assert.Null(silent.CommentRefusal("own"));
        Assert.Null(silent.CommentRefusal(null));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static bool Enabled(AppCommand command, CommandContext context) => Commands.StateOf(command, context).Enabled;

    private static SidebarNode Row(MainPresenter presenter, string key) => presenter.Sidebar.Single(n => n.Key == key);

    private static TaskAbilities Abilities(MainPresenter presenter, string key) => presenter.SelectionAbilitiesFor(Row(presenter, key));

    /// <summary>What a menu would be asked against with these tasks selected.</summary>
    private static CommandContext Over(MainPresenter presenter, params string[] ids)
    {
        presenter.Select(ViewSelection.Of(SmartView.All));
        var rows = ids.Select(id => presenter.Rows.Single(r => r.Id == id)).ToList();

        return new CommandContext(
            Task: rows is [var only] ? only : null,
            Tasks: rows.Count > 1 ? rows : null,
            Abilities: presenter.AbilitiesForAll(ids),
            Schedule: presenter.ScheduleDays);
    }

    /// <summary>What a menu would be asked against with this sidebar row selected.</summary>
    private static CommandContext On(MainPresenter presenter, string key)
    {
        var node = Row(presenter, key);
        return new CommandContext(
            Selection: node,
            SelectionAbilities: presenter.SelectionAbilitiesFor(node),
            NewTaskText: presenter.NewTaskText(MainPresenter.SelectionOf(node)));
    }

    /// <summary>
    /// "Home", the account's own, open; and "Team" in a workspace, where the account can only
    /// complete what's assigned to it: "mine" is, and "theirs" isn't.
    /// </summary>
    /// <param name="more">Anything else to say of Team, as JSON fields with a comma before them</param>
    private static MainPresenter NewPresenter(string more = "") => NewPresenter("COMPLETE_ONLY", new FakeApi(), out _, more);

    /// <inheritdoc cref="NewPresenter(string)"/>
    /// <param name="role">The account's role in Team</param>
    /// <param name="api">The server, for a test that syncs</param>
    /// <param name="engine">The engine under the presenter</param>
    /// <param name="more">Anything else to say of Team, as JSON fields with a comma before them</param>
    private static MainPresenter NewPresenter(string role, FakeApi api, out SyncEngine engine, string more = "")
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("user", "user", """{"id":"u"}""");
        store.PutResource("user_plan_limits", "user_plan_limits", """{"current":{"plan_name":"pro","reminders":true}}""");
        store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
        store.PutResource("projects", "p", """{"id":"p","name":"Home","child_order":1}""");
        store.PutResource("projects", "w", $$"""{"id":"w","name":"Team","workspace_id":"ws","role":"{{role}}"{{more}}}""");
        store.PutResource("sections", "h1", """{"id":"h1","name":"Next","project_id":"p","section_order":1}""");
        store.PutResource("sections", "s1", """{"id":"s1","name":"First","project_id":"w","section_order":1}""");
        store.PutResource("sections", "s2", """{"id":"s2","name":"Second","project_id":"w","section_order":2}""");
        store.PutResource("labels", "l1", """{"id":"l1","name":"followup"}""");
        store.PutResource("items", "own", """{"id":"own","content":"Own","project_id":"p","child_order":1}""");
        store.PutResource("items", "own2", """{"id":"own2","content":"Own too","project_id":"p","child_order":2}""");
        store.PutResource("items", "mine", """{"id":"mine","content":"Mine","project_id":"w","responsible_uid":"u","child_order":1}""");
        store.PutResource("items", "theirs", """{"id":"theirs","content":"Theirs","project_id":"w","responsible_uid":"v","child_order":2}""");

        engine = new SyncEngine(api, store, new FakeSecrets { Stored = "tok" }, new FixedClock(Today));
        engine.Load();
        var presenter = new MainPresenter(engine, new QuickAddParser(new FixedClock(Today)));
        presenter.Select(ViewSelection.OfProject("p"));
        return presenter;
    }
}
