using Termyn.Core.Api;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// Editing the sidebar on a Mac: what each command over a row is called and whether it can run,
/// and what running it does, with the window's questions answered by the test.
/// </summary>
public class SidebarCommandsTests
{
    // ---- What each is called, and when it can run ----------------------------------------------

    [AppKitFact]
    public void Each_entry_is_named_for_the_kind_of_row_it_is_over()
    {
        var (commands, presenter, _) = Commands();

        Assert.Equal("Rename Project", Label(commands, AppCommand.RenameSelection, Row(presenter, SidebarKind.Project)));
        Assert.Equal("Delete Label", Label(commands, AppCommand.DeleteSelection, Row(presenter, SidebarKind.Label)));
        Assert.Equal("Show Project in Todoist", Label(commands, AppCommand.ShowSelectionInTodoist, Row(presenter, SidebarKind.Project)));
        Assert.Equal("Add to Favourites", Label(commands, AppCommand.ToggleFavourite, Row(presenter, SidebarKind.Project)));
    }

    [AppKitFact]
    public void A_smart_view_has_nothing_to_rename_delete_or_star()
    {
        var (commands, presenter, _) = Commands();
        var today = Row(presenter, SidebarKind.SmartView);

        Assert.False(commands.State(AppCommand.RenameSelection, today).Enabled);
        Assert.False(commands.State(AppCommand.DeleteSelection, today).Enabled);
        Assert.False(commands.State(AppCommand.ToggleFavourite, today).Enabled);
    }

    [AppKitFact]
    public void A_section_needs_a_project_to_go_in()
    {
        var (commands, presenter, _) = Commands();

        Assert.True(commands.State(AppCommand.NewSection, Row(presenter, SidebarKind.Project)).Enabled);
        Assert.False(commands.State(AppCommand.NewSection, Row(presenter, SidebarKind.Label)).Enabled);
        Assert.False(commands.State(AppCommand.NewSection, null).Enabled);
        Assert.True(commands.State(AppCommand.NewProject, null).Enabled);
    }

    [AppKitFact]
    public void Every_command_on_offer_has_a_name()
    {
        var (commands, presenter, _) = Commands();
        var project = Row(presenter, SidebarKind.Project);

        Assert.All(SidebarCommands.Offered, command =>
            Assert.False(string.IsNullOrWhiteSpace(Label(commands, command, project)), command.ToString()));
    }

    // ---- Making something new ------------------------------------------------------------------

    [AppKitFact]
    public void New_project_asks_for_a_name_and_makes_it()
    {
        var (commands, presenter, _) = Commands();
        SidebarCommands.NameRequest? asked = null;
        commands.AskName = (request, named) =>
        {
            asked = request;
            named("Garden");
        };

        commands.Run(AppCommand.NewProject, null);

        Assert.Equal("New Project", asked?.Title);
        Assert.Contains(presenter.Sidebar, n => n.Kind == SidebarKind.Project && n.Label == "Garden");
    }

    [AppKitFact]
    public void New_section_goes_in_the_project_it_was_asked_over()
    {
        var (commands, presenter, _) = Commands();
        SidebarCommands.NameRequest? asked = null;
        commands.AskName = (request, named) =>
        {
            asked = request;
            named("Admin");
        };

        commands.Run(AppCommand.NewSection, Row(presenter, SidebarKind.Project));

        Assert.Equal("New Section in “Work”", asked?.Title);
        Assert.Contains(presenter.Sidebar, n => n.Kind == SidebarKind.Section && n.Label == "Admin");
    }

    // ---- Renaming ------------------------------------------------------------------------------

    [AppKitFact]
    public void Rename_opens_the_row_for_typing_and_keeps_what_was_typed()
    {
        var (commands, presenter, _) = Commands();
        SidebarNode? opened = null;
        commands.BeginRename = node => opened = node;
        var project = Row(presenter, SidebarKind.Project);

        commands.Run(AppCommand.RenameSelection, project);
        Assert.Equal(project, opened);

        commands.Rename(project, "Office");

        Assert.Equal("Office", Row(presenter, SidebarKind.Project).Label);
    }

    [AppKitFact]
    public void A_rename_given_up_left_blank_or_unchanged_writes_nothing()
    {
        var (commands, presenter, _) = Commands();
        var project = Row(presenter, SidebarKind.Project);

        foreach (var typed in new[] { null, "", "   ", "Work" })
            commands.Rename(project, typed);

        Assert.Equal("Work", Row(presenter, SidebarKind.Project).Label);
        Assert.Empty(presenter.History.Recent());
    }

    [AppKitFact]
    public void A_label_is_renamed_as_a_label()
    {
        var (commands, presenter, _) = Commands();

        commands.Rename(Row(presenter, SidebarKind.Label), "house");

        Assert.Contains(presenter.Sidebar, n => n.Kind == SidebarKind.Label && n.Label == "house");
    }

    // ---- Deleting ------------------------------------------------------------------------------

    [AppKitFact]
    public void Delete_asks_first_and_does_nothing_until_told_to()
    {
        var (commands, presenter, _) = Commands();
        SidebarCommands.Question? asked = null;
        Action? go = null;
        commands.Confirm = (question, ok) =>
        {
            asked = question;
            go = ok;
        };

        commands.Run(AppCommand.DeleteSelection, Row(presenter, SidebarKind.Project));

        Assert.Equal("Delete the project “Work”?", asked?.Title);
        Assert.Equal("Delete Project", asked?.Go);
        Assert.Contains(presenter.Sidebar, n => n.Kind == SidebarKind.Project);

        go!();

        Assert.DoesNotContain(presenter.Sidebar, n => n.Kind == SidebarKind.Project && n.Id == "p1");
    }

    [AppKitFact]
    public void Each_kind_is_asked_about_in_its_own_words()
    {
        var (_, presenter, _) = Commands();

        Assert.Contains("every task", SidebarCommands.QuestionFor(Row(presenter, SidebarKind.Label)).Detail);
        Assert.Contains("sub-projects", SidebarCommands.QuestionFor(Row(presenter, SidebarKind.Project)).Detail);
    }

    // ---- The rest ------------------------------------------------------------------------------

    [AppKitFact]
    public void Favourite_stars_the_project_and_then_takes_it_off()
    {
        var (commands, presenter, _) = Commands();

        commands.Run(AppCommand.ToggleFavourite, Row(presenter, SidebarKind.Project));
        var starred = Row(presenter, SidebarKind.Project);
        Assert.True(starred.IsFavorite);
        Assert.Equal("Remove from Favourites", Label(commands, AppCommand.ToggleFavourite, starred));

        commands.Run(AppCommand.ToggleFavourite, starred);
        Assert.False(Row(presenter, SidebarKind.Project).IsFavorite);
    }

    [AppKitFact]
    public void Move_down_puts_the_project_below_the_next_one()
    {
        var (commands, presenter, _) = Commands(prepare: store =>
            store.PutResource("projects", "p2", """{"id":"p2","name":"Home","child_order":2}"""));
        var work = Row(presenter, SidebarKind.Project);

        Assert.False(commands.State(AppCommand.MoveSelectionUp, work).Enabled);
        commands.Run(AppCommand.MoveSelectionDown, work);

        Assert.Equal(["Home", "Work"], Projects(presenter));
    }

    [AppKitFact]
    public void Show_in_Todoist_opens_the_projects_page()
    {
        var (commands, presenter, said) = Commands();
        var opened = new List<string>();
        commands.Open = link =>
        {
            opened.Add(link);
            return true;
        };

        commands.Run(AppCommand.ShowSelectionInTodoist, Row(presenter, SidebarKind.Project));

        Assert.Single(opened);
        Assert.Contains("p1", opened[0]);
        Assert.Empty(said);
    }

    [AppKitFact]
    public void A_project_Todoist_hasnt_got_yet_is_greyed_and_opens_nothing()
    {
        var (commands, presenter, _) = Commands();
        var opened = new List<string>();
        commands.Open = link =>
        {
            opened.Add(link);
            return true;
        };
        presenter.AddProject("Garden");
        var made = presenter.Sidebar.Single(n => n.Kind == SidebarKind.Project && n.Label == "Garden");

        Assert.False(commands.State(AppCommand.ShowSelectionInTodoist, made).Enabled);
        commands.Run(AppCommand.ShowSelectionInTodoist, made);

        Assert.Empty(opened);
    }

    [AppKitFact]
    public async Task Nothing_runs_while_the_token_is_turned_away()
    {
        var api = new FakeApi { Throw = new TodoistAuthException("rejected") };
        var presenter = FakeAccount.Presenter(api);
        var commands = new SidebarCommands(presenter, FakeAccount.Commands(presenter), _ => { });
        await Assert.ThrowsAsync<TodoistAuthException>(() => presenter.SyncAsync(TestContext.Current.CancellationToken));
        Assert.True(presenter.ReconnectNeeded);

        var asked = false;
        commands.AskName = (_, _) => asked = true;
        commands.Run(AppCommand.NewProject, null);

        Assert.False(asked);
        Assert.False(commands.State(AppCommand.RenameSelection, Row(presenter, SidebarKind.Project)).Enabled);
    }

    [AppKitFact]
    public void A_row_the_role_doesnt_let_change_says_why_and_asks_nothing()
    {
        var (commands, presenter, said) = Commands(store =>
        {
            store.PutResource("workspaces", "ws", """{"id":"ws","name":"Workspace","role":"MEMBER"}""");
            store.PutResource("projects", "w", """{"id":"w","name":"Team","workspace_id":"ws","role":"COMPLETE_ONLY"}""");
        });
        var team = presenter.Sidebar.Single(n => n.Kind == SidebarKind.Project && n.Id == "w");
        var asked = false;
        commands.Confirm = (_, _) => asked = true;
        commands.BeginRename = _ => asked = true;

        commands.Run(AppCommand.RenameSelection, team);
        commands.Run(AppCommand.DeleteSelection, team);

        Assert.Equal(["Your role in Team doesn't let you change the project.", "Your role in Team doesn't let you delete the project."], said);
        Assert.False(asked);

        // Nothing to say of a row the command was never for.
        Assert.Null(commands.Refusal(AppCommand.DeleteSelection, Row(presenter, SidebarKind.SmartView)));
        Assert.Null(commands.Refusal(AppCommand.DeleteSelection, null));
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static (SidebarCommands Commands, MainPresenter Presenter, List<string> Said) Commands(Action<InMemorySnapshotStore>? prepare = null)
    {
        var presenter = FakeAccount.Presenter(prepare: prepare);
        var said = new List<string>();
        return (new SidebarCommands(presenter, FakeAccount.Commands(presenter), said.Add), presenter, said);
    }

    /// <summary>The first row of a kind, from its own place in the tree rather than under Favourites.</summary>
    private static SidebarNode Row(MainPresenter presenter, SidebarKind kind)
        => presenter.Sidebar.First(n => n.Kind == kind && n.Key == SidebarKeys.For(n.Kind, n.Id));

    private static string[] Projects(MainPresenter presenter)
        => presenter.Sidebar.Where(n => n.Kind == SidebarKind.Project && n.Key == SidebarKeys.For(n.Kind, n.Id)).Select(n => n.Label).ToArray();

    private static string Label(SidebarCommands commands, AppCommand command, SidebarNode? node)
        => SidebarCommands.Label(command, commands.State(command, node), node);
}
