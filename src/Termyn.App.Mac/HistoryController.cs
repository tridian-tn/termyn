using System.Globalization;
using CoreGraphics;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The History window: what's been done in Termyn, newest first, the way the Windows one lists it.
/// </summary>
/// <remarks>
/// Read from the presenter's history when it opens and again whenever that says it's changed, so it
/// keeps up with what's done while it's open. Kept across restarts, since the history is written to
/// its own file, and emptied with the account when it signs out.
/// </remarks>
internal sealed class HistoryController : NSWindowController
{
    private readonly ActionHistory _history;
    private readonly NSTableView _table = new();
    private readonly NSTextField _empty = NSTextField.CreateLabel(Strings.HistoryEmpty);
    private readonly NSButton _clear;
    private IReadOnlyList<string> _lines = [];

    public HistoryController(ActionHistory history)
        : base(new NSWindow(
            new CGRect(0, 0, 460, 420),
            NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.Resizable | NSWindowStyle.Miniaturizable,
            NSBackingStore.Buffered,
            deferCreation: false))
    {
        _history = history;

        var window = Window;
        window.Title = Strings.HistoryTitle;
        window.MinSize = new CGSize(320, 240);
        window.ReleaseWhenClosed(false);

        var intro = NSTextField.CreateWrappingLabel(Strings.HistoryIntro);
        intro.TextColor = NSColor.SecondaryLabel;

        var column = new NSTableColumn("Line") { ResizingMask = NSTableColumnResizing.Autoresizing };
        _table.AddColumn(column);
        _table.HeaderView = null;
        _table.Style = NSTableViewStyle.Inset;
        _table.UsesAlternatingRowBackgroundColors = true;
        _table.DataSource = new Source(this);
        _table.Delegate = new Delegate(this);

        var scroll = new NSScrollView
        {
            DocumentView = _table,
            HasVerticalScroller = true,
            AutohidesScrollers = true,
        };

        _empty.TextColor = NSColor.SecondaryLabel;
        _clear = NSButton.CreateButton(Strings.HistoryClear, ClearHistory);

        var content = new NSView();
        foreach (var view in new NSView[] { intro, scroll, _empty, _clear })
        {
            view.TranslatesAutoresizingMaskIntoConstraints = false;
            content.AddSubview(view);
        }

        NSLayoutConstraint.ActivateConstraints(
        [
            intro.TopAnchor.ConstraintEqualTo(content.TopAnchor, 16),
            intro.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 20),
            intro.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -20),
            scroll.TopAnchor.ConstraintEqualTo(intro.BottomAnchor, 10),
            scroll.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor, 12),
            scroll.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -12),
            scroll.BottomAnchor.ConstraintEqualTo(_clear.TopAnchor, -12),
            _empty.CenterXAnchor.ConstraintEqualTo(scroll.CenterXAnchor),
            _empty.CenterYAnchor.ConstraintEqualTo(scroll.CenterYAnchor),
            _clear.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor, -20),
            _clear.BottomAnchor.ConstraintEqualTo(content.BottomAnchor, -16),
        ]);

        window.ContentView = content;
        if (!window.SetFrameUsingName("History"))
            window.Center();

        // Where it was left, as the main window is.
        window.FrameAutosaveName = "History";

        _history.Changed += OnChanged;
        Fill();
    }

    /// <summary>The lines the window shows, newest first, for a test.</summary>
    internal IReadOnlyList<string> Lines => _lines;

    /// <summary>
    /// Empties the history. The list follows from the history's own word that it changed, rather
    /// than being read in here as well, which read it twice for every clear.
    /// </summary>
    internal void ClearHistory() => _history.Clear();

    /// <summary>
    /// One entry as the list shows it: the time, then what was done.
    /// </summary>
    /// <remarks>
    /// The time alone for today, as the Windows list has it, and the day as well for anything
    /// before: the list is kept across restarts here, and "09:30" is no help for last Tuesday.
    /// </remarks>
    /// <param name="entry">Something done</param>
    /// <param name="today">Today, where the user is</param>
    /// <returns>The line, such as "09:30   Completed “Buy milk”"</returns>
    public static string Line(HistoryEntry entry, DateOnly today)
    {
        var at = entry.At.ToLocalTime();
        var when = DateOnly.FromDateTime(at.DateTime) == today
            ? at.ToString("t", CultureInfo.CurrentCulture)
            : at.ToString("g", CultureInfo.CurrentCulture);

        return $"{when}   {entry.Said}";
    }

    /// <summary>Reads the list in again.</summary>
    private void Fill()
    {
        Fills++;
        var today = DateOnly.FromDateTime(DateTime.Now);
        _lines = _history.Recent().Select(e => Line(e, today)).ToList();
        _table.ReloadData();

        _empty.Hidden = _lines.Count > 0;
        _clear.Enabled = _lines.Count > 0;
    }

    /// <summary>Set while a refill is waiting to run, so a burst of changes is one read, not one each.</summary>
    private int _refilling;

    /// <summary>
    /// Reads the list in again once the run loop comes round, however many changes arrive first.
    /// </summary>
    /// <remarks>
    /// Raised on whichever thread noted it, which for a sync's own isn't the main one. Each refill
    /// reads the history file, so a run of typing in a description was a read and a reload per pause.
    /// </remarks>
    private void OnChanged()
    {
        if (Interlocked.Exchange(ref _refilling, 1) == 1)
            return;

        BeginInvokeOnMainThread(() =>
        {
            Interlocked.Exchange(ref _refilling, 0);

            // Queued before the window was let go of, and come round after: the table it would
            // fill has gone with it.
            if (!_closed)
                Fill();
        });
    }

    /// <summary>Set once the window's been let go of, before the history is, so a refill queued just before does nothing.</summary>
    private volatile bool _closed;

    /// <summary>How many times the list has been read in, for a test.</summary>
    internal int Fills { get; private set; }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed = true;
            _history.Changed -= OnChanged;
        }

        base.Dispose(disposing);
    }

    private sealed class Source(HistoryController owner) : NSTableViewDataSource
    {
        public override nint GetRowCount(NSTableView tableView) => owner._lines.Count;
    }

    private sealed class Delegate(HistoryController owner) : NSTableViewDelegate
    {
        private const string CellId = "Line";

        public override NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var cell = tableView.MakeView(CellId, owner) as NSTableCellView;
            if (cell is null)
            {
                var text = NSTextField.CreateLabel(string.Empty);
                text.LineBreakMode = NSLineBreakMode.TruncatingTail;
                text.TranslatesAutoresizingMaskIntoConstraints = false;

                cell = new NSTableCellView { Identifier = CellId, TextField = text };
                cell.AddSubview(text);
                NSLayoutConstraint.ActivateConstraints(
                [
                    text.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 4),
                    text.TrailingAnchor.ConstraintEqualTo(cell.TrailingAnchor, -4),
                    text.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
                ]);
            }

            cell.TextField!.StringValue = owner._lines[(int)row];
            cell.TextField.ToolTip = owner._lines[(int)row];
            return cell;
        }
    }
}
