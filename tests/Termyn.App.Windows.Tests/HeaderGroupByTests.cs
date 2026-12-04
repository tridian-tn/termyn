using System.Runtime.InteropServices;
using Termyn.Core.Model;
using Termyn.Presentation;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// A right-click on a column's header, which offers to group the view by that column.
/// </summary>
/// <remarks>
/// Asked for the way the header asks: it sends the list a context menu message with the point on
/// the screen. A row's menu comes the same way, so the two have to be told apart by where it is.
/// </remarks>
public class HeaderGroupByTests
{
    [WinFormsFact]
    public void A_right_click_on_a_header_names_its_column()
    {
        using var window = Window("termyn-header-column.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        var asked = new List<TaskColumn>();
        outline.HeaderMenuRequested += (column, _) => asked.Add(column);

        RightClick(outline, HeaderPoint(outline, TaskColumn.Project));
        window.HeaderMenu.Close();
        RightClick(outline, HeaderPoint(outline, TaskColumn.Labels));
        window.HeaderMenu.Close();

        Assert.Equal([TaskColumn.Project, TaskColumn.Labels], asked);
    }

    [WinFormsFact]
    public void A_right_click_on_a_row_is_not_taken_for_one_on_a_header()
    {
        using var window = Window("termyn-header-row.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);
        var asked = 0;
        outline.HeaderMenuRequested += (_, _) => asked++;

        var row = outline.GetItemRect(0);
        RightClick(outline, outline.PointToScreen(new Point(row.X + 40, row.Y + (row.Height / 2))));
        outline.ContextMenuStrip?.Close();

        Assert.Equal(0, asked);
    }

    [WinFormsFact]
    public void The_header_menu_groups_the_view_by_its_column()
    {
        using var window = Window("termyn-header-group.json", out var presenter);
        var outline = TestWindow.Find<OutlineView>(window);

        RightClick(outline, HeaderPoint(outline, TaskColumn.Priority));
        var menu = window.HeaderMenu;
        try
        {
            Assert.True(menu.Visible);
            Assert.Equal(["Group by priority"], Grouping(menu).Select(i => i.Text).ToArray());

            menu.Items.OfType<ToolStripMenuItem>().First().PerformClick();
        }
        finally
        {
            menu.Close();
        }

        Assert.Equal(TaskColumn.Priority, presenter.GroupedBy);
        Assert.Equal("Priority 1", presenter.Rows[0].Content);
    }

    [WinFormsFact]
    public void Clicking_the_ticked_column_in_the_header_menu_ungroups_the_view()
    {
        using var window = Window("termyn-header-ungroup.json", out var presenter);
        var outline = TestWindow.Find<OutlineView>(window);
        presenter.GroupBy(TaskColumn.Priority);

        RightClick(outline, HeaderPoint(outline, TaskColumn.Priority));
        var menu = window.HeaderMenu;
        try
        {
            Assert.Equal(["Group by priority", "Stop grouping"], Grouping(menu).Select(i => i.Text).ToArray());

            var entry = menu.Items.OfType<ToolStripMenuItem>().First();
            Assert.True(entry.Checked);

            entry.PerformClick();
        }
        finally
        {
            menu.Close();
        }

        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
        Assert.DoesNotContain(presenter.Rows, r => r.IsHeading);
    }

    [WinFormsFact]
    public void Grouped_by_another_column_a_header_offers_its_own_and_stop_grouping()
    {
        using var window = Window("termyn-header-stop.json", out var presenter);
        var outline = TestWindow.Find<OutlineView>(window);
        presenter.GroupBy(TaskColumn.Priority);

        RightClick(outline, HeaderPoint(outline, TaskColumn.Project));
        var menu = window.HeaderMenu;
        try
        {
            var items = Grouping(menu);
            Assert.Equal(["Group by project", "Stop grouping"], items.Select(i => i.Text).ToArray());
            Assert.All(items, i => Assert.False(i.Checked));

            items[1].PerformClick();
        }
        finally
        {
            menu.Close();
        }

        Assert.Equal(TaskColumn.None, presenter.GroupedBy);
    }

    [WinFormsFact]
    public void The_task_header_of_an_ungrouped_view_offers_only_the_columns()
    {
        using var window = Window("termyn-header-task.json", out _);
        var outline = TestWindow.Find<OutlineView>(window);

        RightClick(outline, HeaderPoint(outline, TaskColumn.Content));
        var menu = window.HeaderMenu;
        try
        {
            Assert.True(menu.Visible);
            Assert.Empty(Grouping(menu));
            Assert.Equal("Task", menu.Items[0].Text);
        }
        finally
        {
            menu.Close();
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>The header menu's grouping entries, which are the ones before its columns.</summary>
    private static List<ToolStripMenuItem> Grouping(ContextMenuStrip menu)
        => menu.Items.Cast<ToolStripItem>()
            .TakeWhile(i => i is not ToolStripSeparator && i.Text != "Task")
            .OfType<ToolStripMenuItem>()
            .ToList();

    private const int WmContextMenu = 0x007B;
    private const int LvmGetHeader = 0x101F;
    private const int HdmGetItemRect = 0x1207;

    internal static MainForm Window(string settingsName, out MainPresenter presenter)
    {
        var store = new Termyn.Core.Sync.InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("items", "a", """{"id":"a","content":"Urgent","project_id":"p1","child_order":1,"priority":4}""");
        store.PutResource("items", "b", """{"id":"b","content":"Whenever","project_id":"p1","child_order":2,"priority":1}""");

        var window = TestWindow.Build(settingsName, store, out _, out presenter);
        TestWindow.ShowOffScreen(window);
        presenter.Select(ViewSelection.OfProject("p1"));
        Application.DoEvents();
        return window;
    }

    /// <summary>The middle of a column's header, on the screen.</summary>
    internal static Point HeaderPoint(OutlineView outline, TaskColumn column)
    {
        var bounds = HeaderBounds(outline, column);
        return new Point((bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2);
    }

    /// <summary>Where a column's header is, on the screen.</summary>
    internal static Rectangle HeaderBounds(OutlineView outline, TaskColumn column)
    {
        var index = outline.Columns.Cast<ColumnHeader>().Single(c => c.Tag is TaskColumn t && t == column).Index;
        var header = SendMessage(outline.Handle, LvmGetHeader, 0, 0);

        var rect = new NativeRect();
        SendMessage(header, HdmGetItemRect, index, ref rect);

        var corner = new NativePoint { X = rect.Left, Y = rect.Top };
        ClientToScreen(header, ref corner);
        return new Rectangle(corner.X, corner.Y, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    internal static void RightClick(OutlineView outline, Point screen)
        => SendMessage(outline.Handle, WmContextMenu, outline.Handle, (screen.Y << 16) | (screen.X & 0xFFFF));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, int message, nint wParam, ref NativeRect lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);
}
