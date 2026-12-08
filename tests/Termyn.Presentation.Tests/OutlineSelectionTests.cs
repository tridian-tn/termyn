using Termyn.Core.Model;
using Termyn.Presentation;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Where a selection goes when it lands on a day's heading, which nothing may treat as a task.
/// </summary>
/// <remarks>
/// That the outline asks this when its selection lands on a heading, and publishes only where the
/// selection ends up, is the control's half, and tested with it in <c>HeadingRowTests</c>.
/// </remarks>
public class OutlineSelectionTests
{
    /// <summary>Two days, each headed, with two tasks under the first and two under the second.</summary>
    private static readonly IReadOnlyList<TaskRow> Rows =
    [
        Heading("1 Aug · Tomorrow"),
        Task("a", "First"),
        Task("b", "Second"),
        Heading("2 Aug · Sunday"),
        Task("c", "Third"),
        Task("d", "Fourth"),
    ];

    private static TaskRow Heading(string said)
        => new($"day:{said}", said, Priority.P4, string.Empty, string.Empty, [], IsHeading: true);

    private static TaskRow Task(string id, string content)
        => new(id, content, Priority.P4, "Work", string.Empty, []);

    [Fact]
    public void Arriving_on_a_heading_from_above_carries_on_down()
    {
        // From "Second", the row above the second heading, as ↓ would reach it.
        Assert.Equal(4, OutlineSelection.PastHeading(Rows, index: 3, lastOnTask: 2));
    }

    [Fact]
    public void Arriving_on_a_heading_from_below_carries_on_up()
    {
        // From "Third", the row below it, as ↑ would reach it.
        Assert.Equal(2, OutlineSelection.PastHeading(Rows, index: 3, lastOnTask: 4));
    }

    [Fact]
    public void The_heading_at_the_top_hands_the_selection_down_whichever_way_it_came()
    {
        // Nothing above it to carry on to, and the list starts on one in Upcoming — so arriving
        // there from below has to turn round rather than leave the selection on a heading.
        Assert.Equal(1, OutlineSelection.PastHeading(Rows, index: 0, lastOnTask: 1));
    }

    [Fact]
    public void A_heading_at_the_bottom_hands_the_selection_back_up()
    {
        // The other end, where carrying on down would leave the list.
        IReadOnlyList<TaskRow> rows = [.. Rows, Heading("3 Aug · Monday")];

        Assert.Equal(5, OutlineSelection.PastHeading(rows, index: 6, lastOnTask: 5));
    }

    [Fact]
    public void Nothing_to_land_on_either_way_is_said_rather_than_guessed()
    {
        IReadOnlyList<TaskRow> rows = [Heading("1 Aug · Tomorrow"), Heading("2 Aug · Sunday")];

        Assert.Null(OutlineSelection.PastHeading(rows, index: 1, lastOnTask: -1));
    }

    [Fact]
    public void A_selection_that_hasnt_been_on_a_task_yet_goes_down()
    {
        // A click on a heading before anything was selected takes the day it heads.
        Assert.Equal(4, OutlineSelection.PastHeading(Rows, index: 3, lastOnTask: -1));
    }

    // ---- A task listed more than once ----------------------------------------------------------

    [Fact]
    public void The_same_copy_of_a_task_is_found_again_in_new_rows()
    {
        TaskRow[] rows = [Placed("a"), Placed("b", 1), Placed("a"), Placed("c", 1)];

        Assert.Equal([0, 0, 1, 0], Enumerable.Range(0, 4).Select(i => OutlineSelection.CopyAt(rows, i)).ToArray());
        Assert.Equal(0, OutlineSelection.RowOf(rows, "a", 0));
        Assert.Equal(2, OutlineSelection.RowOf(rows, "a", 1));
    }

    [Fact]
    public void A_copy_that_has_gone_gives_way_to_the_last_one_left()
    {
        TaskRow[] rows = [Placed("b"), Placed("a")];

        Assert.Equal(1, OutlineSelection.RowOf(rows, "a", 2));
        Assert.Null(OutlineSelection.RowOf(rows, "gone", 0));
        Assert.Equal(0, OutlineSelection.CopyAt(rows, -1));
    }

    // ---- A row about to be folded away ---------------------------------------------------------

    [Fact]
    public void Folding_a_task_listed_twice_takes_the_selection_to_the_copy_above_it()
    {
        TaskRow[] rows = [Placed("a"), Placed("b", 1, true), Placed("a"), Placed("b", 1, true), Placed("c", 2, true)];

        Assert.Equal(0, OutlineSelection.FoldedInto(rows, 1, "a", broughtInOnly: true));
        Assert.Equal(2, OutlineSelection.FoldedInto(rows, 4, "a", broughtInOnly: true));
        Assert.Equal(2, OutlineSelection.FoldedInto(rows, 4, null, broughtInOnly: true));
    }

    [Fact]
    public void A_picked_task_stays_where_it_is_only_in_a_view_showing_sub_tasks()
    {
        TaskRow[] rows = [Placed("a"), Placed("b", 1), Placed("c", 2, true)];

        Assert.Null(OutlineSelection.FoldedInto(rows, 1, "a", broughtInOnly: true));
        Assert.Null(OutlineSelection.FoldedInto(rows, 2, "a", broughtInOnly: true));
        Assert.Equal(1, OutlineSelection.FoldedInto(rows, 2, null, broughtInOnly: true));

        Assert.Equal(0, OutlineSelection.FoldedInto(rows, 1, "a", broughtInOnly: false));
        Assert.Equal(0, OutlineSelection.FoldedInto(rows, 2, null, broughtInOnly: false));
    }

    [Fact]
    public void Nothing_selected_or_a_task_at_the_top_is_not_folded_into_anything()
    {
        TaskRow[] rows = [Placed("a"), Placed("b")];

        Assert.Null(OutlineSelection.FoldedInto(rows, -1, null, broughtInOnly: false));
        Assert.Null(OutlineSelection.FoldedInto(rows, 1, null, broughtInOnly: false));
        Assert.Null(OutlineSelection.FoldedInto(rows, 1, "a", broughtInOnly: false));
    }

    private static TaskRow Placed(string id, int depth = 0, bool broughtIn = false)
        => new(id, id, Priority.P4, string.Empty, string.Empty, [], Depth: depth, BroughtIn: broughtIn);
}
