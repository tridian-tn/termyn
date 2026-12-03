namespace Termyn.Presentation;

/// <summary>
/// Which of the outline's columns there are, which show to begin with, and which the user has
/// chosen to show.
/// </summary>
/// <remarks>
/// The same answer on both platforms, and here rather than in either window so the choice can be
/// read back out of the settings and tested without standing a list up.
/// </remarks>
public static class OutlineColumns
{
    /// <summary>
    /// Every column the outline can show, in the order they're laid out. Task is always first.
    /// </summary>
    /// <remarks>
    /// Section sits beside Project, since it says where the task is filed as well, and the two days
    /// that are about the task's history go after everything about what's still to do.
    /// </remarks>
    public static IReadOnlyList<TaskColumn> All { get; } =
    [
        TaskColumn.Content,
        TaskColumn.Priority,
        TaskColumn.Project,
        TaskColumn.Section,
        TaskColumn.Due,
        TaskColumn.Deadline,
        TaskColumn.Labels,
        TaskColumn.Created,
        TaskColumn.Completed,
    ];

    /// <summary>
    /// Whether a column shows before the user has chosen.
    /// </summary>
    /// <remarks>
    /// The six the outline has always had. A column added since starts hidden, so a layout somebody
    /// has arranged doesn't gain a column they never asked for.
    /// </remarks>
    /// <param name="column">The column</param>
    /// <returns>True for one shown to begin with</returns>
    public static bool ShownAtFirst(TaskColumn column)
        => column is TaskColumn.Content or TaskColumn.Priority or TaskColumn.Project
            or TaskColumn.Due or TaskColumn.Deadline or TaskColumn.Labels;

    /// <summary>Whether a column can be hidden. Every one but the task's own.</summary>
    /// <param name="column">The column</param>
    /// <returns>False for the task's column</returns>
    public static bool CanHide(TaskColumn column) => column != TaskColumn.Content && All.Contains(column);

    /// <summary>The columns shown before the user has chosen, in their order.</summary>
    public static IReadOnlyList<TaskColumn> Defaults { get; } = All.Where(ShownAtFirst).ToList();

    /// <summary>
    /// The columns to show, in their order, from what the settings say of each.
    /// </summary>
    /// <remarks>
    /// A column the settings don't name takes its default, which is what an older file with nothing
    /// saved gets for all of them. A name that isn't a column is passed over, and the task's own
    /// column shows whatever the file says.
    /// </remarks>
    /// <param name="saved">Whether each is showing, by the column's name, however it's cased</param>
    /// <returns>The columns to show</returns>
    public static IReadOnlyList<TaskColumn> Shown(IReadOnlyDictionary<string, bool> saved)
    {
        var said = new Dictionary<TaskColumn, bool>();
        foreach (var (name, shown) in saved)
        {
            if (Named(name) is { } column) said[column] = shown;
        }

        return All
            .Where(c => !CanHide(c) || (said.TryGetValue(c, out var shown) ? shown : ShownAtFirst(c)))
            .ToList();
    }

    /// <summary>
    /// The column a name in the settings is, or null when it's none the outline has.
    /// </summary>
    /// <remarks>
    /// Matched against each column's own name, however it's cased. <see cref="Enum.TryParse{T}(string, bool, out T)"/>
    /// alone takes a number as well, so a hand-edited <c>"2"</c> would have been read as Project.
    /// </remarks>
    /// <param name="name">The name as the file has it</param>
    /// <returns>The column, or null</returns>
    public static TaskColumn? Named(string name)
        => All.Where(c => string.Equals(c.ToString(), name, StringComparison.OrdinalIgnoreCase)).Cast<TaskColumn?>().FirstOrDefault();

    /// <summary>
    /// What to save of the columns showing: whether each one that can be hidden is.
    /// </summary>
    /// <param name="shown">The columns showing</param>
    /// <returns>Whether each is showing, by the column's name</returns>
    public static IReadOnlyDictionary<string, bool> Saved(IEnumerable<TaskColumn> shown)
    {
        var showing = shown.ToHashSet();
        return All.Where(CanHide).ToDictionary(c => c.ToString(), showing.Contains);
    }

    /// <summary>Where a column goes among those showing, so it lands in its own place.</summary>
    /// <param name="column">The column being shown</param>
    /// <param name="shown">The columns already showing, in their order</param>
    /// <returns>The index to put it at</returns>
    public static int PlaceAmong(TaskColumn column, IReadOnlyList<TaskColumn> shown)
    {
        var rank = Rank(column);
        var place = 0;
        while (place < shown.Count && Rank(shown[place]) < rank) place++;

        return place;

        static int Rank(TaskColumn c) => All.TakeWhile(each => each != c).Count();
    }
}
