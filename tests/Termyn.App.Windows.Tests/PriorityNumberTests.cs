using Termyn.Core.Model;
using Termyn.Core.Settings;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// The number written next to a row's priority dot, when the setting asks for it.
/// </summary>
/// <remarks>
/// Drawn onto a bitmap a cell at a time, in a face far larger than the list's: at its own size a
/// digit's strokes are all edge, and none of it comes out in exactly the colour it was written in.
/// </remarks>
public class PriorityNumberTests : IDisposable
{
    private const int Width = 160;
    private const int Height = 60;

    private static readonly Theme Dark = Theme.From(ThemePalette.Dark);

    private readonly string _config = Path.Combine(Path.GetTempPath(), $"termyn-numbers-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_config)) File.Delete(_config);

        GC.SuppressFinalize(this);
    }

    private static TaskRow Task(Priority priority)
        => new($"t{(int)priority}", "A task", priority, "Work", string.Empty, []);

    /// <summary>Draws one priority cell on the background its row would have.</summary>
    private static Bitmap Cell(Priority priority, bool numbers, bool selected = false, Rectangle? within = null)
    {
        using var font = new Font("Segoe UI", 24);
        using var outline = new OutlineView { Theme = Dark, Font = font, PriorityNumbers = numbers };

        var bitmap = new Bitmap(Width, Height);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Behind(selected));
        outline.DrawPriority(g, within ?? new Rectangle(0, 0, Width, Height), Task(priority), selected);

        return bitmap;
    }

    private static Color Behind(bool selected) => selected ? Dark.Accent : Dark.Panel;

    /// <summary>
    /// What's drawn in a cell from left to right, as the runs of pixel columns with something in them.
    /// </summary>
    private static List<(int Left, int Right)> Marks(Bitmap cell, bool selected = false)
    {
        var behind = Behind(selected).ToArgb();
        var marks = new List<(int Left, int Right)>();

        for (var x = 0; x < cell.Width; x++)
        {
            if (!Enumerable.Range(0, cell.Height).Any(y => cell.GetPixel(x, y).ToArgb() != behind)) continue;

            if (marks.Count > 0 && marks[^1].Right == x - 1)
            {
                marks[^1] = (marks[^1].Left, x);
            }
            else
            {
                marks.Add((x, x));
            }
        }

        return marks;
    }

    private static bool Has(Bitmap cell, (int Left, int Right) mark, Color colour)
        => Enumerable.Range(mark.Left, mark.Right - mark.Left + 1)
            .Any(x => Enumerable.Range(0, cell.Height).Any(y => cell.GetPixel(x, y).ToArgb() == colour.ToArgb()));

    [WinFormsTheory]
    [InlineData(Priority.P1)]
    [InlineData(Priority.P2)]
    [InlineData(Priority.P3)]
    public void The_number_follows_the_dot_in_the_same_colour(Priority priority)
    {
        using var cell = Cell(priority, numbers: true);

        var marks = Marks(cell);

        Assert.Equal(2, marks.Count);
        Assert.All(marks, mark => Assert.True(Has(cell, mark, Theme.ForPriority(priority)), $"nothing in the colour at {mark}"));
    }

    [WinFormsFact]
    public void No_priority_is_a_4_with_no_dot_in_line_with_the_other_numbers()
    {
        using var none = Cell(Priority.P4, numbers: true);
        using var medium = Cell(Priority.P3, numbers: true);

        var four = Assert.Single(Marks(none));
        var (dot, three) = (Marks(medium)[0], Marks(medium)[1]);

        Assert.True(Has(none, four, Theme.ForPriority(Priority.P4)));
        Assert.True(four.Left > dot.Right, $"the 4 starts at {four.Left}, where the dot runs to {dot.Right}");
        Assert.InRange(three.Left - four.Left, -3, 3);
    }

    [WinFormsFact]
    public void Switched_off_theres_the_dot_in_the_middle_and_nothing_else()
    {
        using var urgent = Cell(Priority.P1, numbers: false);
        using var none = Cell(Priority.P4, numbers: false);

        var dot = Assert.Single(Marks(urgent));

        Assert.InRange((dot.Left + dot.Right) / 2, (Width / 2) - 1, (Width / 2) + 1);
        Assert.Empty(Marks(none));
    }

    [WinFormsFact]
    public void A_selected_rows_number_is_in_the_colour_its_words_are()
    {
        // The accent behind it is nearly the same amber as a 2.
        using var cell = Cell(Priority.P2, numbers: true, selected: true);

        var marks = Marks(cell, selected: true);

        Assert.Equal(2, marks.Count);
        Assert.True(Has(cell, marks[0], Theme.ForPriority(Priority.P2)));
        Assert.True(Has(cell, marks[1], Dark.OnAccent));
        Assert.False(Has(cell, marks[1], Theme.ForPriority(Priority.P2)));
    }

    [WinFormsFact]
    public void A_column_too_narrow_for_both_cuts_the_number_and_keeps_the_dot()
    {
        using var roomy = Cell(Priority.P1, numbers: true);
        var whole = Marks(roomy);

        // Room for the dot, the gap and half the number.
        var room = whole[1].Left - whole[0].Left + ((whole[1].Right - whole[1].Left) / 2);
        var within = new Rectangle(40, 0, room, Height);
        using var cell = Cell(Priority.P1, numbers: true, within: within);

        var marks = Marks(cell);

        Assert.Equal(whole[0].Right - whole[0].Left, marks[0].Right - marks[0].Left);
        Assert.All(marks, mark => Assert.True(mark.Left >= within.Left && mark.Right < within.Right, $"{mark} is outside {within}"));
    }

    [WinFormsFact]
    public void Switching_it_changes_the_text_of_rows_already_handed_over()
    {
        using var form = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-2200, -2200), Size = new Size(700, 400) };
        using var outline = new OutlineView { Dock = DockStyle.Fill };
        form.Controls.Add(outline);
        form.Show();
        outline.Rows = [Task(Priority.P1), Task(Priority.P4)];

        string[] Said()
        {
            var at = outline.ShownColumns.ToList().IndexOf(TaskColumn.Priority);
            return [outline.Items[0].SubItems[at].Text, outline.Items[1].SubItems[at].Text];
        }

        Assert.Equal(["", ""], Said());

        outline.PriorityNumbers = true;
        Assert.Equal(["1", "4"], Said());

        outline.PriorityNumbers = false;
        Assert.Equal(["", ""], Said());
    }

    [WinFormsFact]
    public void A_window_opened_with_the_numbers_switched_on_has_them()
    {
        File.WriteAllText(_config, """{ "schemaVersion": 1, "showPriorityNumbers": true }""");

        using var window = TestWindow.Start(_config, new InMemorySnapshotStore(), new FakeApi(), out _);

        Assert.True(TestWindow.Find<OutlineView>(window).PriorityNumbers);
    }

    [WinFormsFact]
    public void Saving_the_setting_switches_the_numbers_straight_away()
    {
        using var window = TestWindow.Start(_config, new InMemorySnapshotStore(), new FakeApi(), out _);
        var outline = TestWindow.Find<OutlineView>(window);
        Assert.False(outline.PriorityNumbers);

        window.ApplySettings(new AppSettings { ShowPriorityNumbers = true });
        Assert.True(outline.PriorityNumbers);

        window.ApplySettings(new AppSettings());
        Assert.False(outline.PriorityNumbers);
    }
}
