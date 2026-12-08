using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Termyn.Core.Model;
using Termyn.Core.Settings;
using Termyn.Presentation;

namespace Termyn.App.Windows;

/// <summary>
/// The task outline: a virtual, owner-drawn list. Rows are drawn rather than composed from controls
/// so that indentation, the priority flag and the labels cost nothing per row, and only the visible
/// rows are ever realised.
/// </summary>
internal sealed class OutlineView : ListView
{
    /// <summary>How far in each level of sub-task sits, at 100%.</summary>
    /// <remarks>
    /// This and the sizes below are at 100% and scaled to the display wherever they're used, so the
    /// boxes and the arrows grow with the text beside them rather than staying a 100% screen's size.
    /// </remarks>
    private const int IndentAt96 = 18;
    private const int TextInset = 6;

    /// <summary>How much room the expander takes at the head of a row, the same as the sidebar's.</summary>
    private const int ExpanderAt96 = ExpanderGlyph.RoomAt96;

    /// <summary>How big the arrow itself is drawn inside that room.</summary>
    private const int ExpanderGlyphAt96 = ExpanderGlyph.SizeAt96;

    /// <summary>
    /// How much room the box that ticks a task off takes, between the expander and the words.
    /// </summary>
    /// <remarks>
    /// Wider than the box drawn in it, and the whole of it answers to a click: a fourteen-pixel
    /// square is a target people miss, and the room around it costs nothing to hand over.
    /// </remarks>
    private const int CheckAt96 = 20;

    /// <summary>How big the box itself is drawn inside that room.</summary>
    private const int CheckSizeAt96 = 13;

    /// <summary>The largest a project's dot is drawn, and a priority's.</summary>
    private const int DotAt96 = 8;
    private const int PriorityDotAt96 = 9;

    /// <summary>The space between a priority's dot and its number.</summary>
    private const int PriorityGapAt96 = 4;

    /// <summary>How thick the ring round a project's dot is on a selected row.</summary>
    private const int DotRingAt96 = 1;

    /// <summary>A size at 100% at the scale of the display the list is on.</summary>
    /// <param name="logical">The size at 100%</param>
    /// <returns>The size in the display's pixels</returns>
    private int AtScale(int logical) => StartupLayout.Scaled(logical, DeviceDpi);

    private int IndentWidth => AtScale(IndentAt96);

    private int ExpanderWidth => AtScale(ExpanderAt96);

    private int CheckWidth => AtScale(CheckAt96);

    private IReadOnlyList<TaskRow> _rows = [];

    /// <summary>Struck through, for a completed row. Built once rather than per cell painted.</summary>
    private Font? _struck;

    /// <summary>
    /// Virtual mode asks for the same row repeatedly — on every hover, focus change and repaint —
    /// and expects the same instance back each time. Handing out a fresh one makes the control
    /// re-evaluate item state and the selection follows the mouse.
    /// </summary>
    private ListViewItem?[] _cache = [];

    /// <summary>
    /// The task rows selected, cached so painting doesn't ask the native control once per cell.
    /// </summary>
    /// <remarks>
    /// Never a day's heading. Shift can take one into a run of rows, and the native list holds it
    /// there along with the rest, but it isn't a task: nothing acts on it, so it isn't drawn as if
    /// something might.
    /// </remarks>
    private int[] _selected = [];

    /// <summary>
    /// True while the selection is being put back on the tasks it was already on, so the native
    /// events that takes aren't published as the user having chosen something.
    /// </summary>
    private bool _reseating;

    /// <summary>The selection last published, so a refresh that lands back where it was is silent.</summary>
    private int[] _published = [];

    public OutlineView()
    {
        View = View.Details;
        VirtualMode = true;
        OwnerDraw = true;
        FullRowSelect = true;

        // Shift with an arrow or a click takes in a run of rows, and Ctrl with a click adds or takes
        // away one, the way every list in Windows does it.
        MultiSelect = true;
        HideSelection = false;
        HoverSelection = false;
        HotTracking = false;
        LabelEdit = true;
        HeaderStyle = ColumnHeaderStyle.Clickable;
        DoubleBuffered = true;
        AllowDrop = true;

        _tips = new HoverTip(this, TipAt);

        // Each header carries the column it stands for, so a click has something to name without a
        // second table of indices to keep in step with this one.
        foreach (var column in OutlineColumns.Defaults)
        {
            Columns.Add(Header(column, StartupLayout.Scaled(StartupLayout.ColumnWidth(column), DeviceDpi)));
        }
    }

    /// <summary>
    /// How wide each hidden column was when it was last showing, or was saved at, so it comes back
    /// at that width rather than its default.
    /// </summary>
    /// <remarks>
    /// At 100%, as the settings hold them, so a column hidden on one screen and shown again after
    /// the window's moved to a screen of another scale comes back the same size to the eye.
    /// </remarks>
    private readonly Dictionary<TaskColumn, int> _hiddenWidths = [];

    /// <summary>A width in the list's pixels as it would be at 100%.</summary>
    private int AtHundred(int pixels) => (int)Math.Round(pixels * 96.0 / DeviceDpi);

    /// <summary>A header for a column, carrying the column it stands for.</summary>
    /// <param name="column">The column</param>
    /// <param name="width">How wide it starts, in pixels</param>
    /// <returns>The header, not yet in the list</returns>
    private static ColumnHeader Header(TaskColumn column, int width) => new()
    {
        Text = column switch
        {
            TaskColumn.Content => Strings.ColumnTask,
            TaskColumn.Priority => "!",
            TaskColumn.Project => Strings.ColumnProject,
            TaskColumn.Section => Strings.ColumnSection,
            TaskColumn.Due => Strings.ColumnDue,
            TaskColumn.Deadline => Strings.ColumnDeadline,
            TaskColumn.Labels => Strings.ColumnLabels,
            TaskColumn.Created => Strings.ColumnCreated,
            TaskColumn.Completed => Strings.ColumnCompleted,
            _ => string.Empty,
        },
        TextAlign = column == TaskColumn.Priority ? HorizontalAlignment.Center : HorizontalAlignment.Left,
        Width = width,
        Tag = column,
    };

    /// <summary>The columns showing, in the order they stand.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<TaskColumn> ShownColumns
        => Columns.Cast<ColumnHeader>().Where(c => c.Tag is TaskColumn).Select(c => (TaskColumn)c.Tag!).ToList();

    /// <summary>
    /// How wide each column is, by the column it stands for: the ones showing as they are, and the
    /// hidden ones as they were.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyDictionary<TaskColumn, int> ColumnWidths
    {
        get
        {
            var widths = _hiddenWidths.ToDictionary(h => h.Key, h => StartupLayout.Scaled(h.Value, DeviceDpi));
            foreach (var header in Columns.Cast<ColumnHeader>().Where(c => c.Tag is TaskColumn))
            {
                widths[(TaskColumn)header.Tag!] = header.Width;
            }

            return widths;
        }
    }

    /// <summary>
    /// Sets which columns show and sizes them, for a window that has just opened: as they were
    /// saved, or to fit.
    /// </summary>
    /// <remarks>
    /// Once the list is on its screen and laid out. Before that it only knows the scale of the screen
    /// the app started on, and on a second screen scaled differently that's the wrong one.
    ///
    /// A column with no saved width takes its default, widened for a date column when the region
    /// writes its dates longer than that has room for. When none of those showing had one, the task
    /// column then takes whatever the others leave of the outline, so every column shows without
    /// scrolling sideways. A scroll bar is allowed for, showing or not: this runs before the rows are
    /// in, and a real account soon has more than fit. A width saved for a hidden column is kept for
    /// when it's shown again.
    /// </remarks>
    /// <param name="saved">The widths saved last time, by column</param>
    /// <param name="shown">The columns to show, in their order</param>
    public void LayColumns(IReadOnlyDictionary<TaskColumn, int> saved, IReadOnlyList<TaskColumn> shown)
    {
        _hiddenWidths.Clear();
        foreach (var (column, width) in saved.Where(s => !shown.Contains(s.Key) && OutlineColumns.CanHide(s.Key)))
        {
            _hiddenWidths[column] = AtHundred(width);
        }

        BeginUpdate();
        try
        {
            var stale = Columns.Cast<ColumnHeader>().ToList();
            Columns.Clear();
            foreach (var header in stale) header.Dispose();

            foreach (var column in shown)
            {
                Columns.Add(Header(column, saved.TryGetValue(column, out var width) ? width : DefaultWidth(column)));
            }

            ColumnsChanged();

            // Asked of the columns showing, so a width saved for one that's hidden, or one the
            // outline no longer has, doesn't count as the user having sized it.
            if (shown.Any(saved.ContainsKey)) return;

            var others = Columns.Cast<ColumnHeader>().Where(h => h.Tag is not TaskColumn.Content).Sum(h => h.Width);
            var room = ClientSize.Width - SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi);

            if (TaskHeader is { } task) task.Width = StartupLayout.TaskColumnWidth(room, others, DeviceDpi);
        }
        finally
        {
            EndUpdate();
        }
    }

    /// <summary>
    /// Shows a column in its own place among the others, or hides it. The task's column stays.
    /// </summary>
    /// <remarks>
    /// The task column gives up the room a column being shown needs, as far as its least, and takes
    /// back the room of one being hidden, as far as filling the outline, so the columns go on
    /// filling it as they did. A column comes back at the width it had when it was hidden.
    /// </remarks>
    /// <param name="column">The column</param>
    /// <param name="show">True to show it, false to hide it</param>
    /// <returns>False when there was nothing to do</returns>
    public bool ShowColumn(TaskColumn column, bool show)
    {
        if (!OutlineColumns.CanHide(column)) return false;

        var shown = ShownColumns;
        if (shown.Contains(column) == show) return false;

        BeginUpdate();
        try
        {
            if (show)
            {
                var width = _hiddenWidths.Remove(column, out var was) ? StartupLayout.Scaled(was, DeviceDpi) : DefaultWidth(column);
                if (TaskHeader is { } task)
                {
                    task.Width = StartupLayout.TaskColumnAfterShowing(task.Width, width, DeviceDpi);
                }

                Columns.Insert(OutlineColumns.PlaceAmong(column, shown), Header(column, width));
            }
            else
            {
                var header = Columns.Cast<ColumnHeader>().First(h => h.Tag is TaskColumn c && c == column);
                var width = header.Width;
                _hiddenWidths[column] = AtHundred(width);
                Columns.Remove(header);
                header.Dispose();

                // The client width is less the scroll bar only while it shows, which is what's
                // wanted: room for it is made when there are rows enough to need it.
                if (TaskHeader is { } task)
                {
                    var others = Columns.Cast<ColumnHeader>().Where(h => h.Tag is not TaskColumn.Content).Sum(h => h.Width);
                    task.Width = StartupLayout.TaskColumnAfterHiding(task.Width, width, ClientSize.Width, others);
                }
            }

            ColumnsChanged();
        }
        finally
        {
            EndUpdate();
        }

        return true;
    }

    /// <summary>
    /// Puts the columns back as they started: the usual ones, at their usual widths, with the task
    /// column fitted to the outline as it is on a first run.
    /// </summary>
    public void ResetColumns() => LayColumns(new Dictionary<TaskColumn, int>(), OutlineColumns.Defaults);

    /// <summary>The task column's header, which is always there once the columns are laid.</summary>
    private ColumnHeader? TaskHeader
        => Columns.Cast<ColumnHeader>().FirstOrDefault(h => h.Tag is TaskColumn.Content);

    /// <summary>
    /// Drops the rows the control has been handed, since each carries a cell for every column
    /// that was showing, and has the header drawn again.
    /// </summary>
    private void ColumnsChanged()
    {
        Array.Clear(_cache);
        Invalidate(invalidateChildren: true);
    }

    /// <summary>
    /// How wide a column starts when no width has been saved for it.
    /// </summary>
    /// <remarks>
    /// The layout's default at this screen's scale, widened for a date column whose region needs
    /// it, measured the way a cell is drawn.
    /// </remarks>
    /// <param name="column">The column</param>
    /// <returns>Its width in pixels</returns>
    private int DefaultWidth(TaskColumn column)
        => (int)StartupLayout.StartWidth(
            column,
            StartupLayout.Scaled(StartupLayout.ColumnWidth(column), DeviceDpi),
            CultureInfo.CurrentCulture,
            words => TextRenderer.MeasureText(words, Font).Width + (TextInset * 2));

    /// <summary>Raised when a header is clicked, with the column it stands for.</summary>
    public event Action<TaskColumn>? SortRequested;

    /// <summary>
    /// Raised when a header is right-clicked, with the column it stands for and where on the screen
    /// the menu should open.
    /// </summary>
    public event Action<TaskColumn, Point>? HeaderMenuRequested;

    /// <summary>
    /// Raised when a menu is asked for with no task for it to be about: a right-click where there's
    /// no row, or the keyboard with nothing selected. Says where on the screen it should open.
    /// </summary>
    public event Action<Point>? SpaceMenuRequested;

    private TaskSort _sort = TaskSort.Default;

    /// <summary>
    /// Which column the rows are ordered by, marked with an arrow on that header. Named apart from
    /// ListView.Sort, which sorts a list this one never lets the control own.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public TaskSort Ordering
    {
        get => _sort;
        set
        {
            if (_sort == value)
                return;

            _sort = value;

            // Children as well: the header is a window of its own, and invalidating only the list
            // would leave the arrow on whichever column had it last.
            Invalidate(invalidateChildren: true);
        }
    }

    protected override void OnColumnClick(ColumnClickEventArgs e)
    {
        if (e.Column >= 0 && e.Column < Columns.Count && Columns[e.Column].Tag is TaskColumn column)
            SortRequested?.Invoke(column);

        base.OnColumnClick(e);
    }

    /// <summary>
    /// The colours to draw with. Not the system ones: on a dark theme the highlight and grey-text
    /// system colours are the light-theme values, so a selected row came out unreadable.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Theme Theme
    {
        get => _theme;
        set
        {
            _theme = value;

            // The pen and the two backgrounds are the colours kept rather than taken per draw, so
            // they go with the theme that chose them.
            _rule?.Dispose();
            _rule = null;
            _panel?.Dispose();
            _panel = null;
            _accent?.Dispose();
            _accent = null;
        }
    }

    /// <summary>
    /// What a cell's background is filled with, by whether its row is selected, made on first use
    /// like the rule.
    /// </summary>
    /// <remarks>
    /// Kept because every cell is filled, six to a row and a page of rows to a frame when the list
    /// scrolls by a page.
    /// </remarks>
    /// <param name="selected">Whether the row is drawn selected</param>
    /// <returns>The brush, which the list owns</returns>
    private SolidBrush Background(bool selected)
        => selected ? (_accent ??= new SolidBrush(Theme.Accent)) : (_panel ??= new SolidBrush(Theme.Panel));

    private SolidBrush? _panel;

    private SolidBrush? _accent;

    private Theme _theme = Theme.Resolve(ThemePreference.System);

    protected override void OnFontChanged(EventArgs e)
    {
        _struck?.Dispose();
        _struck = null;
        _heading?.Dispose();
        _heading = null;
        _labelWidths.Clear();
        _priorityNumberWidth = null;
        base.OnFontChanged(e);
    }

    /// <summary>How wide each label's words are with the space after them, in the list's font.</summary>
    /// <remarks>
    /// Kept rather than measured on every row: an account has a few dozen labels and five thousand
    /// tasks, and measuring was about a tenth of the time a page of rows took to draw. Forgotten
    /// when the font changes, which a move to a screen of another scale does too, and when there are
    /// more than <see cref="LabelWidthsKept"/>, so labels renamed or deleted over a long session
    /// don't pile up.
    /// </remarks>
    private readonly Dictionary<string, int> _labelWidths = new(StringComparer.Ordinal);

    /// <summary>The most label widths kept, far more than an account has labels.</summary>
    internal const int LabelWidthsKept = 1024;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _struck?.Dispose();
            _heading?.Dispose();
            _rule?.Dispose();
            _panel?.Dispose();
            _accent?.Dispose();
            _tips.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>The strike-through font, made on first use so a theme change can't leak one.</summary>
    private Font Struck => _struck ??= new Font(Font, FontStyle.Strikeout);

    /// <summary>
    /// Asks what a task is called now, for a selected row that has stopped being found by the name
    /// it had. Null leaves the old behaviour, where any such row is treated as gone.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string, string>? Renamed { get; set; }

    /// <summary>The rows to show. Selection is preserved by id where the task is still present.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<TaskRow> Rows
    {
        get => _rows;
        set
        {
            // Read off the rows being replaced, which are the ones the native selection's indices
            // still point into.
            var selected = SelectedIds;
            var several = selected.Count > 1;
            var copy = several ? 0 : SelectedCopy;
            var focused = Held(FocusedItem?.Index ?? -1);
            var anchored = Held(SelectionMark);

            _rows = value;
            _cache = new ListViewItem?[value.Count];
            VirtualListSize = value.Count;

            // Forgotten with the rows it counted. A sync refreshes these every 45 seconds, and an
            // index left over from the last lot names a different task — which would send the next
            // step off a heading the wrong way.
            _lastOnTask = -1;

            // The same goes for a drag under way: the mark and the last answer about it name rows
            // by index, and the next move of the pointer works both out again from the new rows.
            _mark = null;
            _asked = null;

            // Bookkeeping, not a choice the user made. Clearing and re-adding an index raises the
            // selection event twice, and the moment in between has nothing selected — which anything
            // listening reads as the user having stepped off the task. Held quiet and published once
            // at the end, when the selection is whatever it is going to be.
            _reseating = true;
            try
            {
                // Put the selection back on the same tasks, those that are still here. Deliberately
                // no scrolling and no fallback selection: a background sync refreshes these rows
                // every 45 seconds, and it must not move the selection or the viewport under the user.
                //
                // Any task that's gone is left out. Leaving the native selection on its old index
                // would silently hand the selection to whichever task now occupies that row.
                //
                // A walk of the rows per task is nothing for the one or two a selection usually
                // holds, and quadratic for a run Shift took over a whole view, so past a few
                // they're looked up in a map of the rows made once.
                //
                // One on its own goes back to the copy it was on, where its task is listed more than
                // once. Several go back to the first copy of each, and the focus below goes with them.
                Func<string, int> rowOf = selected.Count > 4 ? RowsById(value) : id => RowOf(id, copy);
                var indices = selected.Select(rowOf).Where(i => i >= 0).Distinct().Order().ToArray();

                if (!SelectedIndices.Cast<int>().Order().SequenceEqual(indices))
                {
                    SelectedIndices.Clear();
                    foreach (var index in indices)
                    {
                        SelectedIndices.Add(index);
                    }
                }

                // Keyboard navigation moves from the focused row, so it has to stay on the task it
                // was on. Failing that, on a selected one, so the two don't drift apart. Setting
                // focus here doesn't scroll the viewport.
                var focus = focused is { } from ? RowOf(from.Id, several ? 0 : from.Copy) : -1;
                if (focus < 0 && indices.Length > 0) focus = indices[0];
                if (focus >= 0) Items[focus].Focused = true;

                // And the row a Shift run is measured from, which the native list holds by index
                // too. Left where it was, a task ticked off above the run takes its row away, and
                // the next Shift press lets go of the task the run started from.
                var anchor = anchored is { } start ? RowOf(start.Id, several ? 0 : start.Copy) : -1;
                SelectionMark = anchor >= 0 ? anchor : focus;

                Remember(moved: false);
            }
            finally
            {
                _reseating = false;
            }

            // Once, now that it has settled — and only when it has actually landed somewhere else,
            // so a refresh that changed nothing stays as quiet as it was before.
            if (!_selected.SequenceEqual(_published)) base.OnSelectedIndexChanged(EventArgs.Empty);

            _published = _selected;

            // A tip names the priority of whatever task was under the pointer, and a sync can put
            // another one there, or change this one's, without the pointer moving at all.
            _tips.Recheck();

            Invalidate();
        }
    }

    public string? SelectedId => SelectedRow?.Id;

    /// <summary>
    /// The task the list is on, or null when it's on none — or on several.
    /// </summary>
    /// <remarks>
    /// A day's heading answers null. The selection is moved off one as soon as it lands there, so
    /// this is the second line rather than the first — but everything that acts on a task reads
    /// the selection through here, and none of it should ever be handed a row that isn't one.
    ///
    /// Null with several selected, since everything that asks this is about to act on one task,
    /// and picking one of several to act on would be a guess. What can act on several reads
    /// <see cref="SelectedRows"/>.
    /// </remarks>
    public TaskRow? SelectedRow => SelectedRows is [var only] ? only : null;

    /// <summary>
    /// Every task selected, top to bottom, leaving out any day's heading taken in with them.
    /// </summary>
    /// <remarks>
    /// Asked of the native list rather than of the cache painting reads, so it's right even in the
    /// middle of the list's own handling of a click, before the change has been published.
    /// </remarks>
    /// <remarks>
    /// One row for each task. Grouped by label, a task with two labels is on screen twice, and a
    /// selection taking in both copies would otherwise hand it to everything twice: indented two
    /// levels, or moved up two places.
    /// </remarks>
    public IReadOnlyList<TaskRow> SelectedRows
        => SelectedIndices.Cast<int>()
            .Where(i => i < _rows.Count && !_rows[i].IsHeading)
            .Order()
            .Select(i => _rows[i])
            .DistinctBy(r => r.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>The tasks selected, by id, top to bottom.</summary>
    public IReadOnlyList<string> SelectedIds => SelectedRows.Select(r => r.Id).ToList();

    /// <summary>Which copy of its task the first selected row is, for a task listed more than once.</summary>
    /// <remarks>Asked of the native list, for the reason <see cref="SelectedRows"/> is.</remarks>
    public int SelectedCopy
        => OutlineSelection.CopyAt(_rows, SelectedIndices.Cast<int>().Where(i => i < _rows.Count && !_rows[i].IsHeading).DefaultIfEmpty(-1).Min());

    /// <summary>A row by its task and which copy of it, which is how it's found once the rows are replaced.</summary>
    /// <param name="index">The row</param>
    /// <returns>The task and the copy, or null when there's no such row</returns>
    private (string Id, int Copy)? Held(int index)
        => index >= 0 && index < _rows.Count ? (_rows[index].Id, OutlineSelection.CopyAt(_rows, index)) : null;

    /// <summary>
    /// Selects a task and scrolls it into view. For explicit navigation, not for refreshes.
    /// </summary>
    /// <remarks>
    /// The focus goes with the selection. A list moves from wherever its focus is, so a row picked
    /// out from somewhere else — a search, the palette, the tray — would otherwise spend the first
    /// arrow key afterwards bringing the focus back to it, and that press would look thrown away.
    /// </remarks>
    /// <param name="id">The task to select, by the name it was noted under or the one it goes by now</param>
    /// <param name="copy">Which copy of it, where it's listed more than once</param>
    public void SelectId(string id, int copy = 0)
    {
        if (RowOf(id, copy) is var index and >= 0)
        {
            SelectedIndices.Clear();
            SelectedIndices.Add(index);
            FocusedItem = Items[index];
            SelectionMark = index;
            EnsureVisible(index);
            _tips.Recheck();
        }
    }

    /// <summary>LVM_GETSELECTIONMARK and LVM_SETSELECTIONMARK, the row a Shift run is measured from.</summary>
    private const int LvmGetSelectionMark = 0x1000 + 66;
    private const int LvmSetSelectionMark = 0x1000 + 67;

    /// <summary>
    /// The row Shift with an arrow or a click runs a selection from, or -1 when there's none.
    /// </summary>
    /// <remarks>
    /// The native list's own, which it only moves for a click or a key. A row selected from code
    /// leaves it wherever the last of those put it, so the next Shift press ran from a row the user
    /// had long since left, and took in everything in between. So everything here that selects a
    /// row moves it too.
    /// </remarks>
    private int SelectionMark
    {
        get => IsHandleCreated ? (int)SendMessage(Handle, LvmGetSelectionMark, 0, 0) : -1;
        set
        {
            if (IsHandleCreated) SendMessage(Handle, LvmSetSelectionMark, 0, value);
        }
    }

    /// <summary>
    /// Scrolls the selected task back into view, for when the room it was in has been taken.
    /// </summary>
    /// <remarks>
    /// Asked for rather than done on its own. The rows are rebuilt every time the sync comes round,
    /// and a list that scrolled itself then would move the viewport under somebody reading it — so
    /// this is only for the moments the user has just changed how much room the list has.
    /// </remarks>
    public void ShowSelection()
    {
        if (SelectedIndices.Count > 0 && SelectedIndices[0] < _rows.Count)
            EnsureVisible(SelectedIndices[0]);

        _tips.Recheck();
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        // Held while the selection is being moved off a heading; that path publishes once when it
        // has landed on a task.
        if (_stepping) return;

        // Held while the rows are being reassigned, which puts back each selected task in turn and
        // raises this for every one of them. Read each time, the whole selection was read once per
        // task, which over a run of thousands is millions of questions to the native list. That
        // path reads it once, and publishes once, when it's done.
        if (_reseating) return;

        // A day's heading is not a task, so the selection carries on past it the way it arrived —
        // down onto the day's first task, or up onto the last of the day before. Only when it's the
        // whole of the selection: one Shift has taken into a run with tasks either side is left
        // where it is, since stepping would throw the run away, and nothing counts it as a task.
        //
        // And only when it got there from one row or none, which is how an arrow or a click
        // arrives. Left alone on a heading because Ctrl+click let go of the task beside it, it has
        // arrived from nowhere, and stepping would select a task the user never went near.
        if (SelectedIndices.Count == 1
            && _held <= 1
            && SelectedIndices[0] is var index and >= 0
            && index < _rows.Count
            && _rows[index].IsHeading
            && OutlineSelection.PastHeading(_rows, index, _lastOnTask) is { } landed)
        {
            Step(landed);
        }

        Remember();
        Publish(e);
    }

    /// <summary>
    /// A run of rows selected or let go at once, which in a virtual list arrives here rather than
    /// as a selection change: Shift with a click, or a press that drops a run for a single row.
    /// </summary>
    protected override void OnVirtualItemsSelectionRangeChanged(ListViewVirtualItemsSelectionRangeChangedEventArgs e)
    {
        base.OnVirtualItemsSelectionRangeChanged(e);

        if (_stepping || _reseating) return;

        Remember();
        Publish(EventArgs.Empty);
    }

    /// <summary>
    /// Reads the selection off the native list into what painting and the next step go by.
    /// </summary>
    /// <remarks>
    /// The rows it changed are redrawn as well. The native list repaints a row whose state it has
    /// changed, but a range can be let go in one message, and a row drawn from a cache read before
    /// that message would stay lit. Only those rows, and only the ones on screen: redrawing the
    /// whole list for every arrow press repainted every row in view to move the highlight by one.
    /// </remarks>
    /// <param name="moved">
    /// Whether the selection has moved, so where it's come from says which way the next arrival is
    /// travelling. Not when the rows have only been replaced under it: that's forgotten with them
    /// </param>
    private void Remember(bool moved = true)
    {
        var was = _selected;
        _selected = SelectedIndices.Cast<int>().Where(i => i < _rows.Count && !_rows[i].IsHeading).Order().ToArray();

        // Which way the next arrival is travelling is measured from here rather than from the row
        // last selected: moving a selection clears it first, and that empty moment would otherwise
        // read as having come from the top of the list every time. With several selected it's the
        // row the keyboard is moving from.
        if (moved && _selected is [var only])
        {
            _lastOnTask = only;
        }
        else if (moved && _selected.Length > 1 && FocusedItem?.Index is { } focus and >= 0 && focus < _rows.Count && !_rows[focus].IsHeading)
        {
            _lastOnTask = focus;
        }

        if (!was.SequenceEqual(_selected)) RedrawChanged(was, _selected);

        _held = SelectedIndices.Count;
    }

    /// <summary>LVM_GETTOPINDEX and LVM_GETCOUNTPERPAGE, which rows are on screen.</summary>
    private const int LvmGetTopIndex = 0x1000 + 39;
    private const int LvmGetCountPerPage = 0x1000 + 40;

    /// <summary>
    /// Redraws the rows on screen that have been selected or let go.
    /// </summary>
    /// <param name="was">The task rows selected before, in order</param>
    /// <param name="now">The task rows selected now, in order</param>
    private void RedrawChanged(int[] was, int[] now)
    {
        if (!IsHandleCreated || _rows.Count == 0) return;

        var top = Math.Max(0, (int)SendMessage(Handle, LvmGetTopIndex, 0, 0));

        // One past what fits, for the row the bottom edge cuts through.
        var last = Math.Min(_rows.Count - 1, top + (int)SendMessage(Handle, LvmGetCountPerPage, 0, 0));

        for (var i = top; i <= last; i++)
        {
            if ((Array.BinarySearch(was, i) >= 0) != (Array.BinarySearch(now, i) >= 0)) Invalidate(GetItemRect(i));
        }
    }

    /// <summary>
    /// How many rows the native list had selected when it was last read, headings and all, so a
    /// change can tell where it's come from.
    /// </summary>
    private int _held;

    /// <summary>
    /// Tells whatever's listening that the selection has moved, once for each place it settles.
    /// </summary>
    /// <remarks>
    /// A virtual list can say the same change twice, as one row and as a run, so a change that
    /// leaves the selection where it was last published is kept quiet.
    /// </remarks>
    /// <param name="e">What to pass on</param>
    private void Publish(EventArgs e)
    {
        if (_selected.SequenceEqual(_published)) return;

        _published = _selected;
        base.OnSelectedIndexChanged(e);
    }

    /// <summary>True while the selection is being walked off a heading, so the move is published once.</summary>
    private bool _stepping;

    /// <summary>The last row the selection settled on that was a task, which says which way it moves.</summary>
    private int _lastOnTask = -1;

    /// <summary>
    /// Moves the selection, without publishing the half of it that lands nowhere.
    /// </summary>
    /// <remarks>
    /// The focus goes with it. A list moves its selection from wherever the focus is, so leaving
    /// the focus on the heading costs the next keypress: it steps the focus onto the row that is
    /// already selected, the selection doesn't move, and the key reads as having been swallowed.
    /// </remarks>
    /// <param name="index">The row to select</param>
    /// <returns>The row now selected</returns>
    private int Step(int index)
    {
        _stepping = true;
        try
        {
            SelectedIndices.Clear();
            SelectedIndices.Add(index);
            FocusedItem = Items[index];

            // And the Shift run with it: left on the heading, Shift+↑ from here ran from the
            // heading to itself and selected no task at all.
            SelectionMark = index;
        }
        finally
        {
            _stepping = false;
        }

        return index;
    }

    /// <summary>
    /// A right-click moves the selection to the row under the pointer, so the menu that follows is
    /// about the task being pointed at rather than whichever one was selected beforehand. Done on
    /// the press, because the menu is raised from the release and the selection has to have moved
    /// by then. A click past the last row leaves the selection alone — there is nothing to act on,
    /// and the menu declines to open.
    /// </summary>
    /// <remarks>
    /// A right-click on a row that's already one of several selected leaves them all selected, so
    /// the menu is about the lot, the way Explorer's is over a handful of files.
    /// </remarks>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right
            && HitTest(e.Location).Item?.Index is { } index
            && index >= 0
            && index < _rows.Count)
        {
            if (!SelectedIndices.Contains(index))
            {
                SelectedIndices.Clear();
                SelectedIndices.Add(index);
            }

            // Keyboard navigation carries on from the focused row, as it does everywhere else here.
            Items[index].Focused = true;
        }

        base.OnMouseDown(e);
    }

    private bool IsSelected(int index) => Array.BinarySearch(_selected, index) >= 0;

    /// <summary>
    /// The row a task is on, by the name it was noted under or the one it goes by now.
    /// </summary>
    /// <remarks>
    /// A task added a moment ago is renamed when the sync learns what the server calls it, and the
    /// rows are rebuilt under the new name. Something noted beforehand — the task under a press —
    /// would otherwise find nothing, and the drag it starts would quietly not happen.
    /// </remarks>
    /// <param name="id">The task, by whatever name it was noted under</param>
    /// <param name="copy">Which copy of it, where it's listed more than once</param>
    /// <returns>Its row, or -1 when it's under neither name</returns>
    internal int RowOf(string id, int copy = 0)
        => OutlineSelection.RowOf(_rows, id, copy)
           ?? (Renamed?.Invoke(id) is { } now && now != id ? OutlineSelection.RowOf(_rows, now, copy) : null)
           ?? -1;

    /// <summary>
    /// <see cref="RowOf"/> for a set of rows looked up in many times, by a map made once.
    /// </summary>
    /// <param name="rows">The rows to look in</param>
    /// <returns>Each task's row, the way <see cref="RowOf"/> finds it</returns>
    private Func<string, int> RowsById(IReadOnlyList<TaskRow> rows)
    {
        var at = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            at.TryAdd(rows[i].Id, i);
        }

        return id => at.TryGetValue(id, out var index) ? index
            : Renamed?.Invoke(id) is { } now && now != id && at.TryGetValue(now, out var renamed) ? renamed
            : -1;
    }

    /// <summary>Asks for a task's sub-tasks to be hidden, or shown again.</summary>
    /// <remarks>The task's id, and whether it should end up collapsed.</remarks>
    public event Action<string, bool>? CollapseRequested;

    /// <summary>Asks for a task to be ticked off, or put back — the box on its row was clicked.</summary>
    public event Action<string>? ToggleRequested;

    /// <summary>
    /// Answers a press on a row's box or expander, which asks for that one thing and not the row.
    /// </summary>
    /// <remarks>
    /// The selection stays where the user put it, which is what every list does and what stops
    /// ticking a task off, or glancing at what's under it, from moving them away from what they
    /// were reading.
    /// </remarks>
    /// <param name="at">Where the button went down, in the list's own coordinates</param>
    /// <param name="second">
    /// Whether this is the second press of a double-click, which only counts on the same box or
    /// expander as the first
    /// </param>
    /// <returns>True when the press was one of those, and the list shouldn't see it</returns>
    private bool PressedBoxOrExpander(Point at, bool second)
    {
        var box = CheckboxAt(at);
        var expander = box is null ? ExpanderAt(at) : null;

        if (box is null && expander is null)
        {
            _pressed = null;
            return false;
        }

        var pressed = box is not null ? $"box:{box}" : $"expander:{expander}";

        // The first press can change the rows under the pointer — a sync lands, or a heading goes
        // with the last task under it — and the second then arrives over a different task. Taken,
        // that would tick off something nobody pointed at.
        if (second && pressed != _pressed)
            return true;

        _pressed = pressed;
        Focus();

        if (box is not null)
            ToggleRequested?.Invoke(box);
        else
            CollapseRequested?.Invoke(expander!, !IsCollapsed(expander!));

        return true;
    }

    /// <summary>
    /// The box or expander the last press landed on, so the second press of a double-click can be
    /// held to the same one.
    /// </summary>
    private string? _pressed;

    /// <summary>
    /// The task whose box is under a point, or null where there isn't one.
    /// </summary>
    /// <remarks>
    /// The whole gutter answers rather than the square drawn in it, for the reason the expander's
    /// does: a thirteen-pixel target is one people miss. A day's heading has no box — there's no
    /// task on that row to tick off.
    /// </remarks>
    /// <param name="point">Where the pointer is, in the list's own coordinates</param>
    /// <returns>The task's id, or null when that point is not a box</returns>
    internal string? CheckboxAt(Point point)
    {
        if (HitTest(point).Item?.Index is not { } index || index < 0 || index >= _rows.Count)
            return null;

        var row = _rows[index];
        if (row.IsHeading)
            return null;

        // The first column's own left edge, since a list can be scrolled sideways and the columns
        // can be dragged narrower than the indent they are holding.
        var bounds = GetItemRect(index, ItemBoundsPortion.Entire);
        bounds.X += (row.Depth * IndentWidth) + ExpanderWidth;

        return InTaskColumn(index, point) && new Rectangle(bounds.X, bounds.Y, CheckWidth, bounds.Height).Contains(point) ? row.Id : null;
    }

    /// <summary>
    /// The task whose expander is under a point, or null where there isn't one.
    /// </summary>
    /// <remarks>
    /// The whole gutter answers rather than the arrow drawn in it. The arrow is eight pixels and a
    /// target that small is one people miss, so the room it sits in is the target.
    /// </remarks>
    /// <param name="point">Where the pointer is, in the list's own coordinates</param>
    /// <returns>The task's id, or null when that point is not an expander</returns>
    internal string? ExpanderAt(Point point)
    {
        if (HitTest(point).Item?.Index is not { } index || index < 0 || index >= _rows.Count)
            return null;

        var row = _rows[index];
        if (!row.HasChildren)
            return null;

        // The first column's own left edge, since a list can be scrolled sideways and the columns
        // can be dragged narrower than the indent they are holding.
        var bounds = GetItemRect(index, ItemBoundsPortion.Entire);
        bounds.X += row.Depth * IndentWidth;

        return InTaskColumn(index, point) && Expander(bounds).Contains(point) ? row.Id : null;
    }

    /// <summary>
    /// Whether a point on a row is inside the Task column, which is where the box and the expander
    /// are drawn.
    /// </summary>
    /// <remarks>
    /// A column dragged narrower than a deep sub-task's indent draws neither — they're clipped to
    /// it — so the room they'd have had belongs to the column beside it, and a click there isn't
    /// one on a box that can't be seen.
    /// </remarks>
    /// <param name="index">The row</param>
    /// <param name="point">Where the pointer is, in the list's own coordinates</param>
    /// <returns>True when the point is left of the Task column's right edge</returns>
    private bool InTaskColumn(int index, Point point) => ColumnAt(index, point) is TaskColumn.Content;

    /// <summary>Says what a priority dot means when the pointer rests on it.</summary>
    private readonly HoverTip _tips;

    /// <summary>The priority dots' tip, for a test to drive and read.</summary>
    internal HoverTip Tips => _tips;

    /// <summary>
    /// Whether resting the pointer on a priority dot says what it means. Switching it off takes
    /// down a tip that's up.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool PriorityTips
    {
        get => _tips.Enabled;
        set => _tips.Enabled = value;
    }

    /// <summary>
    /// Whether each task's priority is written as a number next to its dot.
    /// </summary>
    /// <remarks>
    /// Changing it drops the rows the control has been handed, since the number is in their text as
    /// well as drawn.
    /// </remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool PriorityNumbers
    {
        get => _priorityNumbers;
        set
        {
            if (_priorityNumbers == value) return;

            _priorityNumbers = value;
            Array.Clear(_cache);
            Invalidate();
        }
    }

    private bool _priorityNumbers;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _tips.PointerAt(e.Location);
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _tips.Leave();
        base.OnMouseLeave(e);
    }

    /// <summary>
    /// The wheel moves the rows under a pointer that stays put, so the dot it was on has gone.
    /// </summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        _tips.Drop();
        base.OnMouseWheel(e);
    }

    /// <summary>
    /// What the priority under a point says, or null where there's no dot.
    /// </summary>
    /// <remarks>
    /// The whole cell answers rather than the dot drawn in it. The dot's nine pixels across, and
    /// a target that small is one people miss; the column's only there to hold it.
    /// </remarks>
    /// <param name="point">Where the pointer is, in the list's own coordinates</param>
    /// <returns>The priority written out, or null when the point isn't on a dot's cell</returns>
    internal string? PriorityTipAt(Point point) => TipAt(point)?.Text;

    /// <summary>
    /// The dot under a point, by the task it's on and what it says.
    /// </summary>
    /// <param name="point">Where the pointer is, in the list's own coordinates</param>
    /// <returns>The task's id, to tell one row's dot from another's, and the priority written out, or null when there's no dot there</returns>
    private (string Key, string Text)? TipAt(Point point)
    {
        if (HitTest(point).Item?.Index is not { } index || index < 0 || index >= _rows.Count)
            return null;

        if (ColumnAt(index, point) is not { } column || OutlineCells.PaintOf(column) != CellPaint.Priority)
            return null;

        return OutlineCells.PriorityTip(_rows[index]) is { } text ? (_rows[index].Id, text) : null;
    }

    /// <summary>
    /// Which column a point on a row is in, measured from the row's own left edge so a list
    /// scrolled sideways still answers for what's under the pointer.
    /// </summary>
    /// <param name="index">The row</param>
    /// <param name="point">Where the pointer is, in the list's own coordinates</param>
    /// <returns>The column, or null past the last of them</returns>
    private TaskColumn? ColumnAt(int index, Point point)
    {
        var left = GetItemRect(index, ItemBoundsPortion.Entire).X;

        foreach (ColumnHeader header in Columns)
        {
            if (point.X < left + header.Width)
                return header.Tag is TaskColumn column ? column : null;

            left += header.Width;
        }

        return null;
    }

    /// <summary>Whether the row for a task is currently collapsed, as the last rows said.</summary>
    private bool IsCollapsed(string id)
    {
        foreach (var row in _rows)
            if (row.Id == id)
                return row.Collapsed;

        return false;
    }

    // ---- Renaming ------------------------------------------------------------------------------

    /// <summary>LVM_GETEDITCONTROL, which hands back the box a rename is being typed in.</summary>
    private const int LvmGetEditControl = 0x1000 + 24;

    /// <summary>EM_GETRECT, which says where in an edit box its text is laid out.</summary>
    private const int EmGetRect = 0x00B2;

    /// <summary>
    /// The box the current rename is being typed in, or the last one's once it's closed.
    /// </summary>
    /// <remarks>
    /// Held so it isn't collected while it's still listening to the box. It lets go of the window
    /// by itself when the window goes.
    /// </remarks>
    private RenameBox? _renameBox;

    /// <summary>
    /// Holds the box a rename is typed in over the words it's renaming.
    /// </summary>
    /// <remarks>
    /// The list puts the box where it would have written the name itself, at the left of the cell,
    /// and here the words start past the indent, the expander and the box that ticks the task off.
    /// It also moves the box back every time the name changes length, so moving it once as it
    /// opens doesn't last past the first key.
    ///
    /// A day's heading isn't opened at all, before anything listening is asked. It isn't a task and
    /// has no name to change, but the list opens its own edit on F2 over whichever row has the
    /// focus, and Shift+↓ onto a heading leaves the focus there.
    /// </remarks>
    protected override void OnBeforeLabelEdit(LabelEditEventArgs e)
    {
        if (e.Item >= 0 && e.Item < _rows.Count && _rows[e.Item].IsHeading)
        {
            e.CancelEdit = true;
            return;
        }

        base.OnBeforeLabelEdit(e);

        if (e.CancelEdit || e.Item < 0 || e.Item >= _rows.Count) return;

        var box = SendMessage(Handle, LvmGetEditControl, 0, 0);
        if (box != 0) _renameBox = new RenameBox(this, e.Item, box);
    }

    /// <summary>
    /// Moves a rename's box so the name in it starts where the row's words do.
    /// </summary>
    /// <remarks>
    /// The box is left where the list put it when the Task column's too narrow to show any words,
    /// since there's nothing on the row for it to line up with.
    /// </remarks>
    /// <param name="index">The row being renamed</param>
    /// <param name="box">The box's window</param>
    /// <param name="pos">Where the list is about to put the box, changed in place</param>
    /// <returns>True when it was changed</returns>
    private bool PlaceRenameBox(int index, nint box, ref WindowPos pos)
    {
        const uint NoSize = 0x0001;
        const uint NoMove = 0x0002;

        if ((pos.Flags & NoMove) != 0 || index >= _rows.Count) return false;

        var words = WordsOf(index);
        if (words.Width <= 0 || words.X >= ClientSize.Width) return false;

        var layout = default(NativeRect);
        SendMessage(box, EmGetRect, 0, ref layout);
        pos.X = words.X + LetterPadding - layout.Left;

        // The list sizes the box to fit the name from where it opened it, and the name's no wider
        // for being moved, but the box's right edge now runs that much further. It stops at the
        // list's edge, where the box starts scrolling the name instead.
        var room = ClientSize.Width - pos.X;
        if ((pos.Flags & NoSize) == 0 && room > 0) pos.Cx = Math.Min(pos.Cx, room);

        return true;
    }

    /// <summary>
    /// How far in from the left of its rectangle TextRenderer writes the first letter.
    /// </summary>
    /// <remarks>
    /// A sixth of the line's height, rounded up: the room it leaves for a letter that overhangs,
    /// unless it's told NoPadding. The height's measured rather than read from Font.Height, which
    /// is a pixel out at some sizes and takes the answer with it.
    /// </remarks>
    private int LetterPadding
        => (int)Math.Ceiling(TextRenderer.MeasureText("x", Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Height / 6f);

    /// <summary>
    /// The box a rename is typed in, listened to so the list can't put it back at the cell's edge.
    /// </summary>
    private sealed class RenameBox : NativeWindow
    {
        private const int WmWindowPosChanging = 0x0046;

        private readonly OutlineView _outline;
        private readonly int _index;

        /// <summary>Starts listening to a rename's box.</summary>
        /// <param name="outline">The list the rename is in</param>
        /// <param name="index">The row being renamed</param>
        /// <param name="box">The box's window</param>
        public RenameBox(OutlineView outline, int index, nint box)
        {
            _outline = outline;
            _index = index;
            AssignHandle(box);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmWindowPosChanging)
            {
                var pos = Marshal.PtrToStructure<WindowPos>(m.LParam);
                if (_outline.PlaceRenameBox(_index, Handle, ref pos))
                {
                    Marshal.StructureToPtr(pos, m.LParam, false);
                }
            }

            base.WndProc(ref m);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public nint Window;
        public nint InsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // DllImport rather than LibraryImport, matching the rest of the app.
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessage(nint window, int message, nint wParam, ref NativeRect lParam);

    // ---- Dragging ------------------------------------------------------------------------------

    /// <summary>What a drag out of the outline carries, under a name of its own.</summary>
    private const string DragFormat = "Termyn.Task";

    /// <summary>How thick the line showing where a drop would land is drawn.</summary>
    private const int MarkThickness = 2;

    /// <summary>
    /// How long to wait between scrolling a row at a time while a drag is held near the top or the
    /// bottom of the list.
    /// </summary>
    private const int ScrollEvery = 60;

    /// <summary>
    /// Asks whether a dragged task could be put down where the pointer is. Null turns every drop away.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string, DropTarget, bool>? CanDrop { get; set; }

    /// <summary>Raised when a dragged task is let go somewhere it can go, with the task and where.</summary>
    public event Action<string, DropTarget>? DropRequested;

    /// <summary>The task being dragged, or null when no drag out of this list is under way.</summary>
    private string? _dragging;

    /// <summary>
    /// The task being dragged out of the list, for somewhere else in the window to take, or null
    /// when there's no drag under way.
    /// </summary>
    public string? Dragging => _dragging;

    /// <summary>The task under the last press of the left button, which is the one a drag takes.</summary>
    private string? _pressedTask;

    /// <summary>Where the mark is drawn now, or null when there's none.</summary>
    private DropTarget? _mark;

    /// <summary>
    /// The drop last asked about, for which task, and what the answer was, since the pointer sits
    /// over the same one for many moves in a row and the question walks the account to answer.
    /// </summary>
    private DropTarget? _asked;

    private string? _askedFor;

    private bool _allowed;

    /// <summary>Where the drag was let go, kept until the drag has finished to act on.</summary>
    private DropTarget? _dropped;

    /// <summary>When the list last scrolled for a drag, so holding still near an edge doesn't race.</summary>
    private long _scrolled;

    /// <summary>
    /// Starts a drag from a task's row.
    /// </summary>
    /// <remarks>
    /// From any view, since the sidebar takes a task wherever it was dragged from. Where in this
    /// list it can be put down is the presenter's to say, drop by drop, and in some views that's
    /// nowhere at all.
    ///
    /// A finished task isn't dragged, since its place among the others stopped meaning anything
    /// once it was done; nor is a day's heading, which isn't a task.
    ///
    /// The task is the one noted when the button went down, found again by name, rather than
    /// whatever's at the index the list hands over: the rows can have been rebuilt in between, and
    /// that index can name the task that's moved up into the pressed one's place.
    ///
    /// The drop is acted on once the drag is over rather than from inside it. A drop rebuilds the
    /// rows, and doing that inside the drag's own loop would replace the list under the code that's
    /// still busy finishing the drag with it.
    /// </remarks>
    protected override void OnItemDrag(ItemDragEventArgs e)
    {
        base.OnItemDrag(e);

        if (e.Button != MouseButtons.Left || _pressedTask is not { } pressed || RowOf(pressed) is not (>= 0 and var index))
            return;

        // Not while several are selected. A drag carries one task, and taking only the one under
        // the pointer out of a selection would leave the rest behind with nothing to say so.
        //
        // The press is taken as the click it nearly was instead. The list holds back selecting the
        // row alone until it knows no drag is starting, and once one has, it never does: a click
        // that wandered a few pixels left all of them selected for the next Delete to take.
        if (SelectedRows.Count > 1)
        {
            SelectId(_rows[index].Id);
            return;
        }

        var row = _rows[index];
        if (row.IsHeading || row.Completed)
            return;

        _dragging = row.Id;
        _dropped = null;

        try
        {
            DoDragDrop(new DataObject(DragFormat, row.Id), DragDropEffects.Move);
        }
        finally
        {
            _dragging = null;
            _asked = null;
            Mark(null);
        }

        if (_dropped is { } target)
        {
            _dropped = null;
            DropRequested?.Invoke(row.Id, target);
        }
    }

    protected override void OnDragEnter(DragEventArgs drgevent)
    {
        base.OnDragEnter(drgevent);
        Follow(drgevent);
    }

    protected override void OnDragOver(DragEventArgs drgevent)
    {
        base.OnDragOver(drgevent);
        Follow(drgevent);
    }

    protected override void OnDragLeave(EventArgs e)
    {
        base.OnDragLeave(e);
        Mark(null);
    }

    protected override void OnDragDrop(DragEventArgs drgevent)
    {
        base.OnDragDrop(drgevent);
        _dropped = _dragging is { } id ? DropAt(id, PointToClient(new Point(drgevent.X, drgevent.Y))) : null;
        Mark(null);
    }

    /// <summary>
    /// Keeps up with the pointer during a drag: scrolls when it's held at an edge, marks where a
    /// drop would land, and tells the pointer whether it can land there at all.
    /// </summary>
    /// <param name="e">The drag as it stands</param>
    private void Follow(DragEventArgs e)
    {
        var client = PointToClient(new Point(e.X, e.Y));

        // Only a drag that started in this list. Anything else dragged over it — a file from
        // Explorer, a task from a second window — finds nowhere to land.
        if (_dragging is not { } id)
        {
            e.Effect = DragDropEffects.None;
            return;
        }

        // Scrolled first, so what's marked is whatever has just come under the pointer.
        ScrollNear(client);

        var target = DropAt(id, client);
        e.Effect = target is null ? DragDropEffects.None : DragDropEffects.Move;
        Mark(target);
    }

    /// <summary>
    /// The drop a point asks for, or null when there's nothing it could do there.
    /// </summary>
    /// <param name="id">The task being dragged</param>
    /// <param name="client">Where the pointer is, in the list's own coordinates</param>
    /// <returns>The drop, or null when it'd be turned away</returns>
    internal DropTarget? DropAt(string id, Point client)
    {
        if (_rows.Count == 0)
            return null;

        var index = RowAt(client.Y);
        DropTarget? target;

        if (index >= 0)
        {
            var bounds = GetItemRect(index, ItemBoundsPortion.Entire);
            target = OutlineDrop.Over(_rows, index, OutlineDrop.ZoneAt(client.Y - bounds.Top, bounds.Height));
        }
        else
        {
            target = client.Y >= GetItemRect(_rows.Count - 1, ItemBoundsPortion.Entire).Bottom ? OutlineDrop.Below(_rows) : null;
        }

        if (target is null)
            return null;

        if (target != _asked || id != _askedFor)
        {
            _asked = target;
            _askedFor = id;
            _allowed = CanDrop?.Invoke(id, target) == true;
        }

        return _allowed ? target : null;
    }

    /// <summary>
    /// The row at a height in the list, wherever across it the pointer is.
    /// </summary>
    /// <remarks>
    /// Asked just inside the list's left edge, on the same line. A drop goes by which row it's over
    /// and not by which column, and past the last column the list says there's no row there at all.
    /// The list's edge rather than the first column's, since scrolled sideways that column starts
    /// off to the left, and the list won't say what's under a point outside itself.
    /// </remarks>
    /// <param name="y">How far down the list, in its own coordinates</param>
    /// <returns>The row's index, or -1 when there's none at that height</returns>
    private int RowAt(int y)
        => HitTest(new Point(1, y)).Item?.Index is { } index && index >= 0 && index < _rows.Count ? index : -1;

    /// <summary>
    /// Scrolls a row at a time while a drag is held within a row of the top or the bottom, so a
    /// task can be taken further than the list shows at once.
    /// </summary>
    /// <param name="client">Where the pointer is, in the list's own coordinates</param>
    private void ScrollNear(Point client)
    {
        if (_rows.Count == 0 || TopItem is not { } top)
            return;

        var first = GetItemRect(top.Index, ItemBoundsPortion.Entire);
        var height = first.Height;
        if (height <= 0)
            return;

        var shown = Math.Max(1, (ClientSize.Height - first.Top) / height);
        var to = client.Y < first.Top + height ? top.Index - 1
            : client.Y > ClientSize.Height - height ? top.Index + shown
            : -1;

        if (to < 0 || to >= _rows.Count || Environment.TickCount64 - _scrolled < ScrollEvery)
            return;

        _scrolled = Environment.TickCount64;
        EnsureVisible(to);
    }

    /// <summary>Moves the mark to show where a drop would land, or takes it away.</summary>
    /// <param name="target">Where to mark, or null for nowhere</param>
    private void Mark(DropTarget? target)
    {
        if (target == _mark)
            return;

        Redraw(_mark);
        _mark = target;
        Redraw(_mark);

        void Redraw(DropTarget? marked)
        {
            if (marked is { Row: var row } && row >= 0 && row < _rows.Count)
                Invalidate(GetItemRect(row, ItemBoundsPortion.Entire));
        }
    }

    /// <summary>
    /// Draws a cell's share of the mark showing where a drop would land.
    /// </summary>
    /// <remarks>
    /// A line along the row's top edge for before and its bottom edge for after, and a box round it
    /// for onto. It starts at the indent of the level the task would land at, so a drop between a
    /// sub-task and the next top-level task shows which of the two it would be alongside. The list
    /// hands a row out a cell at a time, so each cell draws the part of the mark that's in it.
    /// </remarks>
    /// <param name="g">What to draw on</param>
    /// <param name="cell">The cell being drawn</param>
    /// <param name="index">The row it's in</param>
    /// <param name="column">Which column it is</param>
    private void DrawDropMark(Graphics g, Rectangle cell, int index, TaskColumn column)
    {
        if (_mark is not { } mark || mark.Row != index)
            return;

        var left = column == TaskColumn.Content ? Math.Min(cell.Right, cell.Left + (mark.Depth * IndentWidth)) : cell.Left;
        var width = cell.Right - left;

        using var brush = new SolidBrush(Theme.Accent);

        if (mark.Zone != DropZone.After)
            g.FillRectangle(brush, left, cell.Top, width, MarkThickness);

        if (mark.Zone != DropZone.Before)
            g.FillRectangle(brush, left, cell.Bottom - MarkThickness, width, MarkThickness);

        if (mark.Zone == DropZone.Onto && column == TaskColumn.Content)
            g.FillRectangle(brush, left, cell.Top, MarkThickness, cell.Height);
    }

    /// <summary>
    /// Left and Right fold the selected task, the way they do in a tree.
    /// </summary>
    /// <remarks>
    /// Only where there is something to fold: a task with no sub-tasks, or one already the way the
    /// key would put it, leaves the key alone rather than swallowing it. A list in Details view
    /// does nothing with Left and Right of its own, but a key quietly eaten by whatever happens to
    /// have the focus is the sort of thing nobody can account for later.
    ///
    /// Taken here rather than from the key event, because an arrow is a navigation key: it is
    /// offered around before the control is given it, and by the time this one had it the list had
    /// already decided the key was none of its business.
    /// </remarks>
    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        => Fold(keyData) || base.ProcessCmdKey(ref message, keyData);

    /// <summary>
    /// Folds the selected row if that is what the keystroke asks for.
    /// </summary>
    /// <remarks>
    /// Split out from the override so a test can say which keystroke it means. Going in through
    /// PreProcessMessage instead means going in through <c>(Keys)msg.WParam | ModifierKeys</c> —
    /// the real keyboard — so a Ctrl held anywhere on the machine at that instant turns Left into
    /// Ctrl+Left and the control answers a question nobody asked.
    /// </remarks>
    /// <param name="keyData">The keystroke, modifiers and all</param>
    /// <returns>Whether it was this control's to answer</returns>
    internal bool Fold(Keys keyData)
    {
        if (!FoldsOn(keyData)
            || SelectedRow is not { HasChildren: true } row
            || row.Collapsed == (keyData == Keys.Left))
        {
            return false;
        }

        CollapseRequested?.Invoke(row.Id, keyData == Keys.Left);
        return true;
    }

    /// <summary>
    /// Whether a keystroke is one of the two that fold a row.
    /// </summary>
    /// <remarks>
    /// The arrows on their own and no modified form of them: Ctrl and an arrow indents the task or
    /// moves it, and folding the row as well would make one keystroke do two things. Its own method
    /// so a test can ask, since the alternative is holding Ctrl down on a build agent.
    /// </remarks>
    /// <param name="keyData">The keystroke, modifiers and all</param>
    /// <returns>Whether it asks for a fold</returns>
    internal static bool FoldsOn(Keys keyData) => keyData is Keys.Left or Keys.Right;

    protected override void OnRetrieveVirtualItem(RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex >= _cache.Length)
        {
            // Virtual mode requires a sub-item per column, or the control throws from its own
            // window procedure — which a guard against a stale index must not do.
            e.Item = new ListViewItem(new string[Columns.Count]);
            return;
        }

        if (_cache[e.ItemIndex] is not { } cached)
        {
            var row = _rows[e.ItemIndex];
            cached = new ListViewItem(Cells(row)) { Tag = row.Id };
            _cache[e.ItemIndex] = cached;
        }

        e.Item = cached;
    }

    /// <summary>
    /// A row's cells in the order the columns stand, which is what the control is handed.
    /// </summary>
    /// <param name="row">The task to read across</param>
    /// <returns>One string per column, with the priority's empty unless <see cref="PriorityNumbers"/> is on</returns>
    internal string[] Cells(TaskRow row)
    {
        var cells = new string[Columns.Count];
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = Columns[i].Tag switch
            {
                TaskColumn.Priority when PriorityNumbers => OutlineCells.PriorityNumber(row),
                TaskColumn column => OutlineCells.CellOf(row, column),
                _ => string.Empty,
            };
        }

        return cells;
    }

    /// <summary>Room for the sort arrow at the end of a header.</summary>
    private const int ArrowWidth = 14;

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
        => DrawHeader(e.Graphics, e.Bounds, e.Header);

    /// <summary>Draws one column's header in the theme.</summary>
    /// <remarks>
    /// Not the event's own DrawBackground, which draws the stock light header whatever the theme,
    /// so a dark window had a white strip across the top of its list. The divider and the line
    /// underneath are what that background gave, in the theme's border colour instead. Internal so
    /// a test can draw one onto a bitmap: the header is a native window a test can't capture.
    /// </remarks>
    /// <param name="g">Where to draw</param>
    /// <param name="cell">The header's bounds</param>
    /// <param name="header">The column it heads</param>
    internal void DrawHeader(Graphics g, Rectangle cell, ColumnHeader? header)
    {
        using (var background = new SolidBrush(Theme.Panel))
            g.FillRectangle(background, cell);

        g.DrawLine(Rule, cell.Right - 1, cell.Top, cell.Right - 1, cell.Bottom - 1);
        g.DrawLine(Rule, cell.Left, cell.Bottom - 1, cell.Right - 1, cell.Bottom - 1);

        var bounds = Inset(cell);

        if (!Ordering.IsDefault && header?.Tag is TaskColumn column && column == Ordering.Column)
        {
            // Drawn as a glyph of its own at the end of the header rather than added to the text,
            // so the narrow priority column shows which way it is sorted instead of ellipsizing
            // the arrow away.
            var arrow = bounds with { X = bounds.Right - ArrowWidth, Width = ArrowWidth };
            TextRenderer.DrawText(
                g,
                Ordering.Descending ? "▼" : "▲",
                Font,
                arrow,
                Theme.Accent,
                Flags | TextFormatFlags.Right);

            bounds = bounds with { Width = Math.Max(0, bounds.Width - ArrowWidth) };
        }

        var alignment = header?.TextAlign switch
        {
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            HorizontalAlignment.Right => TextFormatFlags.Right,
            _ => TextFormatFlags.Left,
        };

        TextRenderer.DrawText(g, header?.Text, Font, bounds, Theme.Muted, Flags | alignment);
    }

    /// <summary>
    /// Each sub-item fills its own cell — painting the whole row here would wipe sub-items that
    /// this paint pass isn't going to redraw. Only the strip past the last column is left, and it
    /// does have to be painted, because the background erase is suppressed (see <see cref="WndProc"/>).
    /// </summary>
    protected override void OnDrawItem(DrawListViewItemEventArgs e)
    {
        if (!Buffered(e.Bounds))
            return;

        var columns = 0;
        foreach (ColumnHeader column in Columns)
            columns += column.Width;

        var left = e.Bounds.X + columns;
        if (left >= e.Bounds.Right)
            return;

        using var background = new SolidBrush(Theme.Panel);
        e.Graphics.FillRectangle(background, left, e.Bounds.Y, e.Bounds.Right - left, e.Bounds.Height);
    }

    /// <summary>True while a paint is being served, which is the only drawing that is buffered.</summary>
    private bool _painting;

    /// <summary>How much has been drawn through a paint, and how much was turned away to become one.</summary>
    /// <remarks>
    /// Internal because the fault this control had is invisible from the outside: it drew the right
    /// pixels either way, and what was wrong was which side of a paint it drew them on. A test
    /// crossing the rows with the pointer holds the first of these above nought — refusing to draw
    /// at all would leave the flicker gone and the rows blank, and both readings tell those apart.
    /// </remarks>
    internal int DrawnInPaint { get; private set; }

    /// <summary>How many draws were refused and asked for again as a paint.</summary>
    internal int AskedOutsidePaint { get; private set; }

    /// <summary>Forgets the counts, so a test can measure one stretch of drawing rather than all of it.</summary>
    internal void ForgetDrawCounts() => (DrawnInPaint, AskedOutsidePaint) = (0, 0);

    /// <summary>
    /// Notes which side of a paint the drawing is on, keeps the list's size current through a
    /// resize, and swallows the background erase and the request for a menu where there is no task
    /// to put one on.
    /// </summary>
    /// <remarks>
    /// The control repaints a row as the pointer crosses it, and erasing first leaves it blank for a
    /// frame — the flicker under the mouse. Everything is painted by the draw handlers, so there is
    /// nothing the erase needs to do.
    ///
    /// Whether a draw is inside a paint is not something the draw itself carries, and it is the
    /// whole of the other half of that flicker, so it is noted here. See <see cref="Buffered"/>.
    /// </remarks>
    protected override void WndProc(ref Message m)
    {
        const int WmEraseBackground = 0x0014;
        const int WmContextMenu = 0x007B;
        const int WmPaint = 0x000F;
        const int WmLeftDown = 0x0201;
        const int WmLeftDouble = 0x0203;
        const int WmRightDown = 0x0204;
        const int WmKeyDown = 0x0100;
        const int WmWindowPosChanged = 0x0047;
        const int WmVerticalScroll = 0x0115;
        const int WmMouseWheel = 0x020A;

        // WinForms leaves any row outside the size it has stored for the list to the control's plain
        // drawing — no box, no dots, the system's highlight — and only stores the new size after
        // Windows has handled the resize. Windows can paint during that handling: a list that grows
        // past its last row scrolls back up, and with smooth scrolling on that scroll paints as it
        // goes, so the rows the resize uncovered came out plain and stayed that way. The window
        // already has its new size by now, so this only learns it a step sooner, and WinForms' own
        // update afterwards finds nothing changed.
        if (m.Msg == WmWindowPosChanged)
            UpdateBounds();

        if (m.Msg == WmPaint)
        {
            var started = PerfTrace.Now();
            _painting = true;
            try
            {
                base.WndProc(ref m);
            }
            finally
            {
                _painting = false;
                PerfTrace.Took("outline paint", started);
            }

            return;
        }

        if (m.Msg == WmEraseBackground)
        {
            m.Result = 1;
            return;
        }

        // A press puts the tip away, as it does anywhere. Here rather than in OnMouseDown, which
        // a press on a box, an expander or a heading never reaches. The next move brings it back
        // after the pause, so a row that's just been selected still says what its dot means.
        if (m.Msg is WmLeftDown or WmLeftDouble or WmRightDown)
            _tips.Drop();

        // A menu asked for with the keyboard is about the selected row, wherever that has got to on
        // screen. One asked for with the mouse is about the row under the pointer — and below the
        // last task there is no row for it to be about, so the click gets a menu about the list
        // rather than one aimed at whichever row was selected somewhere else. The two are told
        // apart by lParam, which the keyboard sends as -1.
        //
        // Over a column's header, it's a menu about that column instead. The header sends its
        // right-click here, since it's a window of the list's own.
        if (m.Msg == WmContextMenu && m.LParam != -1 && HeaderColumnAt(m.LParam) is { } header)
        {
            HeaderMenuRequested?.Invoke(header, ScreenPointOf(m.LParam));
            return;
        }

        // The scroll bars send theirs here as well, and they aren't empty space, so a right-click
        // on one opens nothing.
        if (m.Msg == WmContextMenu && m.LParam != -1 && !PointsAtRow(m.LParam))
        {
            var at = ScreenPointOf(m.LParam);
            if (ClientRectangle.Contains(PointToClient(at))) SpaceMenuRequested?.Invoke(at);
            return;
        }

        // The keyboard with nothing selected, in an empty list most likely. It opens in the middle,
        // which is where WinForms opens a row's menu for the keyboard.
        if (m.Msg == WmContextMenu && m.LParam == -1 && SelectedRows.Count == 0)
        {
            SpaceMenuRequested?.Invoke(PointToScreen(new Point(Width / 2, Height / 2)));
            return;
        }

        // A day's heading is not a task, so a click on one is dropped where it lands. Letting the
        // list select it and moving the selection off afterwards works, but the row it settles on
        // lights up and goes out again — a flash on a row nobody clicked.
        if (m.Msg is WmLeftDown or WmLeftDouble or WmRightDown && IsHeadingAt(PointOf(m.LParam)))
            return;

        // Answered here rather than in OnMouseDown, because returning from that doesn't stop
        // anything: the list raises it first and selects the row under the press afterwards. A
        // second press that arrives as a double-click is a second press on the box, the way it is
        // on any checkbox, and not a request to open the task.
        if (m.Msg is WmLeftDown or WmLeftDouble && PressedBoxOrExpander(PointOf(m.LParam), second: m.Msg == WmLeftDouble))
            return;

        // The task under a press, for a drag that starts from it. The list names the row by the
        // index it had when the button went down, and the rows can be rebuilt before the pointer
        // has moved far enough to count as a drag — a sync landing, or a ticked-off task leaving.
        if (m.Msg == WmLeftDown)
            _pressedTask = HitTest(PointOf(m.LParam)).Item?.Index is { } pressed && pressed >= 0 && pressed < _rows.Count ? _rows[pressed].Id : null;

        // Timed for the scrolling budget when the trace is on. The list paints what a scroll
        // uncovers in its own handling of it, so this is the whole of a step, paint and all.
        var scrolling = m.Msg is WmVerticalScroll or WmMouseWheel ? PerfTrace.Now() : 0;
        base.WndProc(ref m);
        if (scrolling != 0) PerfTrace.Took(ScrollStep(m), scrolling);

        // A key can scroll the rows under a pointer that hasn't moved — Page Down, End, an arrow
        // off the edge — and the list scrolls in its own handling of the key, so this is after it.
        if (m.Msg == WmKeyDown)
            _tips.Recheck();
    }

    /// <summary>What kind of scroll step a message is, for the trace to time them apart.</summary>
    /// <remarks>
    /// A page or a drag of the thumb redraws every row showing, and a line or a turn of the wheel
    /// only the rows it uncovers, so their times are nothing alike.
    /// </remarks>
    /// <param name="m">A scroll or wheel message</param>
    /// <returns>A name for the kind of step</returns>
    private static string ScrollStep(Message m)
    {
        const int WmMouseWheel = 0x020A;

        if (m.Msg == WmMouseWheel) return "outline wheel";

        return ((int)m.WParam & 0xFFFF) switch
        {
            0 or 1 => "outline line",
            2 or 3 => "outline page",
            4 or 5 => "outline thumb",
            _ => "outline scroll",
        };
    }

    /// <summary>
    /// Whether this draw will reach the screen through the buffer, and asks for one that will when
    /// it won't.
    /// </summary>
    /// <remarks>
    /// The list redraws a row the first time the pointer enters it, and that redraw does not come
    /// through a paint — it is drawn straight onto the window. Double buffering only covers a
    /// paint, which is why this control has had it all along and flickered anyway: the row's draws,
    /// the item and then each of its cells, land one at a time and the row is watched being
    /// assembled. What it draws is identical to what is already there, which is why it reads as a
    /// flicker rather than as a change.
    ///
    /// So nothing is drawn outside a paint. The row is asked for again as one instead, which comes
    /// back buffered and puts it up in a single go. Asking costs a paint that would not otherwise
    /// have happened, and it happens once per row until something redraws the list.
    /// </remarks>
    /// <param name="bounds">What the draw would have covered</param>
    /// <returns>True to go ahead and draw</returns>
    private bool Buffered(Rectangle bounds)
    {
        if (_painting)
        {
            DrawnInPaint++;
            return true;
        }

        AskedOutsidePaint++;
        Invalidate(bounds);
        return false;
    }

    /// <summary>
    /// Where a button went down, from the position a mouse message packs into its lParam.
    /// </summary>
    /// <remarks>
    /// Client coordinates, unlike the context menu's, which the shell sends in screen ones.
    /// </remarks>
    /// <param name="lParam">Where the button went down, as the message carries it</param>
    /// <returns>The point, in the list's own coordinates</returns>
    private static Point PointOf(nint lParam) => new((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));

    /// <summary>Whether a point in the list is over a day's heading.</summary>
    /// <param name="client">Where to look, in the list's own coordinates</param>
    /// <returns>True when a heading is drawn there</returns>
    internal bool IsHeadingAt(Point client)
        => HitTest(client).Item?.Index is { } index && index >= 0 && index < _rows.Count && _rows[index].IsHeading;

    /// <summary>Whether a screen position packed into an lParam is over a row.</summary>
    private bool PointsAtRow(nint lParam)
        => HitTest(PointToClient(ScreenPointOf(lParam))).Item?.Index is { } index && index >= 0 && index < _rows.Count;

    /// <summary>A screen position packed into an lParam, as a context menu message carries it.</summary>
    /// <param name="lParam">The position, as the message carries it</param>
    /// <returns>The point, in screen coordinates</returns>
    private static Point ScreenPointOf(nint lParam)
        // Signed: a second monitor to the left of the main one puts the pointer at a negative x.
        => new((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));

    /// <summary>
    /// The column whose header is under a screen position, or null when it isn't over the header.
    /// </summary>
    /// <remarks>
    /// Asked of the header itself, which knows where its columns are however they've been dragged
    /// about and however far the list is scrolled sideways.
    /// </remarks>
    /// <param name="lParam">The position, as a context menu message carries it</param>
    /// <returns>The column, <see cref="TaskColumn.None"/> past the last one, or null off the header</returns>
    private TaskColumn? HeaderColumnAt(nint lParam)
    {
        const int LvmGetHeader = 0x101F;
        const int HdmHitTest = 0x1206;
        const int HhtOnHeader = 0x0002;
        const int HhtOnDivider = 0x0004;

        var header = SendMessage(Handle, LvmGetHeader, 0, 0);
        if (header == 0 || !GetWindowRect(header, out var bounds)) return null;

        var screen = ScreenPointOf(lParam);
        if (screen.X < bounds.Left || screen.X >= bounds.Right || screen.Y < bounds.Top || screen.Y >= bounds.Bottom)
        {
            return null;
        }

        var hit = new HeaderHitTest { X = screen.X - bounds.Left, Y = screen.Y - bounds.Top };
        SendMessage(header, HdmHitTest, 0, ref hit);

        // The header past the last column is still the header, and its menu is the one with the
        // columns in, so it answers with no column rather than nothing.
        return (hit.Flags & (HhtOnHeader | HhtOnDivider)) != 0 && hit.Item >= 0 && hit.Item < Columns.Count && Columns[hit.Item].Tag is TaskColumn column
            ? column
            : TaskColumn.None;
    }

    /// <summary>What the header is asked about a point, and answers with the column there.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HeaderHitTest
    {
        public int X;
        public int Y;
        public int Flags;
        public int Item;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessage(nint window, int message, nint wParam, ref HeaderHitTest lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        if (!Buffered(e.Bounds))
            return;

        if (e.ItemIndex >= _rows.Count || e.ColumnIndex < 0 || e.ColumnIndex >= Columns.Count)
            return;

        var row = _rows[e.ItemIndex];

        // Not e.ItemState: in virtual owner-draw mode its Selected flag is unreliable for sub-items,
        // which painted rows as selected simply because the mouse passed over them.
        var selected = IsSelected(e.ItemIndex);

        // A completed row is greyed and struck through: it is here to be seen and reopened, not
        // read alongside the work that is still outstanding. A recurring one waiting to hear its
        // next date looks the same, so ticking it off visibly does something.
        var done = OutlineCells.DrawnDone(row);
        var text = selected ? Theme.OnAccent : done ? Theme.Muted : Theme.Text;
        var muted = selected ? Theme.OnAccent : Theme.Muted;
        var font = done ? Struck : Font;

        e.Graphics.FillRectangle(Background(selected), e.Bounds);

        // Which column this is comes from the header's own tag rather than its position, so adding
        // one can't leave a cell drawn under the wrong heading.
        if (Columns[e.ColumnIndex].Tag is not TaskColumn column)
            return;

        if (row.IsHeading)
        {
            DrawDay(e.Graphics, e.Bounds, row, column, selected ? Theme.OnAccent : Theme.Text);
            return;
        }

        switch (OutlineCells.PaintOf(column))
        {
            case CellPaint.Priority:
                DrawPriority(e.Graphics, e.Bounds, row, selected);
                break;

            case CellPaint.Project:
                DrawProject(e.Graphics, e.Bounds, row, selected, muted);
                break;

            case CellPaint.Labels:
                DrawLabels(e.Graphics, e.Bounds, row, selected, muted);
                break;

            // The task's own column is words like the others, but they start after the indent and
            // the expander rather than at the edge of the cell.
            case CellPaint.Written when column == TaskColumn.Content:
                var bounds = e.Bounds;
                bounds.X += row.Depth * IndentWidth;
                bounds.Width -= row.Depth * IndentWidth;
                DrawGuides(e.Graphics, e.Bounds, row.Depth, IndentWidth, selected ? Theme.OnAccent : Theme.Border);

                // The words start after the expander whether or not there is one to draw.
                if (row.HasChildren)
                    ExpanderGlyph.Draw(e.Graphics, Expander(bounds), row.Collapsed, AtScale(ExpanderGlyphAt96), selected ? Theme.OnAccent : Theme.Muted);

                bounds.X += ExpanderWidth;
                bounds.Width -= ExpanderWidth;

                DrawCheck(e.Graphics, Checkbox(bounds, DeviceDpi), done, selected ? Theme.OnAccent : Theme.Muted);

                TextRenderer.DrawText(e.Graphics, OutlineCells.CellOf(row, column), font, Words(e.Bounds, row.Depth), text, Flags);
                break;

            // The same face the task's own column uses, so a finished task's dates are struck
            // through with its name rather than left reading as though they still stood.
            //
            // Not at all when there's nothing to write, an undated task's due date for one. A write
            // is a call into GDI that costs as much with no words as with some.
            default:
                if (OutlineCells.CellOf(row, column) is { Length: > 0 } words)
                {
                    TextRenderer.DrawText(e.Graphics, words, font, Inset(e.Bounds), muted, Flags);
                }

                break;
        }

        DrawDropMark(e.Graphics, e.Bounds, e.ItemIndex, column);
    }

    /// <summary>The face a day's heading is set in, made on first use like the struck one.</summary>
    private Font Heading => _heading ??= new Font(Font, FontStyle.Bold);

    private Font? _heading;

    /// <summary>
    /// Draws the row that heads a day's tasks: a rule across the list, and the day above it.
    /// </summary>
    /// <remarks>
    /// The rule is drawn a cell at a time, since that is how the list hands the row out — each
    /// cell's share of it lines up with the next to make one line across the width. The day itself
    /// is written in the task column, which is the widest and the one the eye starts at.
    /// </remarks>
    /// <param name="g">What to draw on</param>
    /// <param name="bounds">The cell being drawn</param>
    /// <param name="row">The heading row</param>
    /// <param name="column">Which column this cell belongs to</param>
    /// <param name="colour">What to write the day in, which the selection changes</param>
    private void DrawDay(Graphics g, Rectangle bounds, TaskRow row, TaskColumn column, Color colour)
    {
        g.DrawLine(Rule, bounds.Left, bounds.Top, bounds.Right, bounds.Top);

        if (column != TaskColumn.Content)
            return;

        // A column's heading under a section's or a day's sits one level in, so the two read as
        // a heading and the groups within it.
        var words = Inset(bounds);
        words.X += row.Depth * IndentWidth;
        words.Width = Math.Max(0, words.Width - (row.Depth * IndentWidth));

        TextRenderer.DrawText(g, row.Content, Heading, words, colour, Flags);
    }

    /// <summary>
    /// The line drawn above a day's heading, held like the fonts rather than made per cell.
    /// </summary>
    /// <remarks>
    /// A heading is handed out a cell at a time and redrawn whenever the pointer crosses the row,
    /// so a pen built per call is six of them per pass over one row.
    /// </remarks>
    private Pen Rule => _rule ??= new Pen(Theme.Border);

    private Pen? _rule;

    /// <summary>Where the expander sits, given the row's first column already moved in by its depth.</summary>
    private Rectangle Expander(Rectangle indented)
        => new(indented.X, indented.Y, ExpanderWidth, indented.Height);

    /// <summary>
    /// Where a task's words are written in its Task cell: past its indent, the expander's room and
    /// the box's.
    /// </summary>
    /// <param name="cell">The row's Task cell</param>
    /// <param name="depth">How many levels down the task sits</param>
    /// <returns>The rectangle the words are handed to TextRenderer in</returns>
    private Rectangle Words(Rectangle cell, int depth)
    {
        var taken = (depth * IndentWidth) + ExpanderWidth + CheckWidth;
        return Inset(new Rectangle(cell.X + taken, cell.Y, cell.Width - taken, cell.Height));
    }

    /// <summary>Where a row's words are written, in the list's own coordinates.</summary>
    /// <param name="index">The row</param>
    /// <returns>The rectangle the words are handed to TextRenderer in</returns>
    internal Rectangle WordsOf(int index)
    {
        var row = GetItemRect(index, ItemBoundsPortion.Entire);
        return Words(new Rectangle(row.X, row.Y, Columns[0].Width, row.Height), _rows[index].Depth);
    }

    /// <summary>
    /// Where the box that ticks a task off sits, given the row already moved past its expander.
    /// </summary>
    /// <param name="indented">The first column, indented and past the expander's room</param>
    /// <param name="dpi">The display's dots per inch, which is 96 at 100%</param>
    /// <returns>The square the box is drawn in, centred in the room it's given</returns>
    internal static Rectangle Checkbox(Rectangle indented, int dpi = 96)
    {
        var size = Math.Min(StartupLayout.Scaled(CheckSizeAt96, dpi), Math.Max(0, indented.Height - StartupLayout.Scaled(4, dpi)));

        return new Rectangle(
            indented.X + ((StartupLayout.Scaled(CheckAt96, dpi) - size) / 2),
            indented.Y + ((indented.Height - size) / 2),
            size,
            size);
    }

    /// <summary>
    /// Draws the box that ticks a task off: a square, and a tick in it once it's done.
    /// </summary>
    /// <remarks>
    /// Drawn rather than asked of Windows. A themed checkbox comes out in the system's colours,
    /// which on the dark theme is a pale box on a dark row — and the tick is three points, which
    /// is less code than fetching the renderer and correcting what it gives back.
    /// </remarks>
    /// <param name="g">What to draw on</param>
    /// <param name="bounds">The square the box fills</param>
    /// <param name="ticked">Whether the task is done</param>
    /// <param name="colour">What to draw it in</param>
    internal static void DrawCheck(Graphics g, Rectangle bounds, bool ticked, Color colour)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        using var pen = new Pen(colour);

        // The square is four straight lines, which smoothing only softens; the tick is diagonal,
        // and unsmoothed at this size it reads as a staircase.
        g.DrawRectangle(pen, bounds);

        if (!ticked)
            return;

        var was = g.SmoothingMode;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        try
        {
            var inset = Math.Max(2, bounds.Width / 5);
            var foot = new Point(bounds.Left + inset, bounds.Top + (bounds.Height / 2));
            var turn = new Point(bounds.Left + (bounds.Width / 2) - 1, bounds.Bottom - inset - 1);
            var head = new Point(bounds.Right - inset, bounds.Top + inset);

            g.DrawLines(pen, [foot, turn, head]);
        }
        finally
        {
            g.SmoothingMode = was;
        }
    }

    /// <summary>Faint vertical rules showing how deep a sub-task sits.</summary>
    private static void DrawGuides(Graphics g, Rectangle bounds, int depth, int indent, Color colour)
    {
        if (depth == 0)
            return;

        using var pen = new Pen(colour);
        for (var level = 0; level < depth; level++)
        {
            var x = bounds.X + (level * indent) + (indent / 2);
            g.DrawLine(pen, x, bounds.Top, x, bounds.Bottom);
        }
    }

    /// <summary>
    /// What each label is coloured with, by name.
    /// </summary>
    /// <remarks>
    /// Given rather than looked up: labels join by name (§6.2), and the control has no model to ask.
    /// A label missing from here is drawn in the muted colour, which is what every label looked like
    /// before there were any.
    /// </remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal IReadOnlyDictionary<string, Color> LabelColours { get; set; } =
        new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The project a task is in, behind the dot Todoist gives that project.</summary>
    private void DrawProject(Graphics g, Rectangle bounds, TaskRow row, bool selected, Color muted)
    {
        var text = Inset(bounds);

        if (OutlineCells.ProjectDot(row, selected) is { } dot)
            DrawDot(g, ref text, Theme.ToColor(dot.Colour), dot.Ringed ? Theme.OnAccent : null);

        if (row.Project.Length > 0) TextRenderer.DrawText(g, row.Project, Font, text, muted, Flags);
    }

    /// <summary>
    /// The labels of a row as this list writes them, each in its colour.
    /// </summary>
    /// <remarks>
    /// Which colour each gets is Presentation's; this is only where the list's own colours go in.
    /// Kept apart from the drawing so a test can check the list uses the colours it's given.
    /// </remarks>
    /// <param name="row">The task the cell belongs to</param>
    /// <param name="selected">Whether the row is drawn selected</param>
    /// <param name="muted">The colour for a label with none of its own</param>
    /// <returns>Each run of text with the colour to write it in</returns>
    internal IEnumerable<(string Text, Color Colour)> LabelRuns(TaskRow row, bool selected, Color muted)
        => OutlineCells.LabelRuns(row, selected, LabelColours).Select(run => (run.Text, run.Colour ?? muted));

    /// <summary>Writes the labels along the column, one after another in their own colours.</summary>
    private void DrawLabels(Graphics g, Rectangle bounds, TaskRow row, bool selected, Color muted)
    {
        var text = Inset(bounds);

        foreach (var (written, colour) in LabelRuns(row, selected, muted))
        {
            if (text.Width <= 0)
                return;

            TextRenderer.DrawText(g, written, Font, text, colour, Flags);

            var width = LabelWidth(g, written);
            text.X += width;
            text.Width -= width;
        }
    }

    /// <summary>How far a label moves the next one along: its words and the space after them.</summary>
    /// <remarks>
    /// Measured once in the list's font, and kept until the font changes. Not against the room left
    /// in the cell, which only matters for words that are cut short, and the last label drawn is
    /// the only one that can be.
    /// </remarks>
    /// <param name="dc">What the label is drawn on</param>
    /// <param name="written">The label as the list writes it</param>
    /// <returns>The width in pixels</returns>
    internal int LabelWidth(IDeviceContext dc, string written)
    {
        if (_labelWidths.TryGetValue(written, out var width)) return width;

        width = TextRenderer.MeasureText(dc, written + " ", Font, new Size(int.MaxValue, int.MaxValue), Flags).Width;
        if (_labelWidths.Count >= LabelWidthsKept) _labelWidths.Clear();
        _labelWidths[written] = width;
        return width;
    }

    /// <summary>How many label widths are kept just now.</summary>
    internal int LabelWidthCount => _labelWidths.Count;

    /// <summary>
    /// Draws a colour's dot at the left of <paramref name="bounds"/>, and takes its room.
    /// </summary>
    /// <remarks>
    /// A ring goes round the outside rather than eating into the dot, so the dot's the same size
    /// either way and the text after it doesn't shift when the row's selected.
    /// </remarks>
    /// <param name="g">What to draw on</param>
    /// <param name="bounds">The room left in the cell, moved past the dot once it's drawn</param>
    /// <param name="colour">What the dot's filled with</param>
    /// <param name="ring">What to ring it with, or null for no ring</param>
    private void DrawDot(Graphics g, ref Rectangle bounds, Color colour, Color? ring)
    {
        var size = Math.Min(AtScale(DotAt96), bounds.Height - AtScale(8));
        if (size <= 0)
            return;

        var dot = new Rectangle(bounds.X, bounds.Y + ((bounds.Height - size) / 2), size, size);

        if (ring is { } around)
        {
            var width = AtScale(DotRingAt96);
            Dots.Fill(g, Rectangle.Inflate(dot, width, width), around);
        }

        Dots.Fill(g, dot, colour);

        var taken = size + (TextInset / 2);
        bounds.X += taken;
        bounds.Width = Math.Max(0, bounds.Width - taken);
    }

    /// <summary>
    /// Draws a row's priority: its dot, and its number after it when they're showing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dot and the number are centred as a pair, and a task with no dot leaves the room for one,
    /// so the numbers stand in line down the column. Too narrow for both, the pair starts at the
    /// cell's edge, and it's the number that's cut short.
    /// </para>
    /// <para>
    /// The number's in the dot's colour except on a selected row, where it's in the colour everything
    /// else there is written in. The accent's nearly the same amber as a 2.
    /// </para>
    /// <para>
    /// Internal so a test can draw one onto a bitmap, which the list itself won't be drawn into.
    /// </para>
    /// </remarks>
    /// <param name="g">What to draw on</param>
    /// <param name="bounds">The cell</param>
    /// <param name="row">The task the cell belongs to</param>
    /// <param name="selected">Whether the row is drawn selected</param>
    internal void DrawPriority(Graphics g, Rectangle bounds, TaskRow row, bool selected)
    {
        var size = Math.Min(AtScale(PriorityDotAt96), bounds.Height - AtScale(8));
        if (size <= 0) return;

        var colour = Theme.ForPriority(row.Priority);
        var left = bounds.X + ((bounds.Width - size) / 2);

        if (PriorityNumbers)
        {
            var toNumber = size + AtScale(PriorityGapAt96);
            var width = PriorityNumberWidth(g);
            left = bounds.X + Math.Max(0, (bounds.Width - toNumber - width) / 2);

            var number = Rectangle.Intersect(bounds, new Rectangle(left + toNumber, bounds.Y, width, bounds.Height));
            if (number.Width > 0)
            {
                TextRenderer.DrawText(g, OutlineCells.PriorityNumber(row), Font, number, selected ? Theme.OnAccent : colour, NumberFlags);
            }
        }

        if (row.Priority != Priority.P4)
        {
            Dots.Fill(g, new Rectangle(left, bounds.Y + ((bounds.Height - size) / 2), size, size), colour);
        }
    }

    /// <summary>How wide a priority's number is, measured once in the list's font.</summary>
    /// <remarks>The 4's width for all of them, so the dots stay in line whatever number follows.</remarks>
    /// <param name="dc">What the number is drawn on</param>
    /// <returns>The width in pixels</returns>
    private int PriorityNumberWidth(IDeviceContext dc)
        => _priorityNumberWidth ??= TextRenderer.MeasureText(dc, "4", Font, new Size(int.MaxValue, int.MaxValue), NumberFlags).Width;

    private int? _priorityNumberWidth;

    /// <summary>
    /// How a priority's number is written: with no room left either side, so it sits by its dot.
    /// </summary>
    private static TextFormatFlags NumberFlags
        => TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    /// <summary>
    /// How a cell's words are written: on one line, centred top to bottom, cut short with an ellipsis.
    /// </summary>
    /// <remarks>
    /// Single line said outright, though a cell never holds more than one. Without it, centring top
    /// to bottom is worked out by measuring the words first, and with the ellipsis that took each
    /// write from about 28 µs to 55. A page of rows is a hundred and more of them.
    /// </remarks>
    private static TextFormatFlags Flags
        => TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

    private static Rectangle Inset(Rectangle bounds)
        => new(bounds.X + TextInset, bounds.Y, Math.Max(0, bounds.Width - (TextInset * 2)), bounds.Height);
}
