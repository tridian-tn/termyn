using Termyn.Core.Model;
using Termyn.Core.Settings;

namespace Termyn.Presentation;

public enum SidebarKind
{
    SmartView,
    Project,
    Section,
    Label,
    Filter,

    /// <summary>A filter a team shares, which Todoist numbers apart from the account's own.</summary>
    WorkspaceFilter,

    /// <summary>A team's folder, with its projects beneath it. Not selectable, as a heading isn't.</summary>
    Folder,

    /// <summary>A group label such as "Favourites". Not selectable.</summary>
    Header,
}

/// <summary>
/// A view offered somewhere with no tree to show its shape — the tray menu.
/// </summary>
/// <param name="Key">The sidebar row to open</param>
/// <param name="Label">
/// What to call it where nothing else says what it is: a label wears its <c>@</c>, and a section
/// names the project it's in, since the same section name in two projects is common
/// </param>
public sealed record RecentView(string Key, string Label);

/// <summary>One row of the sidebar tree, already flattened with its indent depth.</summary>
/// <param name="Key">
/// Identifies this row uniquely. A favourited project appears twice — once under Favourites and
/// once in the tree — so the id alone can't tell the two rows apart.
/// </param>
public sealed record SidebarNode(
    SidebarKind Kind,
    string Id,
    string Label,
    int Depth,
    string Key,
    bool IsFavorite = false,
    SmartView? View = null,
    int Count = 0,

    /// <summary>
    /// The colour Todoist gives it, for the rows that have one — projects, labels and filters.
    /// </summary>
    /// <remarks>
    /// Null on everything else: a smart view, a section and a heading are Termyn's own furniture
    /// rather than the account's, and a dot beside them would be inventing something Todoist
    /// doesn't say. Resolved here so nothing drawing a row has to know what Todoist's names mean.
    /// </remarks>
    Rgb? Colour = null,

    /// <summary>
    /// Whether the row is the account's Inbox project, which Todoist won't let be renamed or
    /// deleted, and keeps at the top whatever its order says.
    /// </summary>
    bool IsInbox = false,

    /// <summary>
    /// The name of the team a shared filter belongs to, for saying whose it is where there's no
    /// heading over it. Null on everything else.
    /// </summary>
    string? Team = null)
{
    /// <summary>
    /// Whether the row sits in the dot column, and so starts where a dot would leave it.
    /// </summary>
    /// <remarks>
    /// Anything with a colour has a dot of its own. A section has none, but it lives under a
    /// project that does, and leaving it at the tree's own left edge cancelled out the one level of
    /// indent it gets: a section sat under its project's name rather than in from it.
    ///
    /// Headings and the smart views above them are outside that column and keep the edge they had.
    /// </remarks>
    public bool SitsInDotColumn => Colour is not null || Kind == SidebarKind.Section;

    /// <summary>
    /// Whether the row is a view that can be opened, rather than a heading or a folder that's only
    /// there to group the rows under it.
    /// </summary>
    public bool Opens => Kind is not (SidebarKind.Header or SidebarKind.Folder);
}

/// <summary>
/// Builds the keys that identify sidebar rows. Todoist ids are only unique within a resource type,
/// so the kind is part of the key: without it a project and a filter that happen to share an id
/// would be the same row as far as the tree is concerned.
/// </summary>
public static class SidebarKeys
{
    public static string For(SidebarKind kind, string id) => kind switch
    {
        SidebarKind.SmartView => id,
        SidebarKind.Project => "project:" + id,
        SidebarKind.Section => "section:" + id,
        SidebarKind.Label => "label:" + id,
        SidebarKind.Filter => "filter:" + id,
        SidebarKind.WorkspaceFilter => "workspace-filter:" + id,
        SidebarKind.Folder => "folder:" + id,
        _ => "header:" + id,
    };

    /// <summary>The same row as it appears under Favourites, which is a row of its own.</summary>
    public static string Favourite(SidebarKind kind, string id) => "favourite:" + For(kind, id);

    /// <summary>
    /// The id of the heading a workspace's projects sit under. Settings remember a folded heading
    /// by its id, so it's the workspace's id rather than its name, which can change.
    /// </summary>
    public static string WorkspaceHeading(string workspaceId) => WorkspacePrefix + workspaceId;

    /// <summary>Whether a row is the heading over a workspace's projects.</summary>
    /// <param name="node">The sidebar row</param>
    /// <returns>True for a workspace's heading, false for any other row, other headings included</returns>
    public static bool IsWorkspaceHeading(SidebarNode node)
        => node.Kind == SidebarKind.Header && node.Id.StartsWith(WorkspacePrefix, StringComparison.Ordinal);

    /// <summary>The id of the heading a team's filters sit under, by the workspace's id as above.</summary>
    /// <param name="workspaceId">The workspace's id</param>
    /// <returns>The heading's id, which isn't the one over the workspace's projects</returns>
    public static string WorkspaceFiltersHeading(string workspaceId) => "workspace-filters:" + workspaceId;

    private const string WorkspacePrefix = "workspace:";
}

/// <summary>
/// What the outline is currently showing. A label is held by name rather than id, because that is
/// how tasks refer to labels.
/// </summary>
public sealed record ViewSelection(
    SmartView? View = SmartView.Today,
    string? ProjectId = null,
    string? SectionId = null,
    string? LabelName = null,
    string? FilterId = null,
    string? WorkspaceFilterId = null)
{
    public static readonly ViewSelection Default = new();

    public static ViewSelection Of(SmartView view) => new(view);

    public static ViewSelection OfProject(string projectId) => new(null, projectId);

    public static ViewSelection OfSection(string sectionId) => new(null, null, sectionId);

    public static ViewSelection OfLabel(string labelName) => new(null, null, null, labelName);

    public static ViewSelection OfFilter(string filterId) => new(null, null, null, null, filterId);

    /// <summary>A filter a team shares.</summary>
    public static ViewSelection OfWorkspaceFilter(string filterId) => new(View: null, WorkspaceFilterId: filterId);

    /// <summary>The sidebar row this selection corresponds to.</summary>
    public string Key => this switch
    {
        { View: { } view } => SidebarKeys.For(SidebarKind.SmartView, view.ToString()),
        { ProjectId: { } project } => SidebarKeys.For(SidebarKind.Project, project),
        { SectionId: { } section } => SidebarKeys.For(SidebarKind.Section, section),
        { LabelName: { } label } => SidebarKeys.For(SidebarKind.Label, label),
        { FilterId: { } filter } => SidebarKeys.For(SidebarKind.Filter, filter),
        { WorkspaceFilterId: { } filter } => SidebarKeys.For(SidebarKind.WorkspaceFilter, filter),
        _ => string.Empty,
    };
}
