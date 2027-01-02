using System.Globalization;
using ObjCRuntime;
using Termyn.Core.Model;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The sidebar: the smart views, then Favourites, Projects, Labels and Filters, as a source list.
/// </summary>
/// <remarks>
/// Built from the presenter's flat list, nested by depth the way the Windows tree is: a row's parent
/// is the last row seen one level up. The headings are group rows, so they take the system's
/// heading style and the Show/Hide that appears over them on hover.
///
/// Its rows are edited from here too: a right-click menu, Return to rename a row where it stands
/// and Delete to delete it, as Finder's list does, and dragging a project or section to reorder it.
/// All of it goes through <see cref="SidebarCommands"/>.
/// </remarks>
internal sealed class SidebarController : NSViewController
{
    /// <summary>What a sidebar row is carried as while it's dragged: its key.</summary>
    public const string RowDragType = "net.tridian.termyn.sidebar-row";

    private readonly Action<string> _select;
    private readonly SidebarOutline _outline;
    private readonly HashSet<string> _collapsed = [];

    private IReadOnlyList<SidebarNode> _shown = [];
    private List<Item> _roots = [];

    /// <summary>
    /// Set while the outline is being filled in from the presenter, so the selection and expansion
    /// that does aren't taken as the user's.
    /// </summary>
    private bool _rendering;

    /// <summary>The row being renamed where it stands, by key, or null when none is.</summary>
    private string? _renaming;

    /// <summary>
    /// The newest render that came while a row was being renamed, held back until the renaming's
    /// done: rebuilt underneath it, the outline would take the box away mid-word.
    /// </summary>
    private (IReadOnlyList<SidebarNode> Nodes, string Key)? _heldBack;

    private readonly TaskCommands _commands;
    private readonly SidebarCommands _edits;

    public SidebarController(Action<string> select, TaskCommands commands, SidebarCommands edits)
    {
        _select = select;
        _commands = commands;
        _edits = edits;
        _edits.BeginRename = BeginRename;
        _outline = new SidebarOutline(this);
    }

    /// <summary>The row that's selected, or null when none is.</summary>
    public SidebarNode? SelectedNode => _outline.ItemAtRow(_outline.SelectedRow) is Item item ? item.Node : null;

    /// <summary>
    /// The row the right-click menu was opened over, while it's open, or null.
    /// </summary>
    /// <remarks>
    /// Taken from the right-click itself rather than from <c>clickedRow</c>, which a left click
    /// sets too and which can still name a row clicked a while ago.
    /// </remarks>
    private SidebarNode? _menuRow;

    /// <summary>The menu for a right-click below the last row.</summary>
    private NSMenu? _spaceMenu;

    /// <summary>
    /// The row a command from the right-click menu is for: the one it was opened over, which a
    /// source list rings without selecting, as Finder's sidebar does — or the selected one when the
    /// menu came some other way.
    /// </summary>
    private SidebarNode? Target => _menuRow ?? SelectedNode;

    [Export(SidebarMenu.Action)]
    private void RunSidebarCommand(NSMenuItem sender) => _edits.Run(SidebarMenu.CommandOf(sender), Target);

    /// <summary>
    /// ⌘Z here takes back the last tick or delete too, and ⇧⌘Z does it again, the same as over the
    /// list: undo is the account's, not the list's, and the sidebar is where the focus often is.
    /// </summary>
    /// <remarks>Answered here because the window would otherwise hand it to its own undo manager.</remarks>
    [Export("undo:")]
    private void Undo(NSObject sender) => _commands.Run(Presentation.AppCommand.Undo, null);

    [Export("redo:")]
    private void Redo(NSObject sender) => _commands.Run(Presentation.AppCommand.Redo, null);

    [Export("validateMenuItem:")]
    private bool ValidateMenuItem(NSMenuItem item)
    {
        switch (item.Action?.Name)
        {
            case "undo:":
                return _commands.State(AppCommand.Undo, null).Enabled;

            case "redo:":
                return _commands.State(AppCommand.Redo, null).Enabled;

            // Named and greyed for the row it's about, as the task menu is for its task.
            case SidebarMenu.Action:
                var command = SidebarMenu.CommandOf(item);
                var node = Target;
                var state = _edits.State(command, node);
                item.Title = SidebarCommands.Label(command, state, node);
                return state.Enabled;

            default:
                return true;
        }
    }

    public override void LoadView()
    {
        var column = new NSTableColumn("Name");
        _outline.AddColumn(column);
        _outline.OutlineTableColumn = column;
        _outline.HeaderView = null;
        _outline.Style = NSTableViewStyle.SourceList;

        // The default, which follows the sidebar icon size chosen in System Settings.
        _outline.RowSizeStyle = NSTableViewRowSizeStyle.Default;
        _outline.DataSource = new Source(this);
        _outline.Delegate = new Delegate(this);
        _outline.RegisterForDraggedTypes([TaskListController.TaskDragType, RowDragType]);
        _outline.SetDraggingSourceOperationMask(NSDragOperation.Move, isLocal: true);
        _outline.Menu = SidebarMenu.Build(this);
        _spaceMenu = SidebarMenu.BuildForSpace(this);

        View = new NSScrollView
        {
            DocumentView = _outline,
            HasVerticalScroller = true,
            AutohidesScrollers = true,
            DrawsBackground = false,
        };
    }

    /// <summary>Shows the presenter's sidebar, rebuilding only when it changed.</summary>
    /// <param name="nodes">The rows, flat, nested by their depth</param>
    /// <param name="selectedKey">The key of the row the presenter has selected</param>
    public void Render(IReadOnlyList<SidebarNode> nodes, string selectedKey)
    {
        if (_renaming is not null)
        {
            _heldBack = (nodes, selectedKey);
            return;
        }

        _rendering = true;
        try
        {
            if (!nodes.SequenceEqual(_shown))
            {
                _shown = nodes;
                _roots = Nest(nodes);
                _outline.ReloadData();
                Expand(_roots);
            }

            Select(selectedKey);
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>A row's parent is the last row seen one level up, as the Windows tree reads it.</summary>
    private static List<Item> Nest(IReadOnlyList<SidebarNode> nodes)
    {
        var roots = new List<Item>();
        var last = new List<Item>();

        foreach (var node in nodes)
        {
            var item = new Item(node);
            if (node.Depth > 0 && node.Depth <= last.Count)
                last[node.Depth - 1].Children.Add(item);
            else
                roots.Add(item);

            var depth = Math.Min(node.Depth, last.Count);
            last.RemoveRange(depth, last.Count - depth);
            last.Add(item);
        }

        return roots;
    }

    /// <summary>Opens everything the user hasn't closed, so a new project arrives open.</summary>
    private void Expand(IEnumerable<Item> items)
    {
        foreach (var item in items.Where(i => i.Children.Count > 0 && !_collapsed.Contains(i.Node.Key)))
        {
            _outline.ExpandItem(item);
            Expand(item.Children);
        }
    }

    private void Select(string key)
    {
        var row = Find(_roots, key) is { } item ? _outline.RowForItem(item) : -1;
        if (row < 0)
        {
            _outline.DeselectAll(this);
            return;
        }

        if (row != _outline.SelectedRow)
        {
            _outline.SelectRow(row, byExtendingSelection: false);
            _outline.ScrollRowToVisible(row);
        }
    }

    /// <summary>Opens a row's name for editing where it stands, and renames it with what's typed.</summary>
    private void BeginRename(SidebarNode node)
    {
        if (Find(_roots, node.Key) is not { } item)
            return;

        var row = _outline.RowForItem(item);
        if (row < 0)
            return;

        // Into view first, so the row has a cell in the window to type in: one fetched while it's
        // scrolled away isn't in the window at all, and couldn't take the focus.
        //
        // Not selected. Selecting a sidebar row opens its view, and a rename from the right-click
        // menu is about the row under the pointer, not a wish to go there.
        _outline.ScrollRowToVisible(row);
        if (_outline.GetView(0, row, makeIfNecessary: true) is not Cell cell)
            return;

        // Only once it has started. Set and then left, nothing would ever clear it, and every
        // render after it would be held back for good.
        var started = cell.BeginRename(text =>
        {
            _renaming = null;
            _edits.Rename(node, text);
            View.Window?.MakeFirstResponder(_outline);

            if (_heldBack is { } held)
            {
                _heldBack = null;
                Render(held.Nodes, held.Key);
            }
        });

        if (started)
            _renaming = node.Key;
    }

    /// <summary>
    /// Where a row let go between two others goes, among the rows of its own kind: before the first
    /// of them below the gap, or after the last of them when there's none below.
    /// </summary>
    /// <remarks>
    /// Its own kind only, because a project's sections and its sub-projects share one level, the
    /// sections first. Taken from the gap alone, a section let go after the last section went
    /// beside the first sub-project, and was turned away for being the wrong kind.
    /// </remarks>
    /// <param name="siblings">The rows at the level it's let go at, in order</param>
    /// <param name="index">The gap, as AppKit counts them: 0 before the first row</param>
    /// <param name="kind">The kind of row being dragged</param>
    /// <returns>The row it goes beside and whether after it, or null when there's none of its kind there</returns>
    public static (SidebarNode Beside, bool After)? PlaceAt(IReadOnlyList<SidebarNode> siblings, int index, SidebarKind kind)
    {
        if (index < 0)
            return null;

        var above = siblings.Take(index).Count(n => n.Kind == kind);
        var own = siblings.Where(n => n.Kind == kind).ToList();

        if (own.Count == 0)
            return null;

        return above < own.Count ? (own[above], false) : (own[^1], true);
    }

    private static Item? Find(IEnumerable<Item> items, string key)
    {
        foreach (var item in items)
        {
            if (item.Node.Key == key)
                return item;

            if (Find(item.Children, key) is { } found)
                return found;
        }

        return null;
    }

    /// <summary>The symbol for a row, and the colour it takes when it has one of its own.</summary>
    private static (string Symbol, NSColor? Tint) Look(SidebarNode node) => node.Kind switch
    {
        SidebarKind.SmartView => (node.View switch
        {
            SmartView.Today => "calendar",
            SmartView.Upcoming => "calendar.badge.clock",
            _ => "tray",
        }, null),
        SidebarKind.Project => ("circle.fill", Tint(node)),
        SidebarKind.Section => ("rectangle.split.3x1", NSColor.SecondaryLabel),
        SidebarKind.Label => ("tag", Tint(node)),
        SidebarKind.Folder => ("folder", NSColor.SecondaryLabel),
        _ => ("line.3.horizontal.decrease.circle", Tint(node)),
    };

    private static NSColor? Tint(SidebarNode node) => node.Colour is { } colour ? Palette.Of(colour) : null;

    /// <summary>One row, wrapped as the object AppKit's outline asks for.</summary>
    private sealed class Item(SidebarNode node) : NSObject
    {
        public SidebarNode Node { get; } = node;

        public List<Item> Children { get; } = [];
    }

    private sealed class Source(SidebarController owner) : NSOutlineViewDataSource
    {
        /// <summary>AppKit's NSOutlineViewDropOnItemIndex, which says on the row and not between two.</summary>
        private const int DropOnItem = -1;

        public override nint GetChildrenCount(NSOutlineView outlineView, NSObject? item)
            => item is Item parent ? parent.Children.Count : owner._roots.Count;

        public override NSObject GetChild(NSOutlineView outlineView, nint childIndex, NSObject? item)
            => item is Item parent ? parent.Children[(int)childIndex] : owner._roots[(int)childIndex];

        public override bool ItemExpandable(NSOutlineView outlineView, NSObject item)
            => ((Item)item).Children.Count > 0;

        /// <summary>
        /// A project or section can be picked up from its own place to reorder it. Not its copy
        /// under Favourites, nor the Inbox, nor anything else.
        /// </summary>
        public override INSPasteboardWriting PasteboardWriterForItem(NSOutlineView outlineView, NSObject item)
        {
            if (owner._renaming is not null || item is not Item { Node: var node } || !owner._edits.CanDrag(node))
                return null!;

            var written = new NSPasteboardItem();
            written.SetStringForType(node.Key, RowDragType);
            return written;
        }

        /// <summary>
        /// A task dragged out of the list can be let go on a project or section to move it there,
        /// always on the row itself, since the gaps between rows mean nothing to a task. A project
        /// or section dragged in the sidebar goes in a gap between two of its own kind.
        /// </summary>
        public override NSDragOperation ValidateDrop(NSOutlineView outlineView, INSDraggingInfo info, NSObject? item, nint index)
        {
            if (DraggedRow(info) is { } dragged)
                return Placing(dragged, item, index) is { } place && owner._edits.CanDrop(dragged, place.Beside, place.After)
                    ? NSDragOperation.Move
                    : NSDragOperation.None;

            if (Under(outlineView, info) is not { } row
                || TaskListController.DraggedTask(info) is not { } id
                || !owner._commands.CanDropTaskOn(id, row.Node))
            {
                return NSDragOperation.None;
            }

            outlineView.SetDropItem(row, DropOnItem);
            return NSDragOperation.Move;
        }

        public override bool AcceptDrop(NSOutlineView outlineView, INSDraggingInfo info, NSObject? item, nint index)
        {
            if (DraggedRow(info) is { } dragged)
                return Placing(dragged, item, index) is { } place && owner._edits.Drop(dragged, place.Beside, place.After);

            return item is Item row && TaskListController.DraggedTask(info) is { } id && owner._commands.DropTaskOn(id, row.Node);
        }

        /// <summary>The sidebar row being dragged, found again by its key, or null for anything else.</summary>
        private SidebarNode? DraggedRow(INSDraggingInfo info)
            => info.DraggingPasteboard.GetStringForType(RowDragType) is { } key
                ? owner._shown.FirstOrDefault(n => n.Key == key)
                : null;

        /// <summary>Where AppKit's proposed gap would put a dragged row, or null for a drop on a row.</summary>
        private (SidebarNode Beside, bool After)? Placing(SidebarNode dragged, NSObject? item, nint index)
        {
            if (index == DropOnItem)
                return null;

            var siblings = (item is Item parent ? parent.Children : owner._roots).Select(i => i.Node).ToList();

            // Let go in its own gap, it'd go nowhere. Measured past itself, the row either side is
            // where it'd land, which the presenter turns away as no move.
            return PlaceAt(siblings, (int)index, dragged.Kind) is { } place && place.Beside.Key != dragged.Key ? place : null;
        }

        private static Item? Under(NSOutlineView outlineView, INSDraggingInfo info)
        {
            var row = outlineView.GetRow(outlineView.ConvertPointFromView(info.DraggingLocation, null));
            return row >= 0 ? outlineView.ItemAtRow(row) as Item : null;
        }
    }

    private sealed class Delegate(SidebarController owner) : NSOutlineViewDelegate
    {
        private const string RowId = "Row";
        private const string HeadingId = "Heading";

        public override bool IsGroupItem(NSOutlineView outlineView, NSObject item)
            => ((Item)item).Node.Kind == SidebarKind.Header;

        public override bool ShouldSelectItem(NSOutlineView outlineView, NSObject item)
            => ((Item)item).Node.Opens;

        public override NSView GetView(NSOutlineView outlineView, NSTableColumn? tableColumn, NSObject item)
        {
            var node = ((Item)item).Node;

            if (node.Kind == SidebarKind.Header)
            {
                var heading = outlineView.MakeView(HeadingId, owner) as NSTableCellView ?? Cell.Heading(HeadingId);
                heading.TextField!.StringValue = node.Label;
                return heading;
            }

            var cell = outlineView.MakeView(RowId, owner) as Cell ?? new Cell(RowId);
            cell.Show(node);
            return cell;
        }

        public override void SelectionDidChange(NSNotification notification)
        {
            if (owner._rendering || owner._outline.ItemAtRow(owner._outline.SelectedRow) is not Item item)
                return;

            owner._select(item.Node.Key);
        }

        public override void ItemDidCollapse(NSNotification notification) => Track(notification, collapsed: true);

        public override void ItemDidExpand(NSNotification notification) => Track(notification, collapsed: false);

        private void Track(NSNotification notification, bool collapsed)
        {
            if (owner._rendering || notification.UserInfo?["NSObject"] is not Item item)
                return;

            if (collapsed)
                owner._collapsed.Add(item.Node.Key);
            else
                owner._collapsed.Remove(item.Node.Key);
        }
    }

    /// <summary>A row: its symbol, its name and, on the right, how many tasks it holds.</summary>
    private sealed class Cell : NSTableCellView
    {
        private readonly NSTextField _count;
        private Action<string?>? _renamed;

        public Cell(string identifier)
        {
            Identifier = identifier;

            var image = new NSImageView { TranslatesAutoresizingMaskIntoConstraints = false };
            var name = Label();
            name.LineBreakMode = NSLineBreakMode.TruncatingTail;
            name.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);

            _count = Label();
            _count.TextColor = NSColor.SecondaryLabel;
            _count.Alignment = NSTextAlignment.Right;
            _count.SetContentHuggingPriorityForOrientation(750, NSLayoutConstraintOrientation.Horizontal);

            AddSubview(image);
            AddSubview(name);
            AddSubview(_count);
            ImageView = image;
            TextField = name;

            NSLayoutConstraint.ActivateConstraints(
            [
                image.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 2),
                image.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                image.WidthAnchor.ConstraintEqualTo(18),
                name.LeadingAnchor.ConstraintEqualTo(image.TrailingAnchor, 6),
                name.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _count.LeadingAnchor.ConstraintGreaterThanOrEqualTo(name.TrailingAnchor, 6),
                _count.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -4),
                _count.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            ]);
        }

        public static NSTableCellView Heading(string identifier)
        {
            var cell = new NSTableCellView { Identifier = identifier };
            var text = Label();
            cell.AddSubview(text);
            cell.TextField = text;

            NSLayoutConstraint.ActivateConstraints(
            [
                text.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 2),
                text.TrailingAnchor.ConstraintLessThanOrEqualTo(cell.TrailingAnchor, -2),
                text.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            ]);
            return cell;
        }

        public void Show(SidebarNode node)
        {
            var (symbol, tint) = Look(node);
            ImageView!.Image = NSImage.GetSystemSymbol(symbol, null);
            ImageView.ContentTintColor = tint;
            TextField!.StringValue = node.Label;
            _count.StringValue = node.Count > 0 ? node.Count.ToString(CultureInfo.CurrentCulture) : string.Empty;
        }

        /// <summary>Turns the name into a box to type a new one in, and says how the typing ended.</summary>
        /// <param name="renamed">Told what was typed, or null when it was given up</param>
        /// <returns>False when the row isn't in a window to type in, so nothing will be told</returns>
        public bool BeginRename(Action<string?> renamed)
        {
            if (Window is null || TextField is not { } name)
                return false;

            _renamed = renamed;
            name.Editable = true;
            name.Selectable = true;
            name.Delegate = new Renaming(this);
            Window.MakeFirstResponder(name);
            name.CurrentEditor?.SelectAll(this);
            return true;
        }

        /// <summary>Puts the name back to a label and says how the editing ended.</summary>
        private void EndRename(string? text)
        {
            if (_renamed is not { } renamed || TextField is not { } name)
                return;

            // Let go before anything else, so ending the editing below doesn't come back round here.
            _renamed = null;
            name.Delegate = null!;
            name.AbortEditing();
            name.Editable = false;
            name.Selectable = false;

            renamed(text);
        }

        /// <summary>
        /// The name's field while it's being renamed: Return keeps the new name, Esc keeps the old
        /// one, and clicking away keeps the new one, as Finder does.
        /// </summary>
        private sealed class Renaming(Cell cell) : NSTextFieldDelegate
        {
            private readonly string _was = cell.TextField?.StringValue ?? string.Empty;

            public override bool DoCommandBySelector(NSControl control, NSTextView textView, Selector commandSelector)
            {
                switch (commandSelector.Name)
                {
                    case "cancelOperation:":
                        cell.TextField!.StringValue = _was;
                        cell.EndRename(null);
                        return true;

                    case "insertNewline:":
                        cell.EndRename(textView.Value);
                        return true;

                    default:
                        return false;
                }
            }

            public override void EditingEnded(NSNotification notification) => cell.EndRename(cell.TextField?.StringValue);
        }

        private static NSTextField Label()
        {
            var label = NSTextField.CreateLabel(string.Empty);
            label.TranslatesAutoresizingMaskIntoConstraints = false;
            return label;
        }
    }

    /// <summary>
    /// The sidebar's own keys, and a right-click that shows the menu only over a row.
    /// </summary>
    /// <remarks>
    /// Return renames and Delete deletes, as they do in Finder's list and in the task list beside
    /// this, and only with no modifier: ⌘⌫ is still the Task menu's. A delete is asked about first.
    /// </remarks>
    private sealed class SidebarOutline(SidebarController owner) : NSOutlineView
    {
        private const string Return = "\r";
        private const string Enter = "\u0003";
        private const string Backspace = "\u007f";
        private const string ForwardDelete = "\uF728";

        public override void KeyDown(NSEvent theEvent)
        {
            var plain = (theEvent.ModifierFlags & (NSEventModifierMask.CommandKeyMask
                | NSEventModifierMask.ControlKeyMask | NSEventModifierMask.AlternateKeyMask
                | NSEventModifierMask.ShiftKeyMask)) == 0;

            var command = plain && owner.SelectedNode is not null
                ? theEvent.CharactersIgnoringModifiers switch
                {
                    Return or Enter => AppCommand.RenameSelection,
                    Backspace or ForwardDelete => AppCommand.DeleteSelection,
                    _ => (AppCommand?)null,
                }
                : null;

            // A key that can't do anything over this row goes on as it would have, which beeps,
            // rather than being swallowed with nothing to say why. One the project won't have is
            // run all the same, since that says why.
            if (command is { } run
                && (owner._edits.State(run, owner.SelectedNode).Enabled || owner._edits.Refusal(run, owner.SelectedNode) is not null))
            {
                owner._edits.Run(run, owner.SelectedNode);
            }
            else
            {
                base.KeyDown(theEvent);
            }
        }

        /// <summary>
        /// A row's menu over a row, and the sidebar's own below the last one. There's none over a
        /// heading, which there's nothing to do to. The row isn't selected, as Finder's sidebar
        /// doesn't select one: AppKit rings it instead, and the menu acts on the ringed row.
        /// </summary>
        public override NSMenu? MenuForEvent(NSEvent theEvent)
        {
            var row = GetRow(ConvertPointFromView(theEvent.LocationInWindow, null));
            if (row < 0) return owner._spaceMenu;

            if (ItemAtRow(row) is not Item { Node.Kind: not SidebarKind.Header } item)
            {
                return null;
            }

            owner._menuRow = item.Node;
            return base.MenuForEvent(theEvent);
        }

        /// <summary>
        /// Lets go of the row the menu was opened over once it's done with, a turn of the run loop
        /// after it closes: AppKit sends the chosen item's action after the menu has closed.
        /// </summary>
        public override void DidCloseMenu(NSMenu menu, NSEvent? theEvent)
        {
            base.DidCloseMenu(menu, theEvent);
            BeginInvokeOnMainThread(() => owner._menuRow = null);
        }
    }
}
