namespace Termyn.Presentation;

/// <summary>
/// Where a selection in the outline goes when it can't stay on the row it's on.
/// </summary>
/// <remarks>
/// It lands on a heading, which has no task behind it, or the rows are replaced under it, or its own
/// row is about to be hidden. Where it goes is only index arithmetic over the rows, and the same
/// whatever draws them.
/// </remarks>
public static class OutlineSelection
{
    /// <summary>
    /// The row to carry a selection on to, having landed on a heading.
    /// </summary>
    /// <remarks>
    /// The way it was already going, so an arrow key keeps its direction and a click on a heading
    /// takes the day it heads. Turned round at either end, where carrying on would mean leaving
    /// the list — the top of Upcoming is a heading, and arriving there from below has to land on
    /// something.
    /// </remarks>
    /// <param name="rows">The outline's rows, headings and all</param>
    /// <param name="index">The heading the selection landed on</param>
    /// <param name="lastOnTask">The last row the selection settled on that was a task, or -1 for none</param>
    /// <returns>The row to take instead, or null when there's no task either way</returns>
    public static int? PastHeading(IReadOnlyList<TaskRow> rows, int index, int lastOnTask)
    {
        var forwards = index > lastOnTask;

        return Task(index, forwards ? 1 : -1) ?? Task(index, forwards ? -1 : 1);

        int? Task(int from, int step)
        {
            for (var at = from + step; at >= 0 && at < rows.Count; at += step)
                if (!rows[at].IsHeading)
                    return at;

            return null;
        }
    }

    /// <summary>
    /// Which copy of its task a row is, for finding the same one again once the rows are replaced.
    /// </summary>
    /// <remarks>
    /// Grouped by label, a task is listed under each of its labels.
    /// </remarks>
    /// <param name="rows">The outline's rows</param>
    /// <param name="index">The row, or -1 for none</param>
    /// <returns>How many rows above it are the same task</returns>
    public static int CopyAt(IReadOnlyList<TaskRow> rows, int index)
    {
        if (index < 0 || index >= rows.Count) return 0;

        var copy = 0;
        for (var i = 0; i < index; i++)
        {
            if (rows[i].Id == rows[index].Id) copy++;
        }

        return copy;
    }

    /// <summary>The row a copy of a task is on.</summary>
    /// <param name="rows">The outline's rows</param>
    /// <param name="id">The task</param>
    /// <param name="copy">Which copy of it, from <see cref="CopyAt"/></param>
    /// <returns>That copy's row, the last copy's when there aren't that many now, or null for none</returns>
    public static int? RowOf(IReadOnlyList<TaskRow> rows, string id, int copy)
    {
        int? found = null;

        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Id != id) continue;

            found = i;
            if (copy-- == 0) break;
        }

        return found;
    }

    /// <summary>The row of the task a row's own task is filed under.</summary>
    /// <param name="rows">The outline's rows</param>
    /// <param name="index">The row, or -1 for none</param>
    /// <returns>The parent's row, or null for one at the top</returns>
    public static int? ParentOf(IReadOnlyList<TaskRow> rows, int index)
    {
        if (index < 0 || index >= rows.Count) return null;

        for (var i = index - 1; i >= 0 && !rows[i].IsHeading; i--)
        {
            if (rows[i].Depth < rows[index].Depth) return i;
        }

        return null;
    }

    /// <summary>
    /// The row a selection should move to before its own is folded away.
    /// </summary>
    /// <param name="rows">The outline's rows, as they are before the fold</param>
    /// <param name="index">The selected row, or -1 for none</param>
    /// <param name="id">The task being folded, or null for every one of them</param>
    /// <param name="broughtInOnly">Whether the view's showing sub-tasks, where a fold hides only the ones brought in</param>
    /// <returns>The row that'll still be there, or null when the selected one will be</returns>
    public static int? FoldedInto(IReadOnlyList<TaskRow> rows, int index, string? id, bool broughtInOnly)
    {
        int? into = null;

        for (var at = index; ParentOf(rows, at) is { } parent && (!broughtInOnly || rows[at].BroughtIn); at = parent)
        {
            if (id is null) into = parent;
            else if (rows[parent].Id == id) return parent;
        }

        return into;
    }
}
