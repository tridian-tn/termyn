using Termyn.Presentation;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// Choosing the outline's columns: from a right-click on the header, from the View menu's Columns,
/// and putting them back with Reset columns.
/// </summary>
/// <remarks>
/// The width arithmetic is Presentation's and tested there in <c>ColumnChoiceTests</c>. These are
/// the list's half: that the column goes where it should, and the task column is the one that
/// gives and takes the room.
/// </remarks>
public class ColumnMenuTests
{
    [WinFormsFact]
    public void Ticking_a_column_in_the_header_menu_shows_it_in_its_own_place()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-show.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        var task = outline.ColumnWidths[TaskColumn.Content];

        HeaderGroupByTests.RightClick(outline, HeaderGroupByTests.HeaderPoint(outline, TaskColumn.Project));
        var menu = window.HeaderMenu;
        try
        {
            Assert.False(Item(menu, "Section").Checked);
            Item(menu, "Section").PerformClick();
        }
        finally
        {
            menu.Close();
        }

        Assert.Equal(
            [TaskColumn.Content, TaskColumn.Priority, TaskColumn.Project, TaskColumn.Section, TaskColumn.Due, TaskColumn.Deadline, TaskColumn.Labels],
            outline.ShownColumns);
        Assert.Equal("Section", outline.Columns[3].Text);

        var section = outline.ColumnWidths[TaskColumn.Section];
        Assert.Equal(StartupLayout.TaskColumnAfterShowing(task, section, outline.DeviceDpi), outline.ColumnWidths[TaskColumn.Content]);
    }

    [WinFormsFact]
    public void The_header_menu_ticks_the_columns_showing_and_greys_the_task_s()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-ticks.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);

        HeaderGroupByTests.RightClick(outline, HeaderGroupByTests.HeaderPoint(outline, TaskColumn.Due));
        var menu = window.HeaderMenu;
        try
        {
            var task = Item(menu, "Task");
            Assert.True(task.Checked);
            Assert.False(task.Enabled);

            Assert.True(Item(menu, "Due date").Checked);
            Assert.False(Item(menu, "Created").Checked);
            Assert.True(Item(menu, "Reset columns").Enabled);
        }
        finally
        {
            menu.Close();
        }
    }

    [WinFormsFact]
    public void A_right_click_past_the_last_column_offers_the_columns()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-past.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        var asked = new List<TaskColumn>();
        outline.HeaderMenuRequested += (column, _) => asked.Add(column);

        // Hidden first, so there's header past the last column whatever the window's width.
        window.Run(AppCommand.ColumnLabels);
        window.Run(AppCommand.ColumnDeadline);
        outline.Columns[0].Width = 100;

        var last = HeaderGroupByTests.HeaderBounds(outline, TaskColumn.Due);
        HeaderGroupByTests.RightClick(outline, new Point(last.Right + 10, last.Top + (last.Height / 2)));
        var menu = window.HeaderMenu;
        try
        {
            Assert.Equal([TaskColumn.None], asked);
            Assert.True(menu.Visible);
            Assert.Equal("Task", menu.Items[0].Text);
        }
        finally
        {
            menu.Close();
        }
    }

    [WinFormsFact]
    public void A_column_hidden_gives_its_room_to_the_task_column_and_comes_back_as_wide_as_it_was()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-hide.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);

        // Sized from the outline as it is, since a window can't be made wider than the screen and
        // CI's is small: the other columns narrow, and the task column leaving room to spare for
        // all 150px to go back to it, while still above its least so they can come out again.
        foreach (var other in outline.Columns.Cast<ColumnHeader>().Where(c => c.Tag is not (TaskColumn.Content or TaskColumn.Labels)))
        {
            other.Width = 40;
        }

        outline.Columns.Cast<ColumnHeader>().Single(c => c.Tag is TaskColumn.Labels).Width = 150;
        outline.Columns[0].Width = outline.ClientSize.Width - (4 * 40) - 150 - 30;
        var task = outline.ColumnWidths[TaskColumn.Content];
        Assert.True(
            task >= StartupLayout.Scaled(StartupLayout.TaskColumnLeast, outline.DeviceDpi),
            $"an outline {outline.ClientSize.Width}px wide leaves the task column {task}px");

        window.Run(AppCommand.ColumnLabels);

        Assert.DoesNotContain(TaskColumn.Labels, outline.ShownColumns);
        Assert.Equal(task + 150, outline.ColumnWidths[TaskColumn.Content]);

        // Still saved while it's hidden, so it comes back that wide after a restart too.
        Assert.Equal(150, outline.ColumnWidths[TaskColumn.Labels]);

        window.Run(AppCommand.ColumnLabels);

        Assert.Equal(TaskColumn.Labels, outline.ShownColumns[^1]);
        Assert.Equal(150, outline.ColumnWidths[TaskColumn.Labels]);
        Assert.Equal(task, outline.ColumnWidths[TaskColumn.Content]);
    }

    [WinFormsFact]
    public void A_column_shown_and_hidden_again_leaves_a_task_column_at_its_least_as_it_was()
    {
        // The labels take the outline's whole width, so the task column has nothing to give.
        using var window = HeaderGroupByTests.Window("termyn-columns-least.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        outline.Columns.Cast<ColumnHeader>().Single(c => c.Tag is TaskColumn.Labels).Width = outline.ClientSize.Width;
        outline.Columns[0].Width = StartupLayout.Scaled(StartupLayout.TaskColumnLeast, outline.DeviceDpi);
        var task = outline.ColumnWidths[TaskColumn.Content];

        window.Run(AppCommand.ColumnSection);
        window.Run(AppCommand.ColumnSection);

        Assert.DoesNotContain(TaskColumn.Section, outline.ShownColumns);
        Assert.Equal(task, outline.ColumnWidths[TaskColumn.Content]);
    }

    [WinFormsFact]
    public void The_task_column_can_t_be_hidden()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-task.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);

        window.Run(AppCommand.ColumnTask);

        Assert.Equal(OutlineColumns.Defaults, outline.ShownColumns);
    }

    [WinFormsFact]
    public void A_row_is_handed_over_with_a_cell_for_a_column_shown_since()
    {
        // The control holds on to the rows it was given, each with a cell per column there was.
        using var window = HeaderGroupByTests.Window("termyn-columns-cells.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        _ = outline.Items[0];

        window.Run(AppCommand.ColumnSection);

        Assert.Equal(outline.Columns.Count, outline.Items[0].SubItems.Count);
    }

    [WinFormsFact]
    public void A_row_s_cells_follow_the_columns_after_one_is_hidden_and_another_shown()
    {
        // The whole row, so a cell built for the column that used to stand there shows up.
        using var window = HeaderGroupByTests.Window("termyn-columns-cell-text.json", out var presenter);
        var outline = TestWindow.Find<OutlineView>(window);
        _ = outline.Items[0];

        window.Run(AppCommand.ColumnPriority);
        window.Run(AppCommand.ColumnSection);

        Assert.Equal(
            [TaskColumn.Content, TaskColumn.Project, TaskColumn.Section, TaskColumn.Due, TaskColumn.Deadline, TaskColumn.Labels],
            outline.ShownColumns);
        Assert.Equal(
            outline.Cells(presenter.Rows[0]),
            outline.Items[0].SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text).ToArray());
        Assert.Equal("Work", outline.Items[0].SubItems[1].Text);
    }

    [WinFormsFact]
    public void Resetting_the_columns_puts_the_account_s_order_back_when_it_hides_the_sorted_one()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-reset-sort.json", out var presenter);
        window.Run(AppCommand.ColumnSection);
        presenter.SortBy(TaskColumn.Section);

        window.Run(AppCommand.ResetColumns);

        Assert.True(presenter.Sort.IsDefault);
    }

    [WinFormsFact]
    public void Resetting_the_columns_leaves_a_sort_on_one_still_showing()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-reset-kept.json", out var presenter);
        presenter.SortBy(TaskColumn.Due);

        window.Run(AppCommand.ResetColumns);

        Assert.Equal(TaskColumn.Due, presenter.Sort.Column);
    }

    [WinFormsFact]
    public void Hiding_the_column_the_outline_is_sorted_by_puts_the_account_s_order_back()
    {
        // The arrow on its header is the only thing that says the outline's sorted.
        using var window = HeaderGroupByTests.Window("termyn-columns-sort.json", out var presenter);
        presenter.SortBy(TaskColumn.Priority);

        window.Run(AppCommand.ColumnPriority);

        Assert.True(presenter.Sort.IsDefault);
    }

    [WinFormsFact]
    public void Hiding_another_column_leaves_the_sort_alone()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-other.json", out var presenter);
        presenter.SortBy(TaskColumn.Priority);

        window.Run(AppCommand.ColumnLabels);

        Assert.Equal(TaskColumn.Priority, presenter.Sort.Column);
    }

    [WinFormsFact]
    public void Reset_puts_back_the_first_columns_fitted_to_the_outline_and_forgets_the_widths()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-reset.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);

        window.Run(AppCommand.ColumnSection);
        window.Run(AppCommand.ColumnPriority);
        outline.Columns[0].Width = 90;
        outline.Columns.Cast<ColumnHeader>().Single(c => c.Tag is TaskColumn.Section).Width = 300;

        // Hidden before the reset, so it's a width remembered for a column that isn't showing
        // that has to be forgotten.
        window.Run(AppCommand.ColumnSection);
        Assert.Equal(300, outline.ColumnWidths[TaskColumn.Section]);

        window.Run(AppCommand.ResetColumns);

        Assert.Equal(OutlineColumns.Defaults, outline.ShownColumns);
        Assert.DoesNotContain(TaskColumn.Section, outline.ColumnWidths.Keys);

        var taken = outline.Columns.Cast<ColumnHeader>().Sum(c => c.Width);
        Assert.True(taken <= outline.ClientSize.Width, $"the columns take {taken}px of an outline {outline.ClientSize.Width}px wide");
        Assert.True(outline.ColumnWidths[TaskColumn.Content] > 90);

        // Shown again, it's at its first width rather than the one it had.
        window.Run(AppCommand.ColumnSection);
        Assert.Equal(StartupLayout.Scaled(StartupLayout.ColumnWidth(TaskColumn.Section), outline.DeviceDpi), outline.ColumnWidths[TaskColumn.Section]);
    }

    [WinFormsFact]
    public void The_view_menu_has_the_same_columns()
    {
        using var window = HeaderGroupByTests.Window("termyn-columns-view.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);

        var view = window.MainMenuStrip!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "&View");
        view.ShowDropDown();
        Application.DoEvents();
        try
        {
            var columns = view.DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Text == "Colu&mns");
            columns.ShowDropDown();
            Item(columns.DropDownItems, "Created").PerformClick();
        }
        finally
        {
            view.HideDropDown();
        }

        Assert.Equal(TaskColumn.Created, outline.ShownColumns[^1]);
    }

    private static ToolStripMenuItem Item(ContextMenuStrip menu, string text) => Item(menu.Items, text);

    private static ToolStripMenuItem Item(ToolStripItemCollection items, string text)
        => items.OfType<ToolStripMenuItem>().Single(i => i.Text == text);
}
