using ObjCRuntime;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The command palette: type a few letters of a view, a project, a label, a filter or an action,
/// and press Return to go there or do it.
/// </summary>
/// <remarks>
/// What it lists, and in what order for what's typed, is the presenter's — the same palette the
/// Windows window shows. Only the actions the Mac can carry out are kept, so one the presenter
/// gains before the Mac has it isn't offered to do nothing. What's chosen is handed back to the
/// window, which does it the way its menus would.
/// </remarks>
/// <param name="entries">The palette's entries for what's been typed</param>
/// <param name="chosen">Told what was chosen, once the palette has closed</param>
internal sealed class PaletteController(Func<string, IReadOnlyList<PaletteEntry>> entries, Action<PaletteEntry> chosen, Action close)
    : SearchPopoverController(close)
{
    private const string CellId = "Entry";

    /// <summary>The actions this window can carry out from the palette.</summary>
    public static readonly IReadOnlySet<AppCommand> Offered = new HashSet<AppCommand>
    {
        AppCommand.NewTask,
        AppCommand.NewProject,
        AppCommand.NewSection,
        AppCommand.SyncNow,
        AppCommand.ToggleCompleted,
        AppCommand.ToggleSubtasks,
        AppCommand.GroupBySection,
        AppCommand.Undo,
        AppCommand.Redo,
        AppCommand.About,
        AppCommand.Reconnect,
        AppCommand.Settings,
        AppCommand.CheckForUpdates,
        AppCommand.SignOut,
    };

    private IReadOnlyList<PaletteEntry> _shown = [];

    protected override int RowCount => _shown.Count;

    /// <summary>What the palette lists for what's typed: every place, and the actions this window offers.</summary>
    public static IReadOnlyList<PaletteEntry> Listed(IReadOnlyList<PaletteEntry> entries)
        => entries.Where(e => e.Kind != PaletteKind.Action || Offered.Contains(e.Command)).ToList();

    public override void LoadView()
    {
        Table.Target = this;
        Table.DoubleAction = new Selector("entryClicked:");

        View = Lay(Strings.PaletteHeading, Strings.PalettePlaceholder, new Source(this), new Delegate(this), 380, 300);
        ShowMatches();
    }

    private PaletteEntry? Selected
        => Table.SelectedRow >= 0 && Table.SelectedRow < _shown.Count ? _shown[(int)Table.SelectedRow] : null;

    protected override void ShowMatches()
    {
        _shown = Listed(entries(Field.StringValue));
        Table.ReloadData();

        // Always resting on the first, so Return goes to the best match without an arrow first.
        if (_shown.Count > 0)
        {
            Table.SelectRow(0, byExtendingSelection: false);
            Table.ScrollRowToVisible(0);
        }
    }

    [Export("entryClicked:")]
    private void EntryClicked(NSObject sender) => Confirm();

    protected override void Confirm()
    {
        if (Selected is not { } entry)
            return;

        // Closed first, so what it does — a sheet, another popover — isn't opened over the palette.
        Close();
        chosen(entry);
    }

    private sealed class Source(PaletteController owner) : NSTableViewDataSource
    {
        public override nint GetRowCount(NSTableView tableView) => owner._shown.Count;
    }

    private sealed class Delegate(PaletteController owner) : NSTableViewDelegate
    {
        public override NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var cell = tableView.MakeView(CellId, owner) as Cell ?? new Cell(CellId);
            cell.Show(owner._shown[(int)row]);
            return cell;
        }
    }

    /// <summary>
    /// One entry: a tick for an action whose setting is on, its name, and what kind of thing it is,
    /// since a project and a label can share a name.
    /// </summary>
    private sealed class Cell : NSTableCellView
    {
        private readonly NSImageView _tick = new();
        private readonly NSTextField _name = NSTextField.CreateLabel(string.Empty);
        private readonly NSTextField _kind = NSTextField.CreateLabel(string.Empty);

        public Cell(string identifier)
        {
            Identifier = identifier;

            _tick.Image = NSImage.GetSystemSymbol("checkmark", null);
            _name.LineBreakMode = NSLineBreakMode.TruncatingTail;
            _name.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);
            _kind.TextColor = NSColor.SecondaryLabel;
            _kind.SetContentHuggingPriorityForOrientation(750, NSLayoutConstraintOrientation.Horizontal);

            foreach (var view in new NSView[] { _tick, _name, _kind })
            {
                view.TranslatesAutoresizingMaskIntoConstraints = false;
                AddSubview(view);
            }

            TextField = _name;

            NSLayoutConstraint.ActivateConstraints(
            [
                _tick.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 4),
                _tick.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _name.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 22),
                _name.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _kind.LeadingAnchor.ConstraintGreaterThanOrEqualTo(_name.TrailingAnchor, 6),
                _kind.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -6),
                _kind.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            ]);
        }

        public void Show(PaletteEntry entry)
        {
            _tick.Hidden = !entry.Checked;
            _name.StringValue = entry.Label;
            _kind.StringValue = entry.Hint;
        }
    }
}
