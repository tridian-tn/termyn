using Termyn.Presentation;

namespace Termyn.Presentation.Tests;

/// <summary>The Group By entries, in the View menu and on a column header's right-click.</summary>
public class GroupByCommandTests
{
    private static readonly AppCommand[] GroupBy =
    [
        AppCommand.GroupByNone,
        AppCommand.GroupByPriority,
        AppCommand.GroupByProject,
        AppCommand.GroupByDue,
        AppCommand.GroupByDeadline,
        AppCommand.GroupByLabels,
    ];

    [Fact]
    public void The_column_grouped_by_is_ticked_and_none_of_the_others()
    {
        var context = new CommandContext(GroupedBy: TaskColumn.Labels, Groupable: [TaskColumn.Priority, TaskColumn.Labels]);

        Assert.Equal(
            [AppCommand.GroupByLabels],
            GroupBy.Where(c => Commands.StateOf(c, context).Checked).ToArray());
    }

    [Fact]
    public void None_is_ticked_while_the_view_is_not_grouped_by_a_column()
    {
        var ungrouped = new CommandContext(Groupable: [TaskColumn.Priority]);
        var grouped = new CommandContext(GroupedBy: TaskColumn.Priority, Groupable: [TaskColumn.Priority]);

        Assert.Equal("None", Commands.StateOf(AppCommand.GroupByNone, ungrouped).Label);
        Assert.True(Commands.StateOf(AppCommand.GroupByNone, ungrouped).Checked);
        Assert.False(Commands.StateOf(AppCommand.GroupByNone, grouped).Checked);
        Assert.True(Commands.StateOf(AppCommand.GroupByNone, grouped).Enabled);
    }

    [Fact]
    public void A_column_the_view_can_not_be_grouped_by_is_greyed()
    {
        // Upcoming, which is already under a heading for each day.
        var context = new CommandContext(Groupable: [TaskColumn.Priority, TaskColumn.Project, TaskColumn.Deadline, TaskColumn.Labels]);

        Assert.False(Commands.StateOf(AppCommand.GroupByDue, context).Enabled);
        Assert.True(Commands.StateOf(AppCommand.GroupByDeadline, context).Enabled);
    }

    [Fact]
    public void With_nothing_to_group_by_every_entry_is_greyed()
    {
        Assert.All(GroupBy, c => Assert.False(Commands.StateOf(c, CommandContext.Empty).Enabled));
    }

    [Fact]
    public void Each_entry_names_its_column_and_back()
    {
        foreach (var command in GroupBy)
        {
            var column = Commands.GroupColumnOf(command);

            Assert.NotNull(column);
            if (column != TaskColumn.None) Assert.Equal(command, Commands.GroupCommandFor(column.Value));
        }

        Assert.Null(Commands.GroupColumnOf(AppCommand.SortDefault));
        Assert.Equal(AppCommand.None, Commands.GroupCommandFor(TaskColumn.Content));
    }

    [Fact]
    public void An_ungrouped_header_offers_only_its_own_column()
    {
        Assert.Equal([AppCommand.GroupByProject], Grouping(Menus.HeaderContext(TaskColumn.Project, grouped: false)).Select(e => e.Command).ToArray());
    }

    [Fact]
    public void A_grouped_header_offers_its_own_column_and_stop_grouping()
    {
        var entries = Grouping(Menus.HeaderContext(TaskColumn.Project, grouped: true));

        Assert.Equal([AppCommand.GroupByProject, AppCommand.GroupByNone], entries.Select(e => e.Command).ToArray());
        Assert.Equal([null, "Stop grouping"], entries.Select(e => e.Label).ToArray());
        Assert.False(entries[1].SeparatorBefore);
    }

    [Fact]
    public void The_task_column_header_offers_stop_grouping_or_no_grouping_at_all()
    {
        Assert.Empty(Grouping(Menus.HeaderContext(TaskColumn.Content, grouped: false)));
        Assert.Equal([AppCommand.GroupByNone], Grouping(Menus.HeaderContext(TaskColumn.Content, grouped: true)).Select(e => e.Command).ToArray());
    }

    /// <summary>A header menu's grouping entries, which come before its columns.</summary>
    private static List<MenuEntry> Grouping(IReadOnlyList<MenuEntry> entries)
        => entries.TakeWhile(e => Commands.ShownColumnOf(e.Command) is null).ToList();

    [Fact]
    public void The_view_menu_holds_every_group_by_entry()
    {
        Assert.Equal(GroupBy.Order(), Menus.Commands(Menus.Bar).Where(GroupBy.Contains).Order());
    }
}
