using System.Globalization;
using Termyn.Core;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The one way into an edit of the sidebar itself, whether it came from a right-click, the File
/// menu, a key or a drag.
/// </summary>
/// <remarks>
/// The sidebar's counterpart to <see cref="TaskCommands"/>: what a command is called and whether it
/// can run come from <see cref="Commands.StateOf"/>, which the Windows Organise menu and sidebar
/// menu read too, asked about the row rather than a task. Only the wording is the Mac's own. What
/// asks the user anything — a name, or whether to go ahead with a delete — is the window's, handed
/// in, so what's decided here can be tried without a window.
/// </remarks>
internal sealed class SidebarCommands(MainPresenter presenter, TaskCommands tasks, Action<string> say)
{
    /// <summary>
    /// The sidebar commands this window offers, which is all of <see cref="Menus.SidebarContext"/>
    /// and the two that make something new. One added there stays out of the Mac's menu until it's
    /// listed here and <see cref="Run"/> answers it.
    /// </summary>
    public static readonly IReadOnlySet<AppCommand> Offered = new HashSet<AppCommand>
    {
        AppCommand.RenameSelection,
        AppCommand.DeleteSelection,
        AppCommand.ToggleFavourite,
        AppCommand.MoveSelectionUp,
        AppCommand.MoveSelectionDown,
        AppCommand.ShowSelectionInTodoist,
        AppCommand.NewProject,
        AppCommand.NewSection,
    };

    /// <summary>Opens the in-place editor on a row's name. Set by the sidebar.</summary>
    public Action<SidebarNode>? BeginRename { get; set; }

    /// <summary>
    /// Asks whether to go ahead with something that can't be taken back, and does it if so. Set by
    /// the window, which asks in a sheet.
    /// </summary>
    public Action<Question, Action>? Confirm { get; set; }

    /// <summary>Asks for a name, and does something with it if one's given. Set by the window.</summary>
    public Action<NameRequest, Action<string>>? AskName { get; set; }

    /// <summary>Opens a link in the browser. The system's own unless a test says otherwise.</summary>
    public Func<string, bool> Open { get; set; } = link => NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl(link));

    /// <summary>What's asked before a delete: the question, and what goes with the answer.</summary>
    /// <param name="Title">The question</param>
    /// <param name="Detail">What else goes, and that it goes for good</param>
    /// <param name="Go">The button that goes ahead, named for what it does</param>
    public sealed record Question(string Title, string Detail, string Go);

    /// <summary>What's asked for when something new needs a name.</summary>
    /// <param name="Title">What's being made</param>
    /// <param name="Prompt">What to type</param>
    /// <param name="Go">The button that makes it</param>
    public sealed record NameRequest(string Title, string Prompt, string Go);

    /// <summary>What the presenter would say of a command over a sidebar row, as the menus read it.</summary>
    /// <param name="command">The command</param>
    /// <param name="node">The row it'd act on, or null for none</param>
    public CommandState State(AppCommand command, SidebarNode? node) => Commands.StateOf(command, new CommandContext(
        Selection: node,
        SelectionAbilities: presenter.SelectionAbilitiesFor(node),
        ReconnectNeeded: presenter.ReconnectNeeded));

    /// <summary>
    /// Why a command can't be run on a row, where it's the project that won't have it.
    /// </summary>
    /// <param name="command">The command</param>
    /// <param name="node">The row it'd act on, or null for none</param>
    /// <returns>The reason, or null when there's nothing to say: it can run, or the row's the wrong kind for it</returns>
    public string? Refusal(AppCommand command, SidebarNode? node)
        => node is null || presenter.ReconnectNeeded ? null : presenter.RefusalFor(command, node);

    /// <summary>What a command is called on a Mac, in the words and case its menus use.</summary>
    /// <param name="command">The command</param>
    /// <param name="state">How it stands, for the entries this window has no words of its own for</param>
    /// <param name="node">The row it's for, which most of the names follow</param>
    public static string Label(AppCommand command, CommandState state, SidebarNode? node)
    {
        var section = node?.Kind == SidebarKind.Section;
        var label = node?.Kind == SidebarKind.Label;

        return command switch
        {
            // Named for the kind of row, as the portable words are, and for a project when it's
            // greyed: what the entry is for, said over a row it can't be used on.
            AppCommand.RenameSelection when node?.Kind == SidebarKind.Folder => Strings.RenameFolder,
            AppCommand.RenameSelection => section ? Strings.RenameSection : label ? Strings.RenameLabel : Strings.RenameProject,
            AppCommand.DeleteSelection => section ? Strings.DeleteSection : label ? Strings.DeleteLabel : Strings.DeleteProject,
            AppCommand.ToggleFavourite => node is { IsFavorite: true } ? Strings.RemoveFromFavourites : Strings.AddToFavourites,
            AppCommand.MoveSelectionUp => section ? Strings.MoveSectionUp : Strings.MoveProjectUp,
            AppCommand.MoveSelectionDown => section ? Strings.MoveSectionDown : Strings.MoveProjectDown,
            AppCommand.ShowSelectionInTodoist => node?.Kind is SidebarKind.Filter or SidebarKind.WorkspaceFilter ? Strings.ShowFilterInTodoist : Strings.ShowProjectInTodoist,
            AppCommand.NewProject => Strings.MenuNewProject,
            AppCommand.NewSection => Strings.MenuNewSection,
            _ => state.Label,
        };
    }

    /// <summary>
    /// Runs a command on a sidebar row, if it can run now, and says why if the project won't have it.
    /// </summary>
    /// <remarks>
    /// Asked again here rather than trusted to whatever reached it: a menu is checked when it opens,
    /// but Return and Delete in the sidebar reach this with no menu having been asked.
    /// </remarks>
    /// <param name="command">The command</param>
    /// <param name="node">The row it's for, or null for New Project, which needs none</param>
    public void Run(AppCommand command, SidebarNode? node)
    {
        if (!State(command, node).Enabled)
        {
            if (Refusal(command, node) is { } refusal) say(refusal);
            return;
        }

        switch (command)
        {
            case AppCommand.NewProject:
                AskName?.Invoke(
                    new NameRequest(Strings.NewProjectTitle, Strings.NewProjectPrompt, Strings.Create),
                    name => tasks.Guarded(() => presenter.AddProject(name)));
                return;
        }

        if (node is null)
            return;

        switch (command)
        {
            case AppCommand.NewSection:
                AskName?.Invoke(
                    new NameRequest(string.Format(CultureInfo.CurrentCulture, Strings.NewSectionTitle, node.Label), Strings.NewSectionPrompt, Strings.Create),
                    name => tasks.Guarded(() => presenter.AddSection(name, node.Id)));
                break;

            case AppCommand.RenameSelection:
                BeginRename?.Invoke(node);
                break;

            case AppCommand.DeleteSelection:
                Confirm?.Invoke(QuestionFor(node), () => tasks.Guarded(() => Delete(node)));
                break;

            case AppCommand.ToggleFavourite:
                tasks.Guarded(() =>
                {
                    if (node.Kind == SidebarKind.Label)
                        presenter.ToggleLabelFavorite(node.Id);
                    else
                        presenter.ToggleProjectFavorite(node.Id);
                });
                break;

            case AppCommand.MoveSelectionUp:
                tasks.Guarded(() => presenter.MoveSelection(node, -1));
                break;

            case AppCommand.MoveSelectionDown:
                tasks.Guarded(() => presenter.MoveSelection(node, 1));
                break;

            case AppCommand.ShowSelectionInTodoist:
                // Worked out again now rather than when the menu opened: a sync in between can give
                // a project made here the server's id.
                if (Links.Openable(presenter.TodoistLinkForSelection(node)) is not { } link)
                    say(Strings.ShowProjectInTodoistNotYet);
                else if (!Open(link))
                    say(Strings.ShowInTodoistFailed);
                break;
        }
    }

    /// <summary>Gives a row the name typed over it on the sidebar.</summary>
    /// <remarks>Blank or unchanged is no rename, as it isn't for a task.</remarks>
    /// <param name="node">The row as it stood when the editing began</param>
    /// <param name="name">What was typed, or null when the editing was given up</param>
    public void Rename(SidebarNode node, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == node.Label)
            return;

        tasks.Guarded(() =>
        {
            switch (node.Kind)
            {
                case SidebarKind.Project:
                    presenter.RenameProject(node.Id, name);
                    break;

                case SidebarKind.Folder:
                    presenter.RenameFolder(node.Id, name);
                    break;

                case SidebarKind.Section:
                    presenter.RenameSection(node.Id, name);
                    break;

                case SidebarKind.Label:
                    presenter.RenameLabel(node.Id, name);
                    break;
            }
        });
    }

    /// <summary>Whether a row can be picked up to reorder it.</summary>
    public bool CanDrag(SidebarNode node) => presenter.CanDragInSidebar(node);

    /// <summary>Whether a row being dragged can be put down beside another.</summary>
    public bool CanDrop(SidebarNode dragged, SidebarNode beside, bool after) => presenter.CanDropInSidebar(dragged, beside, after);

    /// <summary>Puts a dragged row down beside another, and says whether that changed anything.</summary>
    public bool Drop(SidebarNode dragged, SidebarNode beside, bool after)
    {
        var dropped = false;
        tasks.Guarded(() => dropped = presenter.DropInSidebar(dragged, beside, after));
        return dropped;
    }

    /// <summary>
    /// What to ask before a row is deleted.
    /// </summary>
    /// <remarks>
    /// Asked at all because none of the three can be taken back once Todoist has it: it has no
    /// undelete for any of them. A label takes only itself off its tasks; a project or section
    /// takes its tasks with it, and the question says so.
    /// </remarks>
    public static Question QuestionFor(SidebarNode node) => node.Kind switch
    {
        SidebarKind.Label => new Question(
            string.Format(CultureInfo.CurrentCulture, Strings.DeleteLabelQuestion, node.Label),
            Strings.DeleteLabelDetail,
            Strings.DeleteLabel),

        SidebarKind.Section => new Question(
            string.Format(CultureInfo.CurrentCulture, Strings.DeleteSectionQuestion, node.Label),
            Strings.DeleteSectionDetail,
            Strings.DeleteSection),

        _ => new Question(
            string.Format(CultureInfo.CurrentCulture, Strings.DeleteProjectQuestion, node.Label),
            Strings.DeleteProjectDetail,
            Strings.DeleteProject),
    };

    private void Delete(SidebarNode node)
    {
        switch (node.Kind)
        {
            case SidebarKind.Project:
                presenter.DeleteProject(node.Id);
                break;

            case SidebarKind.Section:
                presenter.DeleteSection(node.Id);
                break;

            case SidebarKind.Label:
                presenter.DeleteLabel(node.Id);
                break;
        }
    }
}
