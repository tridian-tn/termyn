using System.Globalization;
using Termyn.Core.Model;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// Which columns the outline stands, and the cells it hands the control for them.
/// </summary>
/// <remarks>
/// The words rather than the pixels, for the reason <c>OutlineColourTests</c> gives: a list
/// in virtual owner-draw mode won't render its rows into a bitmap. What these do cover is the part
/// that went wrong when a column was added — a cell drawn under the heading next to its own. What
/// each cell says, and how it's filled, is Presentation's, and tested there in
/// <c>OutlineCellsTests</c>.
/// </remarks>
public class OutlineColumnTests
{
    private static TaskRow Row() => new(
        "t1",
        "Plan the week",
        Priority.P2,
        "Work",
        "1 Aug",
        ["followup"],
        Deadline: "4 Aug");

    [WinFormsFact]
    public void The_deadline_stands_in_a_column_of_its_own_beside_the_due_date()
    {
        using var outline = new OutlineView();

        Assert.Equal(
            [
                TaskColumn.Content,
                TaskColumn.Priority,
                TaskColumn.Project,
                TaskColumn.Due,
                TaskColumn.Deadline,
                TaskColumn.Labels,
            ],
            outline.Columns.Cast<ColumnHeader>().Select(c => c.Tag).ToArray());

        // And headed with what it holds, since the column is the only thing saying which date a
        // row's two dates is which.
        Assert.Equal(["Task", "!", "Project", "Due", "Deadline", "Labels"], outline.Columns.Cast<ColumnHeader>().Select(c => c.Text).ToArray());
    }

    [WinFormsFact]
    public void A_row_is_handed_over_one_cell_per_column_in_the_order_they_stand()
    {
        // The control is given these as the row's sub-items, which is what a screen reader reads
        // and what an exported row would say. A column added without a cell shows up here as a gap.
        using var outline = new OutlineView();

        Assert.Equal(["Plan the week", string.Empty, "Work", "1 Aug", "4 Aug", "@followup"], outline.Cells(Row()));
    }

    [WinFormsFact]
    public void A_task_with_no_deadline_hands_over_an_empty_cell()
    {
        // The whole row rather than the one cell: read by position, this would go on passing if a
        // column were inserted in front of it and the empty cell being read were some other one's.
        using var outline = new OutlineView();

        Assert.Equal(
            ["Plan the week", string.Empty, "Work", "1 Aug", string.Empty, "@followup"],
            outline.Cells(Row() with { Deadline = string.Empty }));
    }

    [WinFormsFact]
    public void Labels_are_written_in_the_colours_the_list_was_given()
    {
        // Which colour each label gets is Presentation's and tested there. This is the list's
        // half: that it writes in the colours handed to it, and not, say, in none at all — which
        // would look like every label being muted, and fail nothing else.
        var teal = Color.FromArgb(0x15, 0x8F, 0xAD);
        var muted = Color.FromArgb(0x6B, 0x70, 0x79);
        using var outline = new OutlineView
        {
            LabelColours = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase) { ["followup"] = teal },
        };

        var runs = outline.LabelRuns(Row() with { Labels = ["followup", "waiting"] }, selected: false, muted);

        Assert.Equal([("@followup", teal), ("@waiting", muted)], runs);
    }

    [WinFormsFact]
    public void A_label_s_width_is_measured_again_in_a_new_font()
    {
        // Kept once measured, since the same few labels are on thousands of rows. A move to a
        // screen of another scale changes the font, and a width kept from the old one would set
        // the next label too close or too far along.
        using var outline = new OutlineView { Font = new Font("Segoe UI", 9f) };
        using var bitmap = new Bitmap(10, 10);
        using var g = Graphics.FromImage(bitmap);

        var small = outline.LabelWidth(g, "@followup");
        Assert.Equal(small, outline.LabelWidth(g, "@followup"));

        outline.Font = new Font("Segoe UI", 18f);

        Assert.True(outline.LabelWidth(g, "@followup") > small);
    }

    [WinFormsFact]
    public void Label_widths_kept_stop_growing_past_the_limit()
    {
        // Labels renamed or deleted over a long session would otherwise be kept as long as it runs.
        using var outline = new OutlineView();
        using var bitmap = new Bitmap(10, 10);
        using var g = Graphics.FromImage(bitmap);

        for (var i = 0; i < OutlineView.LabelWidthsKept * 2; i++)
        {
            outline.LabelWidth(g, $"@label{i}");
        }

        Assert.InRange(outline.LabelWidthCount, 1, OutlineView.LabelWidthsKept);
    }

    // ---- Widths ----------------------------------------------------------------------------------

    [WinFormsFact]
    public void The_deadline_column_starts_wide_enough_for_a_long_date_in_another_year()
    {
        // Spanish writes one as "28 de sept de 2027", which needs far more room than an English
        // date. September's is the longest of its months.
        using var spanish = new CultureScope("es-ES");
        using var outline = new OutlineView();

        outline.LayColumns(new Dictionary<TaskColumn, int>(), OutlineColumns.Defaults);

        Fits(outline, TaskColumn.Deadline, DisplayDates.DayMonthYear(new DateOnly(2027, 9, 28), CultureInfo.CurrentCulture));
    }

    [WinFormsFact]
    public void The_due_column_starts_wide_enough_for_a_time_with_a_reminder()
    {
        // Korean puts a word for the half of the day before the time, and the reminder's mark goes
        // in front of the lot: "⏰ 12월 28일 오후 10:30".
        using var korean = new CultureScope("ko-KR");
        using var outline = new OutlineView();

        outline.LayColumns(new Dictionary<TaskColumn, int>(), OutlineColumns.Defaults);

        var due = DisplayDates.DayMonthAndTime(new DateTime(2026, 12, 28, 22, 30, 0), CultureInfo.CurrentCulture);
        var row = new TaskRow("a", "Call", Priority.P4, string.Empty, due, [], ReminderCount: 1);
        Fits(outline, TaskColumn.Due, OutlineCells.CellOf(row, TaskColumn.Due));
    }

    [WinFormsFact]
    public void A_region_whose_dates_fit_keeps_the_usual_widths()
    {
        // Figures alone, which are short in any font the outline could be given.
        using var figures = new CultureScope(Regions.Figures);
        using var outline = new OutlineView();

        outline.LayColumns(new Dictionary<TaskColumn, int>(), OutlineColumns.Defaults);

        Assert.Equal(StartupLayout.Scaled(StartupLayout.ColumnWidth(TaskColumn.Due), outline.DeviceDpi), outline.ColumnWidths[TaskColumn.Due]);
        Assert.Equal(StartupLayout.Scaled(StartupLayout.ColumnWidth(TaskColumn.Deadline), outline.DeviceDpi), outline.ColumnWidths[TaskColumn.Deadline]);
    }

    [WinFormsFact]
    public void A_width_the_user_saved_is_kept_however_long_the_regions_dates_are()
    {
        using var spanish = new CultureScope("es-ES");
        using var outline = new OutlineView();

        outline.LayColumns(new Dictionary<TaskColumn, int> { [TaskColumn.Deadline] = 60 }, OutlineColumns.Defaults);

        Assert.Equal(60, outline.ColumnWidths[TaskColumn.Deadline]);
    }

    /// <summary>The space a cell leaves either side of its text, six pixels a side.</summary>
    private const int CellInsets = 12;

    private static void Fits(OutlineView outline, TaskColumn column, string date)
    {
        var room = outline.ColumnWidths[column] - CellInsets;
        var needs = TextRenderer.MeasureText(date, outline.Font).Width;

        Assert.True(needs <= room, $"“{date}” needs {needs}px and the {column} column has {room}px");
    }
}
