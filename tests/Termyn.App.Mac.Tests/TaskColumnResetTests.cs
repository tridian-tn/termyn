using Termyn.Presentation;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// Reset Columns on the table: every column back in its first place, shown or hidden as it starts,
/// at its first width, and the Task column due its first fit again.
/// </summary>
/// <remarks>
/// AppKit keeps the table's order, widths and hidden columns in the defaults under its autosave
/// name, so they're cleared before the table's made. Left from an earlier run, they'd be what the
/// table starts with, and the widths it starts with are what a reset should come back to.
/// </remarks>
public class TaskColumnResetTests
{
    private const string FittedKey = "TaskColumnFitted";

    [AppKitFact]
    public void Reset_puts_back_the_first_order_columns_and_widths()
    {
        var (controller, grid) = Table();
        var first = grid.TableColumns().ToDictionary(c => c.Identifier, c => c.Width);

        // Labels dragged in beside the task, Priority hidden, Created shown, and Project widened.
        grid.MoveColumn(Array.IndexOf(grid.TableColumns(), Column(grid, TaskColumn.Labels)), 1);
        controller.ToggleColumn(TaskColumn.Priority);
        controller.ToggleColumn(TaskColumn.Created);
        Column(grid, TaskColumn.Project).Width = 300;

        controller.ResetColumns();

        Assert.Equal(OutlineColumns.All.Select(c => c.ToString()).ToArray(), grid.TableColumns().Select(c => c.Identifier).ToArray());
        Assert.All(OutlineColumns.All, c => Assert.Equal(!OutlineColumns.ShownAtFirst(c), Column(grid, c).Hidden));

        // The task column's is left out: it's fitted to the window, which this table hasn't got.
        Assert.All(
            OutlineColumns.All.Where(c => c != TaskColumn.Content),
            c => Assert.Equal((double)first[c.ToString()], (double)Column(grid, c).Width));
    }

    [AppKitFact]
    public void Reset_forgets_that_the_task_column_was_fitted()
    {
        // So a table made in a window opened later is fitted to that window, as on a first run.
        var (controller, _) = Table();
        NSUserDefaults.StandardUserDefaults.SetBool(true, FittedKey);

        controller.ResetColumns();

        Assert.False(NSUserDefaults.StandardUserDefaults.BoolForKey(FittedKey));
    }

    /// <summary>A task list's controller and its table, with nothing kept from an earlier one.</summary>
    private static (TaskListController Controller, NSTableView Grid) Table()
    {
        var defaults = NSUserDefaults.StandardUserDefaults;
        foreach (var key in defaults.ToDictionary().Keys.Select(k => k.ToString() ?? string.Empty))
        {
            if (key.StartsWith("NSTableView", StringComparison.Ordinal) && key.EndsWith("TaskColumns", StringComparison.Ordinal))
            {
                defaults.RemoveObject(key);
            }
        }

        var controller = new TaskListController(FakeAccount.Commands(FakeAccount.Presenter()));
        var grid = Descendants(controller.View).OfType<NSTableView>().Single(t => t.FindColumn(new NSString(nameof(TaskColumn.Deadline))) >= 0);
        return (controller, grid);
    }

    private static NSTableColumn Column(NSTableView grid, TaskColumn column)
        => grid.TableColumns().Single(c => c.Identifier == column.ToString());

    private static IEnumerable<NSView> Descendants(NSView view)
        => view.Subviews.SelectMany(child => Descendants(child).Prepend(child));
}
