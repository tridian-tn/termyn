using System.Globalization;
using Termyn.Core.Model;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Which of the outline's columns show: what the settings say, the Columns entries in the menus,
/// and what showing or hiding one does to the task column's width.
/// </summary>
public class ColumnChoiceTests
{
    private static readonly AppCommand[] ColumnCommands =
    [
        AppCommand.ColumnTask,
        AppCommand.ColumnPriority,
        AppCommand.ColumnProject,
        AppCommand.ColumnSection,
        AppCommand.ColumnDue,
        AppCommand.ColumnDeadline,
        AppCommand.ColumnLabels,
        AppCommand.ColumnCreated,
        AppCommand.ColumnCompleted,
    ];

    // ---- Read from the settings ----------------------------------------------------------------

    [Fact]
    public void A_file_that_says_nothing_shows_the_six_columns_there_have_always_been()
    {
        // Every settings file written before columns could be chosen.
        Assert.Equal(
            [TaskColumn.Content, TaskColumn.Priority, TaskColumn.Project, TaskColumn.Due, TaskColumn.Deadline, TaskColumn.Labels],
            OutlineColumns.Shown(new Dictionary<string, bool>()));
    }

    [Fact]
    public void What_the_file_says_of_a_column_is_read_however_it_is_cased()
    {
        var shown = OutlineColumns.Shown(new Dictionary<string, bool> { ["section"] = true, ["PRIORITY"] = false });

        Assert.Contains(TaskColumn.Section, shown);
        Assert.DoesNotContain(TaskColumn.Priority, shown);
    }

    [Fact]
    public void A_column_the_file_doesn_t_name_takes_its_own_default()
    {
        // One added in a later version than the file: it's neither shown nor taken for one the
        // user hid, it just starts where it starts.
        var shown = OutlineColumns.Shown(new Dictionary<string, bool> { ["Labels"] = false });

        Assert.Contains(TaskColumn.Due, shown);
        Assert.DoesNotContain(TaskColumn.Created, shown);
        Assert.DoesNotContain(TaskColumn.Labels, shown);
    }

    [Fact]
    public void The_task_column_shows_whatever_the_file_says()
    {
        var shown = OutlineColumns.Shown(new Dictionary<string, bool> { ["Content"] = false });

        Assert.Equal(TaskColumn.Content, shown[0]);
    }

    [Theory]
    [InlineData("Gone")]
    [InlineData("None")]
    [InlineData("2")]
    [InlineData("99")]
    public void A_name_that_is_no_column_is_passed_over(string name)
    {
        // A number is passed over as well: read as one, "2" would hide Project.
        Assert.Equal(OutlineColumns.Defaults, OutlineColumns.Shown(new Dictionary<string, bool> { [name] = false }));
        Assert.Equal(OutlineColumns.Defaults, OutlineColumns.Shown(new Dictionary<string, bool> { [name] = true }));
        Assert.Null(OutlineColumns.Named(name));
    }

    [Fact]
    public void Shown_columns_come_back_in_their_own_order_from_what_was_saved()
    {
        IReadOnlyList<TaskColumn> chosen = [TaskColumn.Content, TaskColumn.Section, TaskColumn.Labels, TaskColumn.Completed];

        var saved = OutlineColumns.Saved(chosen);

        Assert.Equal(chosen, OutlineColumns.Shown(saved));

        // The task column isn't saved: there's nothing to say about one that can't be hidden.
        Assert.DoesNotContain(nameof(TaskColumn.Content), saved.Keys);
    }

    // ---- Where a shown column goes -------------------------------------------------------------

    [Fact]
    public void A_column_shown_goes_in_its_own_place_among_the_others()
    {
        Assert.Equal(3, OutlineColumns.PlaceAmong(TaskColumn.Section, OutlineColumns.Defaults));
        Assert.Equal(6, OutlineColumns.PlaceAmong(TaskColumn.Created, OutlineColumns.Defaults));
        Assert.Equal(1, OutlineColumns.PlaceAmong(TaskColumn.Priority, [TaskColumn.Content, TaskColumn.Due]));
    }

    // ---- The task column's width ---------------------------------------------------------------

    [Fact]
    public void A_column_shown_takes_its_width_from_the_task_column()
        => Assert.Equal(280, StartupLayout.TaskColumnAfterShowing(400, 120, 96));

    [Fact]
    public void The_task_column_gives_up_no_more_than_takes_it_to_its_least()
        => Assert.Equal(StartupLayout.TaskColumnLeast, StartupLayout.TaskColumnAfterShowing(200, 120, 96));

    [Fact]
    public void A_task_column_already_below_its_least_is_left_alone_rather_than_widened()
        => Assert.Equal(100, StartupLayout.TaskColumnAfterShowing(100, 120, 96));

    [Fact]
    public void The_least_is_scaled_to_the_screen()
        => Assert.Equal(StartupLayout.Scaled(StartupLayout.TaskColumnLeast, 144), StartupLayout.TaskColumnAfterShowing(300, 120, 144));

    [Fact]
    public void A_column_hidden_gives_its_width_back_to_the_task_column()
        => Assert.Equal(520, StartupLayout.TaskColumnAfterHiding(400, 120, room: 900, others: 380));

    [Fact]
    public void A_column_hidden_gives_back_no_more_than_fills_the_outline()
        => Assert.Equal(450, StartupLayout.TaskColumnAfterHiding(400, 120, room: 800, others: 350));

    [Fact]
    public void A_task_column_already_past_the_outline_s_edge_is_left_alone_rather_than_narrowed()
        => Assert.Equal(400, StartupLayout.TaskColumnAfterHiding(400, 120, room: 600, others: 350));

    [Fact]
    public void A_column_shown_and_hidden_where_the_task_column_was_at_its_least_leaves_it_there()
    {
        // 600px of outline, with 500px of other columns: the task column's already at its least.
        var shown = StartupLayout.TaskColumnAfterShowing(StartupLayout.TaskColumnLeast, 120, 96);
        var hidden = StartupLayout.TaskColumnAfterHiding(shown, 120, room: 600, others: 500);

        Assert.Equal(StartupLayout.TaskColumnLeast, hidden);
    }

    [Theory]
    [InlineData(TaskColumn.Created)]
    [InlineData(TaskColumn.Completed)]
    public void The_history_columns_start_wide_enough_for_a_date_in_another_year(TaskColumn column)
    {
        using var spanish = new CultureScope("es-ES");

        Assert.Equal(
            StartupLayout.WidestDates(TaskColumn.Deadline, CultureInfo.CurrentCulture),
            StartupLayout.WidestDates(column, CultureInfo.CurrentCulture));
    }

    // ---- The Columns entries -------------------------------------------------------------------

    [Fact]
    public void Each_column_showing_is_ticked_and_none_of_the_others()
    {
        var context = new CommandContext(ShownColumns: [TaskColumn.Content, TaskColumn.Due, TaskColumn.Section]);

        Assert.Equal(
            [AppCommand.ColumnTask, AppCommand.ColumnSection, AppCommand.ColumnDue],
            ColumnCommands.Where(c => Commands.StateOf(c, context).Checked).ToArray());
    }

    [Fact]
    public void The_task_column_is_ticked_and_greyed_and_every_other_can_be_clicked()
    {
        var context = new CommandContext(ShownColumns: OutlineColumns.Defaults);

        var task = Commands.StateOf(AppCommand.ColumnTask, context);
        Assert.True(task.Checked);
        Assert.False(task.Enabled);

        Assert.All(ColumnCommands.Skip(1), c => Assert.True(Commands.StateOf(c, context).Enabled, c.ToString()));
    }

    [Fact]
    public void With_no_outline_to_ask_the_columns_are_greyed()
    {
        Assert.All(ColumnCommands.Append(AppCommand.ResetColumns), c => Assert.False(Commands.StateOf(c, CommandContext.Empty).Enabled, c.ToString()));
        Assert.True(Commands.StateOf(AppCommand.ResetColumns, new CommandContext(ShownColumns: OutlineColumns.Defaults)).Enabled);
    }

    [Fact]
    public void Every_column_has_one_command_and_each_command_one_column()
    {
        Assert.Equal(OutlineColumns.All, ColumnCommands.Select(c => Commands.ShownColumnOf(c)!.Value));
        Assert.All(OutlineColumns.All, c => Assert.Equal(c, Commands.ShownColumnOf(Commands.ShowCommandFor(c))));
        Assert.Null(Commands.ShownColumnOf(AppCommand.ResetColumns));
    }

    [Fact]
    public void The_palette_names_each_as_a_column_and_the_menus_by_its_name_alone()
    {
        var context = new CommandContext(ShownColumns: OutlineColumns.Defaults);

        Assert.Equal("Section column", Commands.StateOf(AppCommand.ColumnSection, context).Label);
        Assert.Equal("Section", Commands.ColumnName(TaskColumn.Section));
    }

    // ---- Where the entries sit -----------------------------------------------------------------

    [Theory]
    [InlineData(TaskColumn.Project, false)]
    [InlineData(TaskColumn.Content, true)]
    [InlineData(TaskColumn.None, false)]
    [InlineData(TaskColumn.None, true)]
    [InlineData(TaskColumn.Section, false)]
    public void A_header_menu_ends_with_every_column_then_reset(TaskColumn column, bool grouped)
    {
        var entries = Menus.HeaderContext(column, grouped);
        var columns = entries.SkipWhile(e => Commands.ShownColumnOf(e.Command) is null).ToList();

        Assert.Equal(ColumnCommands.Append(AppCommand.ResetColumns).ToArray(), columns.Select(e => e.Command).ToArray());
        Assert.Equal(OutlineColumns.All.Select(Commands.ColumnName).Append(null).ToArray(), columns.Select(e => e.Label).ToArray());

        // Ruled off from the grouping above, and Reset from the columns.
        Assert.True(columns[0].SeparatorBefore);
        Assert.True(columns[^1].SeparatorBefore);
        Assert.All(columns.Skip(1).SkipLast(1), e => Assert.False(e.SeparatorBefore));
    }

    [Theory]
    [InlineData(TaskColumn.None)]
    [InlineData(TaskColumn.Section)]
    [InlineData(TaskColumn.Created)]
    [InlineData(TaskColumn.Completed)]
    public void A_header_that_can_t_be_grouped_by_offers_the_columns_alone(TaskColumn column)
    {
        Assert.Equal(AppCommand.ColumnTask, Menus.HeaderContext(column, grouped: false)[0].Command);
    }

    [Theory]
    [InlineData(TaskColumn.None)]
    [InlineData(TaskColumn.Section)]
    public void A_header_that_can_t_be_grouped_by_still_offers_stop_grouping_while_grouped(TaskColumn column)
    {
        var entries = Menus.HeaderContext(column, grouped: true);

        Assert.Equal(AppCommand.GroupByNone, entries[0].Command);
        Assert.Equal(AppCommand.ColumnTask, entries[1].Command);
    }

    [Fact]
    public void The_view_menu_s_columns_are_the_header_s()
    {
        var view = Menus.Bar.Single(g => g.Heading == Strings.MenuView);
        var columns = view.Children!.Single(e => e.Heading == Strings.MenuColumns);
        var header = Menus.HeaderContext(TaskColumn.None, grouped: false);

        Assert.Equal(header.Select(e => (e.Command, e.Label)), columns.Children!.Select(e => (e.Command, e.Label)));
    }

    // ---- What the new columns say --------------------------------------------------------------

    [Fact]
    public void The_new_columns_write_what_the_row_carries()
    {
        var row = new TaskRow("t", "Plan", Priority.P4, "Work", string.Empty, [], Section: "Next", CreatedDate: "2 Jul", CompletedDate: "5 Jul");

        Assert.Equal("Next", OutlineCells.CellOf(row, TaskColumn.Section));
        Assert.Equal("2 Jul", OutlineCells.CellOf(row, TaskColumn.Created));
        Assert.Equal("5 Jul", OutlineCells.CellOf(row, TaskColumn.Completed));
        Assert.All(new[] { TaskColumn.Section, TaskColumn.Created, TaskColumn.Completed }, c => Assert.Equal(CellPaint.Written, OutlineCells.PaintOf(c)));
    }
}
