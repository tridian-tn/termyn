using Termyn.Core.Model;

namespace Termyn.Presentation;

/// <summary>One thing at the top level of a workspace: a folder with its projects, or a project on its own.</summary>
/// <param name="Folder">The folder, or null for a project that isn't in one</param>
/// <param name="Projects">The folder's projects in order, or just the one</param>
public sealed record WorkspaceEntry(Folder? Folder, IReadOnlyList<Project> Projects);

/// <summary>
/// Puts a team workspace's folders and projects in the order Todoist shows them.
/// </summary>
/// <remarks>
/// Folders and the projects outside them are ordered as one list, so a folder can come between two
/// projects. Inside a folder its projects go by the same measure.
/// </remarks>
public static class WorkspaceTree
{
    /// <summary>
    /// A workspace's top level, in order.
    /// </summary>
    /// <remarks>
    /// A folder holding nothing the account can see is left out, since there'd be nothing to unfold.
    /// A project whose folder isn't held is listed on its own rather than lost.
    /// </remarks>
    /// <param name="workspace">The workspace, or null when it hasn't synced, which leaves the order as the team has it</param>
    /// <param name="projects">Its projects, less any that sit under another project</param>
    /// <param name="folders">Its folders</param>
    /// <returns>Each folder and each project outside one</returns>
    public static IReadOnlyList<WorkspaceEntry> Of(Workspace? workspace, IEnumerable<Project> projects, IEnumerable<Folder> folders)
    {
        var held = folders.Where(f => f.Id.Length > 0).DistinctBy(f => f.Id, StringComparer.Ordinal).ToDictionary(f => f.Id, StringComparer.Ordinal);
        var places = new List<Place>();

        foreach (var group in projects.GroupBy(p => p.FolderId is { } id ? held.GetValueOrDefault(id) : null))
        {
            var own = group.Select(p => new Place(p.Name, p.Id, p.ChildOrder, p.TeamOrder, new WorkspaceEntry(null, [p])));

            if (group.Key is not { } folder)
            {
                places.AddRange(own);
                continue;
            }

            var inside = Sorted(own, workspace).SelectMany(p => p.Entry.Projects).ToList();
            places.Add(new Place(folder.Name, folder.Id, folder.ChildOrder, folder.TeamOrder, new WorkspaceEntry(folder, inside)));
        }

        return Sorted(places, workspace).Select(p => p.Entry).ToList();
    }

    /// <summary>A folder or a project, with everything it can be ordered by.</summary>
    private sealed record Place(string Name, string Id, int ChildOrder, TeamOrder TeamOrder, WorkspaceEntry Entry);

    private static IOrderedEnumerable<Place> Sorted(IEnumerable<Place> places, Workspace? workspace)
    {
        var ordered = workspace switch
        {
            { Sort: WorkspaceSort.ByName } => places.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
            { Sort: WorkspaceSort.ByNameReversed } => places.OrderByDescending(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
            { HasOwnOrder: true } => places.OrderBy(p => p.ChildOrder),

            // One without a key hasn't been given its place yet, and goes after those that have. With
            // no keys at all it's the number the key took over from.
            _ => places
                .OrderBy(p => p.TeamOrder.Key is null)
                .ThenBy(p => p.TeamOrder.Key, StringComparer.Ordinal)
                .ThenBy(p => p.TeamOrder.Number)
                .ThenBy(p => p.ChildOrder),
        };

        return ordered.ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal);
    }
}
