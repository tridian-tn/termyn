using System.Globalization;
using System.Runtime.ExceptionServices;
using CoreGraphics;
using ObjCRuntime;
using Termyn.Core.Api;
using Termyn.Core.Attachments;
using Termyn.Core.Model;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The comments on the selected task or project: the conversation above, a box to add to it below,
/// and the files that hang off them.
/// </summary>
/// <remarks>
/// The Windows pane's decisions (<c>docs/comments-pane.md</c>), in AppKit's terms. A list rather than
/// one rendered document, because a comment is a thing you act on and acting on one means saying
/// which. Editing happens in the box that posts: Return or a double-click loads a comment into it,
/// ⌘↩ saves, Esc leaves it as it was. Deleting asks first, since Todoist has no undelete.
///
/// A file is the one thing here that needs the network. Its name and size are always there, offline
/// included; opening it, saving a copy, or attaching one says what it's doing on the line under the
/// box, Esc stops it, and only one goes at a time, since one line can't say which of two failed.
/// </remarks>
internal sealed class CommentsPane : NSViewController
{
    /// <summary>How tall the box is: three lines, as on Windows, with room for its margins.</summary>
    private const float ComposeHeight = 64;

    private readonly MainPresenter _presenter;
    private readonly Func<Action, bool> _guarded;

    private readonly NSTextField _heading = NSTextField.CreateLabel(string.Empty);
    private readonly CommentTable _table;
    private readonly NSScrollView _tableScroll = new();
    private readonly NSTextField _empty = NSTextField.CreateWrappingLabel(string.Empty);
    private readonly ComposeView _compose;
    private readonly NSScrollView _composeScroll = new();
    private readonly NSTextField _hint = NSTextField.CreateLabel(string.Empty);
    private readonly NSButton _attach;
    private readonly NSStackView _composeArea = new();
    private readonly NSUndoManager _undo = new();
    private readonly NSMenu _rowMenu = new() { AutoEnablesItems = false };
    private readonly NSMenuItem _openItem;
    private readonly NSMenuItem _saveItem;
    private readonly NSMenuItem _detachItem;
    private readonly NSMenuItem _editItem;
    private readonly NSMenuItem _deleteItem;

    private IReadOnlyList<CommentRow> _comments = [];

    /// <summary>The task or project the pane is on, or null when it's on neither.</summary>
    private string? _owner;

    /// <summary>The one the list was last filled for, so moving to another starts at its end.</summary>
    private string? _filledFor;

    private bool _showing;
    private bool _canComment;

    /// <summary>The comment being rewritten, or null when the box would post a new one.</summary>
    private string? _editing;

    /// <summary>What to say while a file is moving, or null when none is.</summary>
    private string? _progress;

    /// <summary>The transfer running, so a second can't start and this one can be called off.</summary>
    private CancellationTokenSource? _transfer;

    /// <summary>
    /// Set while a file goes up. The box is held as it is meanwhile: the upload has taken its words,
    /// so anything typed after would be cleared when it lands, and ⌘↩ would post them twice.
    /// </summary>
    private bool _uploading;

    /// <summary>
    /// Set while a file is being taken off a comment. Not a transfer Esc can stop, since the comment
    /// has already changed by then, but one at a time all the same, and stopped with the window.
    /// </summary>
    private CancellationTokenSource? _removal;

    /// <summary>What the pane has going: a file moving or being taken off, for the window to wait on as it goes.</summary>
    private Task _work = Task.CompletedTask;

    /// <summary>
    /// Set once the window's stopped. Anything still coming back after that is for a session that's
    /// been let go of, and says nothing and changes nothing here.
    /// </summary>
    private bool _stopped;

    /// <summary>
    /// New comments typed and not sent, kept for the task or project they were typed on while the
    /// pane is on another, so moving down the list doesn't take one along to post somewhere else.
    /// </summary>
    private readonly Dictionary<string, string> _drafts = [];

    /// <param name="presenter">Whose comments they are</param>
    /// <param name="guarded">Runs a write, saying in the window if it fails</param>
    public CommentsPane(MainPresenter presenter, Func<Action, bool> guarded)
    {
        _presenter = presenter;
        _guarded = guarded;
        _table = new CommentTable(this);
        _compose = new ComposeView(this);
        _attach = NSButton.CreateButton(Strings.CommentsAttach, Attach);

        _openItem = new NSMenuItem(Strings.CommentsOpenAttachment, (_, _) => ForSelected(OpenAttachment));
        _saveItem = new NSMenuItem(Strings.CommentsSaveAttachment, (_, _) => ForSelected(SaveAttachment));
        _detachItem = new NSMenuItem(Strings.CommentsRemoveAttachment, (_, _) => ForSelected(Detach));
        _editItem = new NSMenuItem(Strings.CommentsEdit, (_, _) => BeginEdit());
        _deleteItem = new NSMenuItem(Strings.CommentsDelete, (_, _) => ForSelected(Delete));
    }

    // ---- What the window gives it --------------------------------------------------------------

    /// <summary>Asks whether to go ahead with something that can't be taken back. Set by the window, which asks in a sheet.</summary>
    public Action<SidebarCommands.Question, Action>? Confirm { get; set; }

    /// <summary>Says something that needs saying in a box: a file that couldn't be had, or sent. Set by the window.</summary>
    public Action<string, string>? Tell { get; set; }

    /// <summary>Says something in passing, in the window's subtitle. Set by the window.</summary>
    public Action<string>? Say { get; set; }

    /// <summary>Asks for a file to attach, and hands on the one picked. Set by the window, which asks in a sheet.</summary>
    public Action<Action<string>>? PickFile { get; set; }

    /// <summary>The folder a saved copy goes in. The user's Downloads unless a test says otherwise.</summary>
    public Func<string> DownloadsFolder { get; set; } = () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Whether Finder is to show a saved copy, read when each one lands so a change holds at once.</summary>
    public Func<bool> ShowAfterDownloading { get; set; } = () => true;

    /// <summary>Hands a file to the app that opens it, answering whether one would. The system's own unless a test says otherwise.</summary>
    public Func<string, bool> OpenFile { get; set; } = path => NSWorkspace.SharedWorkspace.OpenUrl(NSUrl.FromFilename(path));

    /// <summary>Has Finder show a file, selected. The system's own unless a test says otherwise.</summary>
    public Action<string> ShowInFinder { get; set; } = path => NSWorkspace.SharedWorkspace.ActivateFileViewer([NSUrl.FromFilename(path)]);

    // ---- For a test ----------------------------------------------------------------------------

    /// <summary>The comments the list holds, oldest first.</summary>
    internal IReadOnlyList<CommentRow> Comments => _comments;

    /// <summary>The comment the list is on, or null when it's on none.</summary>
    internal string? SelectedId => SelectedRow?.Id;

    /// <summary>What the pane says in place of comments, or empty when it has some.</summary>
    internal string Placeholder => _empty.Hidden ? string.Empty : _empty.StringValue;

    /// <summary>What the line under the box says.</summary>
    internal string Hint => _hint.StringValue;

    /// <summary>What the pane's heading says it's about.</summary>
    internal string Heading => _heading.StringValue;

    /// <summary>Whether there's a box to write in.</summary>
    internal bool CanComment => _canComment;

    /// <summary>Whether a file can be attached now.</summary>
    internal bool CanAttach => _attach.Enabled;

    /// <summary>The comment being rewritten, or null.</summary>
    internal string? Editing => _editing;

    /// <summary>What's in the box.</summary>
    internal string Draft => _compose.Value.Trim();

    /// <summary>The box's text view, for a test that types into it.</summary>
    internal NSTextView Box => _compose;

    /// <summary>The list, for a test that presses keys in it.</summary>
    internal NSTableView List => _table;

    /// <summary>Whether a file is on its way, or being taken off.</summary>
    internal bool Transferring => _transfer is not null || _removal is not null;

    /// <summary>Whether the box takes typing.</summary>
    internal bool BoxEditable => _compose.Editable;

    /// <summary>Whether a file is moving or being removed, which is one at a time.</summary>
    private bool Busy => _stopped || _transfer is not null || _removal is not null;

    /// <summary>Selects a comment, as a click would.</summary>
    internal void Select(string id)
    {
        var index = IndexOf(id);
        if (index >= 0)
            _table.SelectRow(index, byExtendingSelection: false);
    }

    /// <summary>Types into the box and presses ⌘↩.</summary>
    internal void Send(string text)
    {
        _compose.Value = text;
        Commit();
    }

    /// <summary>The row menu as it would open over the selected comment, or null where it wouldn't open at all.</summary>
    internal NSMenu? OpenRowMenu() => SelectedRow is null ? null : UpdateRowMenu();

    // ---- Building ------------------------------------------------------------------------------

    public override void LoadView()
    {
        _heading.Font = NSFont.BoldSystemFontOfSize(NSFont.SystemFontSize)!;
        _heading.LineBreakMode = NSLineBreakMode.TruncatingTail;
        _heading.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);

        var column = new NSTableColumn("Comment") { ResizingMask = NSTableColumnResizing.Autoresizing };
        _table.AddColumn(column);
        _table.HeaderView = null;
        _table.Style = NSTableViewStyle.Inset;
        _table.UsesAutomaticRowHeights = true;
        _table.ColumnAutoresizingStyle = NSTableViewColumnAutoresizingStyle.FirstColumnOnly;
        _table.DataSource = new Source(this);
        _table.Delegate = new Delegate(this);
        _table.Target = this;
        _table.DoubleAction = new Selector("commentDoubleClicked:");

        _rowMenu.AddItem(_openItem);
        _rowMenu.AddItem(_saveItem);
        _rowMenu.AddItem(_detachItem);
        _rowMenu.AddItem(NSMenuItem.SeparatorItem);
        _rowMenu.AddItem(_editItem);
        _rowMenu.AddItem(_deleteItem);
        _table.Menu = _rowMenu;

        _tableScroll.DocumentView = _table;
        _tableScroll.HasVerticalScroller = true;
        _tableScroll.AutohidesScrollers = true;
        _tableScroll.DrawsBackground = false;

        _empty.TextColor = NSColor.SecondaryLabel;
        _empty.Alignment = NSTextAlignment.Center;

        _compose.TextContainerInset = new CGSize(4, 4);
        _compose.VerticallyResizable = true;
        _compose.HorizontallyResizable = false;
        _compose.AutoresizingMask = NSViewResizingMask.WidthSizable;
        _compose.TextContainer!.WidthTracksTextView = true;
        _compose.RichText = false;
        _compose.AllowsUndo = true;
        _compose.Font = NSFont.SystemFontOfSize(NSFont.SystemFontSize)!;

        // What's written is the comment as the account stores it, so nothing the Mac would put in
        // its place, as in the description.
        _compose.AutomaticQuoteSubstitutionEnabled = false;
        _compose.AutomaticDashSubstitutionEnabled = false;
        _compose.AutomaticTextReplacementEnabled = false;
        _compose.Delegate = new Typing(this);

        _composeScroll.DocumentView = _compose;
        _composeScroll.HasVerticalScroller = true;
        _composeScroll.AutohidesScrollers = true;
        _composeScroll.BorderType = NSBorderType.BezelBorder;

        _hint.TextColor = NSColor.SecondaryLabel;
        _hint.Font = NSFont.SystemFontOfSize(NSFont.SmallSystemFontSize)!;
        _hint.LineBreakMode = NSLineBreakMode.TruncatingMiddle;
        _hint.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);

        _attach.ControlSize = NSControlSize.Small;
        _attach.Font = NSFont.SystemFontOfSize(NSFont.SmallSystemFontSize)!;

        var under = NSStackView.FromViews([_hint, _attach]);
        under.Spacing = 8;

        _composeArea.Orientation = NSUserInterfaceLayoutOrientation.Vertical;
        _composeArea.Alignment = NSLayoutAttribute.Leading;
        _composeArea.Spacing = 4;
        _composeArea.AddArrangedSubview(_composeScroll);
        _composeArea.AddArrangedSubview(under);

        var view = new NSView();
        foreach (var part in new NSView[] { _heading, _tableScroll, _empty, _composeArea })
        {
            part.TranslatesAutoresizingMaskIntoConstraints = false;
            view.AddSubview(part);
        }

        // The table runs down to the box, or to the bottom when there's no box to write in. The
        // box going is a constraint swapped rather than a view hidden in a stack, so the list
        // keeps the room the box gave up.
        _toBox = _tableScroll.BottomAnchor.ConstraintEqualTo(_composeArea.TopAnchor, -6);
        _toBottom = _tableScroll.BottomAnchor.ConstraintEqualTo(view.BottomAnchor);

        NSLayoutConstraint.ActivateConstraints(
        [
            _heading.TopAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.TopAnchor, 10),
            _heading.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor, 14),
            _heading.TrailingAnchor.ConstraintLessThanOrEqualTo(view.TrailingAnchor, -10),
            _heading.HeightAnchor.ConstraintGreaterThanOrEqualTo(22),
            _tableScroll.TopAnchor.ConstraintEqualTo(_heading.BottomAnchor, 8),
            _tableScroll.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor),
            _tableScroll.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor),
            _empty.CenterYAnchor.ConstraintEqualTo(_tableScroll.CenterYAnchor),
            _empty.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor, 20),
            _empty.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor, -20),
            _composeArea.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor, 12),
            _composeArea.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor, -12),
            _composeArea.BottomAnchor.ConstraintEqualTo(view.BottomAnchor, -10),
            _composeScroll.WidthAnchor.ConstraintEqualTo(_composeArea.WidthAnchor),
            _composeScroll.HeightAnchor.ConstraintEqualTo(ComposeHeight),
            under.WidthAnchor.ConstraintEqualTo(_composeArea.WidthAnchor),
            view.WidthAnchor.ConstraintGreaterThanOrEqualTo(240),
        ]);

        View = view;
        SetCanComment(false);
        SetHint();
        RenderEmpty();
    }

    private NSLayoutConstraint _toBox = null!;
    private NSLayoutConstraint _toBottom = null!;

    // ---- Following the selection ---------------------------------------------------------------

    /// <summary>
    /// Whether the comments are the half of the inspector in front. Filled when they come forward,
    /// and only then on each render: a sync republishes every forty-five seconds, and comments
    /// nobody's looking at needn't be read in for it.
    /// </summary>
    public bool Showing
    {
        get => _showing;
        set
        {
            _showing = value;
            if (value)
                Refill();
        }
    }

    /// <summary>
    /// Puts the pane on whatever the selection is about. Called on every render, which is why it
    /// keeps the place in the conversation unless the subject has changed.
    /// </summary>
    /// <param name="subject">What the inspector is about, from <see cref="PanelSubject.Of"/></param>
    public void Show(PanelSubject subject)
    {
        _ = View;
        _heading.StringValue = subject.About;
        _owner = subject.Id;

        if (_showing)
            Refill();
    }

    /// <summary>Reads the comments in again for whatever the pane is on.</summary>
    private void Refill()
    {
        _ = View;

        // The same task under the name the server has just given it is the same task.
        var moved = _owner != _filledFor
            && !(_filledFor is { } was && _owner is not null && _presenter.CurrentIdOf(was) == _owner);

        if (moved)
            SwapDraft(_filledFor, _owner);

        _filledFor = _owner;

        // A project is always something the account holds; a task may not be, once it's been
        // pulled out of the archive, and a comment on one of those would be declined, not queued.
        SetCanComment(_owner is not null && _presenter.CanCommentOn(_owner));
        Fill(_presenter.CommentsOn(_owner), moved);
    }

    /// <summary>
    /// Puts away what's in the box for the subject being left, and brings back what was typed for the
    /// one arriving. An edit belongs to its comment, not to where the pane is, so it's given up.
    /// </summary>
    private void SwapDraft(string? from, string? to)
    {
        if (_editing is not null)
        {
            _editing = null;
        }
        else if (from is not null)
        {
            var text = _compose.Value;
            if (text.Trim().Length > 0)
                _drafts[from] = text;
            else
                _drafts.Remove(from);
        }

        _compose.Value = to is not null && TakeDraft(to) is { } held ? held : string.Empty;
        _compose.SelectedRange = new NSRange(_compose.Value.Length, 0);
        _undo.RemoveAllActions();
        SetHint();
    }

    /// <summary>The draft kept for a subject, letting go of it, under whatever id it had when it was put away.</summary>
    private string? TakeDraft(string owner)
    {
        foreach (var (key, text) in _drafts)
        {
            if (key == owner || _presenter.CurrentIdOf(key) == owner)
            {
                _drafts.Remove(key);
                return text;
            }
        }

        return null;
    }

    /// <summary>
    /// Puts the comments in the list, keeping the selection where it still exists.
    /// </summary>
    /// <remarks>
    /// A list sitting on the newest comment follows the conversation on; one the user has gone back
    /// up stays where they put it, since a sync republishes this all the time. Both halves have to
    /// agree before it follows: the selection can be on the newest while the view has been scrolled
    /// away from it, and following then would leave ⌫ aimed at a comment nobody can see.
    /// </remarks>
    /// <param name="comments">The comments, oldest first</param>
    /// <param name="moved">True for another task or project, which starts at its newest comment</param>
    private void Fill(IReadOnlyList<CommentRow> comments, bool moved)
    {
        var selected = SelectedId;
        var onNewest = moved || selected is null || (_comments.Count > 0 && _comments[^1].Id == selected);
        var atEnd = moved || (ShowingTheEnd() ?? onNewest);
        var place = _tableScroll.ContentView.Bounds.Location;

        _comments = comments;
        _table.ReloadData();

        var index = (onNewest && atEnd) || selected is null ? -1 : IndexOf(selected);
        var row = index >= 0 ? index : comments.Count - 1;

        if (row >= 0)
            _table.SelectRow(row, byExtendingSelection: false);
        else
            _table.DeselectAll(this);

        // Selecting scrolls to what was selected, so the view is put back afterwards, unless it was
        // at the end, where it stays at the end, which is now one comment further down.
        if (atEnd && comments.Count > 0)
            _table.ScrollRowToVisible(comments.Count - 1);
        else
        {
            _tableScroll.ContentView.ScrollToPoint(place);
            _tableScroll.ReflectScrolledClipView(_tableScroll.ContentView);
        }

        // The one being rewritten has gone, deleted here or on the web while it was open. The box
        // would otherwise still be aimed at it, and save an edit to nothing.
        if (_editing is not null && IndexOf(_editing) < 0)
            ClearDraft();

        RenderEmpty();
    }

    /// <summary>
    /// Whether the newest comment is in view. Asked of the view rather than the selection, which is
    /// the only way to tell the user has scrolled back up: scrolling moves the view and leaves the
    /// selection where it was.
    /// </summary>
    /// <returns>
    /// Null for a list with nothing in view, not laid out yet, which can't say. The selection
    /// answers then: following the conversation from an older comment would leave it out of sight
    /// with ⌫ still aimed at it.
    /// </returns>
    private bool? ShowingTheEnd()
    {
        if (_comments.Count == 0)
            return true;

        var visible = _table.VisibleRect();
        if (visible.Height <= 0)
            return null;

        var last = _table.RectForRow(_comments.Count - 1);
        return last.GetMinY() < visible.GetMaxY();
    }

    private void RenderEmpty()
    {
        _empty.StringValue = _owner is null
            ? Strings.CommentsNothingSelected
            : _canComment
                ? Strings.CommentsNone
                : Strings.CommentsReadOnly;

        _empty.Hidden = _comments.Count > 0;
    }

    /// <summary>
    /// Shows the box, or takes it away. Without one the conversation stays readable, rather than
    /// offering a box whose typing would be declined.
    /// </summary>
    private void SetCanComment(bool can)
    {
        if (_canComment == can && _composeArea.Hidden == !can)
            return;

        _canComment = can;
        _composeArea.Hidden = !can;
        _toBox.Active = can;
        _toBottom.Active = !can;
        _attach.Enabled = can && !Busy;

        // Left aimed at a comment that can't be changed now.
        if (!can && _editing is not null)
            ClearDraft();

        // The keyboard in a box that's gone would type into nothing.
        if (!can && View.Window?.FirstResponder == _compose)
            View.Window.MakeFirstResponder(_table);
    }

    /// <summary>Where the keyboard goes when the comments come forward: the box, or the list when there's none.</summary>
    public NSView FocusView => _canComment ? _compose : _table;

    private CommentRow? SelectedRow
        => _table.SelectedRow >= 0 && _table.SelectedRow < _comments.Count ? _comments[(int)_table.SelectedRow] : null;

    private int IndexOf(string id)
    {
        for (var i = 0; i < _comments.Count; i++)
            if (_comments[i].Id == id)
                return i;

        return -1;
    }

    private void ForSelected(Action<string> act)
    {
        if (SelectedId is { } id)
            act(id);
    }

    // ---- Writing -------------------------------------------------------------------------------

    private void SetHint()
    {
        // A transfer owns the line: it's the one thing here the user is waiting on.
        _hint.StringValue = _progress ?? (_editing is null ? Strings.CommentsPostHint : Strings.CommentsEditHint);
    }

    /// <summary>
    /// What to say while a file moves, or null when none is. Attaching is off meanwhile, since two at
    /// once on one line would leave no telling which had failed.
    /// </summary>
    private string? Progress
    {
        set
        {
            _progress = value;
            _attach.Enabled = value is null && _canComment && !Busy;
            SetHint();
        }
    }

    /// <summary>Loads the selected comment into the box, which then saves rather than posts.</summary>
    internal void BeginEdit()
    {
        if (!_canComment || _uploading || SelectedRow is not { } row)
            return;

        _editing = row.Id;
        _compose.Value = row.Content;
        _undo.RemoveAllActions();
        _compose.SelectedRange = new NSRange(row.Content.Length, 0);
        SetHint();
        View.Window?.MakeFirstResponder(_compose);
    }

    /// <summary>Empties the box, once what was in it has gone, or the edit it held is given up.</summary>
    private void ClearDraft()
    {
        _editing = null;
        _compose.Value = string.Empty;
        _undo.RemoveAllActions();
        SetHint();
    }

    /// <summary>
    /// Sends what's in the box: as an edit when one is open, otherwise as a new comment.
    /// </summary>
    /// <remarks>
    /// Emptied only once it's gone. Emptied first, a comment that couldn't be posted would take the
    /// typing with it; kept, the box is still aimed where it was, so pressing ⌘↩ again tries the
    /// same thing again rather than posting it twice.
    /// </remarks>
    private void Commit()
    {
        var text = _compose.Value.Trim();
        if (text.Length == 0 || !_canComment || _uploading)
            return;

        var editing = _editing;
        var owner = _owner;
        var went = false;

        var ran = _guarded(() => went = editing is null
            ? _presenter.AddComment(owner, text)
            : _presenter.EditComment(editing, text));

        // Turned down without an exception: what it was on has gone from the account.
        if (ran && !went)
            Say?.Invoke(Strings.CommentNotSent);

        if (!went)
            return;

        // The edit being sent can have been given up meanwhile, its comment gone from the list the
        // send republished; the box has nothing left to hold then either.
        if (_editing == editing)
            ClearDraft();

        Refill();
    }

    /// <summary>Stops a transfer. False when none is running.</summary>
    private bool StopTransfer()
    {
        if (_transfer is not { } transfer)
            return false;

        transfer.Cancel();
        return true;
    }

    /// <summary>
    /// Esc in the box: stops a transfer, or gives up an edit. Only in the box, where the edit is
    /// being typed: from anywhere else Esc would throw away writing the user can't see go.
    /// </summary>
    private void EscapeInBox()
    {
        if (!StopTransfer() && _editing is not null)
            ClearDraft();
    }

    /// <summary>Esc anywhere else in the pane while a file moves, wherever the keyboard is in it.</summary>
    [Export("cancelOperation:")]
    private void CancelOperation(NSObject? sender) => StopTransfer();

    /// <summary>
    /// Deletes a comment, having asked first.
    /// </summary>
    /// <remarks>
    /// The one delete here that ⌘Z can't answer for: Todoist has no undelete, and the server has it
    /// the moment the change goes. The question says so, since that's what makes it worth stopping for.
    /// </remarks>
    internal void Delete(string id)
    {
        if (!_canComment)
            return;

        Confirm?.Invoke(
            new SidebarCommands.Question(Strings.DeleteCommentTitle, Strings.DeleteCommentDetail, Strings.DeleteCommentGo),
            () =>
            {
                _guarded(() => _presenter.DeleteComment(id));
                Refill();
            });
    }

    [Export("commentDoubleClicked:")]
    private void CommentDoubleClicked(NSObject sender)
    {
        if (_table.ClickedRow >= 0)
            BeginEdit();
    }

    // ---- Files ---------------------------------------------------------------------------------

    /// <summary>
    /// Greys what the selected comment can't do, so nothing on the menu only fails.
    /// </summary>
    /// <remarks>
    /// A file still being processed has no address to fetch it from yet, so it can be neither opened
    /// nor saved. Both are reading, so a comment that can't be written to still offers them.
    /// </remarks>
    private NSMenu UpdateRowMenu()
    {
        var comment = SelectedRow;
        var file = comment?.Attachment;
        var idle = !Busy;

        _openItem.Enabled = file is { Pending: false, CanFetch: true } && idle;
        _saveItem.Enabled = _openItem.Enabled;
        _detachItem.Enabled = file is not null && _canComment && idle;
        _editItem.Enabled = comment is not null && _canComment && !_uploading;
        _deleteItem.Enabled = comment is not null && _canComment;

        _openItem.Hidden = file is null;
        _saveItem.Hidden = file is null;
        _detachItem.Hidden = file is null;
        _rowMenu.ItemAt(3)!.Hidden = file is null;

        return _rowMenu;
    }

    /// <summary>Fetches a comment's file if it isn't here already, and hands it to the app that opens it.</summary>
    internal void OpenAttachment(string id) => Track(OpenAttachmentAsync(id));

    /// <summary>
    /// The same, for a test to wait on.
    /// </summary>
    /// <remarks>
    /// A file of a kind that runs something is asked about first: its name is whatever a
    /// collaborator called it, and opening "invoice.app" runs it. The mark the download carries has
    /// Gatekeeper ask as well, but only about the kinds Gatekeeper knows.
    /// </remarks>
    internal async Task OpenAttachmentAsync(string id)
    {
        if (await FetchAsync(id, _presenter.FetchAttachmentAsync, Strings.FileOpenFailed) is not { } fetched)
            return;

        var (path, file) = fetched;
        var name = DownloadName.Safe(file.FileName);

        if (FileRisk.RunsCode(path))
        {
            Confirm?.Invoke(
                new SidebarCommands.Question(
                    string.Format(CultureInfo.CurrentCulture, Strings.OpenRunnableTitle, name),
                    Strings.OpenRunnableDetail,
                    Strings.OpenRunnableGo),
                () => Open(path, name));
            return;
        }

        Open(path, name);
    }

    private void Open(string path, string name)
    {
        if (!OpenFile(path))
            Say?.Invoke(string.Format(CultureInfo.CurrentCulture, Strings.FileNotOpened, name));
    }

    /// <summary>Saves a copy of a comment's file in Downloads, under the name it has on the account.</summary>
    internal void SaveAttachment(string id) => Track(SaveAttachmentAsync(id));

    /// <summary>
    /// The same, for a test to wait on.
    /// </summary>
    /// <remarks>
    /// Said in passing rather than in a box, since nothing's wrong. The name said is the one the copy
    /// was saved under: a name Downloads already had gets a number, and the original would send the
    /// user looking for the wrong file. Finder is given the same path, so the file it selects is the
    /// copy just made.
    /// </remarks>
    internal async Task SaveAttachmentAsync(string id)
    {
        var folder = DownloadsFolder();

        if (await FetchAsync(id, (file, progress, ct) => _presenter.SaveAttachmentAsync(file, folder, progress, ct), Strings.FileSaveFailed) is not { } fetched)
            return;

        Say?.Invoke(string.Format(CultureInfo.CurrentCulture, Strings.AttachmentSaved, Path.GetFileName(fetched.Path)));

        if (ShowAfterDownloading())
            ShowInFinder(fetched.Path);
    }

    /// <summary>
    /// Gets a comment's file, saying how it's going under the box.
    /// </summary>
    /// <remarks>
    /// The one place in Termyn where the user waits on the network on purpose. Every outcome that
    /// isn't the file arriving is said out loud: not having it offline is the ordinary state of most
    /// files, and a silent nothing would read as the app being broken.
    /// </remarks>
    /// <param name="id">The comment whose file is wanted</param>
    /// <param name="fetch">What getting it means: into the cache to open, or a copy into a folder</param>
    /// <param name="failed">What to say if it goes wrong with nothing more particular to say</param>
    /// <returns>Where the file is and which it is, or null when it isn't anywhere, having said why</returns>
    private async Task<(string Path, FileAttachment File)?> FetchAsync(
        string id,
        Func<FileAttachment, IProgress<long>, CancellationToken, Task<FetchResult>> fetch,
        string failed)
    {
        if (Busy)
            return null;

        if (_presenter.CommentsOn(_owner).FirstOrDefault(c => c.Id == id)?.Attachment is not { } file)
            return null;

        using var transfer = new CancellationTokenSource();
        _transfer = transfer;

        // Shown as it would be saved, so a name can't use invisible characters to pass for another
        // kind of file while it's coming in.
        var name = DownloadName.Safe(file.FileName);
        Progress = string.Format(CultureInfo.CurrentCulture, Strings.DownloadStarting, name);

        try
        {
            var progress = new Progress<long>(read =>
            {
                // A report still on its way when the transfer's over would put the line back.
                if (ReferenceEquals(_transfer, transfer))
                {
                    Progress = file.FileSize > 0
                        ? string.Format(CultureInfo.CurrentCulture, Strings.DownloadPercent, name, read * 100 / file.FileSize)
                        : string.Format(CultureInfo.CurrentCulture, Strings.DownloadKilobytes, name, read / 1024);
                }
            });

            var result = await fetch(file, progress, transfer.Token);

            if (_stopped)
                return null;

            switch (result.Outcome)
            {
                case FetchOutcome.Ready when result.Path is { } path:
                    return (path, file);

                case FetchOutcome.Cancelled:
                    return null;

                default:
                    Tell?.Invoke(result.Message ?? failed, string.Empty);
                    return null;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_stopped)
                Report(ex);

            return null;
        }
        finally
        {
            _transfer = null;
            Progress = null;
        }
    }

    /// <summary>Asks for a file, then puts it on a new comment with what's in the box.</summary>
    internal void Attach()
    {
        if (Busy || _owner is null || !_canComment)
            return;

        PickFile?.Invoke(path => Track(AttachAsync(path)));
    }

    /// <summary>
    /// Uploads a file and posts it on a new comment with what's in the box.
    /// </summary>
    /// <remarks>
    /// Online only, and the refusals come before the transfer rather than after it: a file over what
    /// the plan takes is turned down without sending anything. The box is cleared only once the
    /// comment's landed, so a failed upload, or a task that went while the file was on its way,
    /// leaves what was typed where it was.
    /// </remarks>
    /// <param name="path">The file picked</param>
    internal async Task AttachAsync(string path)
    {
        if (Busy || _owner is not { } owner || !_canComment)
            return;

        var name = Path.GetFileName(path);
        using var transfer = new CancellationTokenSource();

        // Everything inside, the file's size included: nothing awaits this to catch what gets out,
        // and a file can go between being picked and being read.
        try
        {
            var size = new FileInfo(path).Length;

            if (!_presenter.AllowsUploadOf(size))
            {
                Tell?.Invoke(
                    string.Format(CultureInfo.CurrentCulture, Strings.AttachTooBig, name, size / (1024 * 1024), _presenter.UploadLimitMb),
                    string.Empty);
                return;
            }

            _transfer = transfer;
            _uploading = true;
            _compose.Editable = false;
            Progress = string.Format(CultureInfo.CurrentCulture, Strings.Uploading, name);

            var posted = await _presenter.AddCommentWithFileAsync(owner, Draft, path, transfer.Token);

            if (_stopped)
                return;

            if (!posted)
                Tell?.Invoke(string.Format(CultureInfo.CurrentCulture, Strings.AttachOwnerGone, name), string.Empty);
            else if (_filledFor == owner || _presenter.CurrentIdOf(owner) == _filledFor)
                ClearDraft();

            // Moved on while it went up: what was typed with it went with the pane's place, kept
            // for the task it was typed on, and is posted now.
            else
                TakeDraft(owner);

            Refill();
        }
        catch (OperationCanceledException)
        {
            // Stopped with Esc. Nothing was posted and the box still holds the words, which is what
            // was asked for, so there's nothing to say.
        }
        catch (Exception ex) when (_stopped && ex is not OutOfMemoryException)
        {
            // For a session that's gone: nothing to say it to.
        }
        catch (Exception ex) when (ex is TodoistNetworkException or TodoistAuthException or IOException or UnauthorizedAccessException)
        {
            Tell?.Invoke(string.Format(CultureInfo.CurrentCulture, Strings.UploadFailed, name), ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Report(ex);
        }
        finally
        {
            if (ReferenceEquals(_transfer, transfer))
            {
                _transfer = null;
                _uploading = false;
                _compose.Editable = true;
                Progress = null;
            }
        }
    }

    /// <summary>Takes a file off a comment, leaving what was said, having asked first.</summary>
    /// <remarks>
    /// The question says what can't be undone: the upload is deleted from Todoist, which has no
    /// undelete for it.
    /// </remarks>
    internal void Detach(string id)
    {
        if (Busy || !_canComment)
            return;

        if (_presenter.CommentsOn(_owner).FirstOrDefault(c => c.Id == id)?.Attachment is not { } file)
            return;

        Confirm?.Invoke(
            new SidebarCommands.Question(
                string.Format(CultureInfo.CurrentCulture, Strings.RemoveAttachmentTitle, DownloadName.Safe(file.FileName)),
                Strings.RemoveAttachmentDetail,
                Strings.RemoveAttachmentGo),
            () => Track(DetachAsync(id)));
    }

    /// <summary>Takes the file off, once it's been agreed to, for a test to wait on.</summary>
    internal async Task DetachAsync(string id)
    {
        if (Busy || _presenter.CommentsOn(_owner).FirstOrDefault(c => c.Id == id)?.Attachment is not { } file)
            return;

        // Asked again now it's been agreed to: the token can have been turned away while the
        // question was up, and the pane gone read-only under it.
        if (_owner is null || !_presenter.CanCommentOn(_owner))
        {
            Refill();
            return;
        }

        using var removal = new CancellationTokenSource();
        _removal = removal;
        Progress = string.Format(CultureInfo.CurrentCulture, Strings.RemovingAttachment, DownloadName.Safe(file.FileName));

        string? trouble = null;
        try
        {
            trouble = await _presenter.DetachFileAsync(id, removal.Token);
        }
        catch (Exception ex) when (_stopped && ex is not OutOfMemoryException)
        {
            // Stopped with the window: the comment's change is queued, and the upload's delete was
            // given up on rather than taken across to whatever account comes next.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Report(ex);
        }
        finally
        {
            _removal = null;
            Progress = null;

            if (!_stopped)
                Refill();
        }

        if (trouble is not null && !_stopped)
            Tell?.Invoke(trouble, string.Empty);
    }

    /// <summary>
    /// Stops whatever's moving, as the window goes or the account's let go of, and has nothing more
    /// start. <see cref="WaitForTransfers"/> waits for it to have stopped.
    /// </summary>
    public void Stop()
    {
        _stopped = true;
        _transfer?.Cancel();
        _removal?.Cancel();
    }

    /// <summary>
    /// Waits for what <see cref="Stop"/> stopped to finish stopping, keeping the main run loop turning
    /// meanwhile, since that's where it comes back to.
    /// </summary>
    /// <remarks>
    /// An upload whose answer is on its way back would otherwise land after the account had been let
    /// go of: on sign-out a comment queued on an account that's gone, on switching one possibly on
    /// a task of the same id in the next.
    /// </remarks>
    /// <param name="timeout">How long to wait at most</param>
    /// <returns>False when something was still going at the end of it</returns>
    public bool WaitForTransfers(TimeSpan timeout)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();

        while (!_work.IsCompleted)
        {
            if (waited.Elapsed >= timeout)
                return false;

            NSRunLoop.Current.RunUntil(NSDate.FromTimeIntervalSinceNow(0.05));
        }

        return true;
    }

    /// <summary>Keeps hold of what's been started, for <see cref="WaitForTransfers"/>.</summary>
    private void Track(Task work)
    {
        if (!work.IsCompleted)
            _work = work;
    }

    /// <summary>Says what went wrong the way a change that fails says it, through the window's guard.</summary>
    private void Report(Exception ex) => _guarded(() => ExceptionDispatchInfo.Throw(ex));

    // ---- The views -----------------------------------------------------------------------------

    private sealed class Source(CommentsPane owner) : NSTableViewDataSource
    {
        public override nint GetRowCount(NSTableView tableView) => owner._comments.Count;
    }

    private sealed class Delegate(CommentsPane owner) : NSTableViewDelegate
    {
        private const string CellId = "Comment";

        public override NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var cell = tableView.MakeView(CellId, owner) as CommentCell ?? new CommentCell(CellId);
            cell.Show(owner._comments[(int)row]);
            return cell;
        }
    }

    /// <summary>One comment: when it was posted and the file on it, quietly, then what it says.</summary>
    private sealed class CommentCell : NSTableCellView
    {
        private readonly NSTextField _meta = NSTextField.CreateLabel(string.Empty);
        private readonly NSTextField _body = NSTextField.CreateWrappingLabel(string.Empty);

        public CommentCell(string identifier)
        {
            Identifier = identifier;

            _meta.TextColor = NSColor.SecondaryLabel;
            _meta.Font = NSFont.SystemFontOfSize(NSFont.SmallSystemFontSize)!;
            _meta.LineBreakMode = NSLineBreakMode.TruncatingTail;
            _meta.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);

            // Drawn as the text the account holds, as on Windows: a comment isn't rendered as
            // markdown yet.
            _body.Selectable = false;

            foreach (var part in new NSView[] { _meta, _body })
            {
                part.TranslatesAutoresizingMaskIntoConstraints = false;
                AddSubview(part);
            }

            TextField = _body;

            NSLayoutConstraint.ActivateConstraints(
            [
                _meta.TopAnchor.ConstraintEqualTo(TopAnchor, 4),
                _meta.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 4),
                _meta.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -4),
                _body.TopAnchor.ConstraintEqualTo(_meta.BottomAnchor, 2),
                _body.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 4),
                _body.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -4),
                _body.BottomAnchor.ConstraintEqualTo(BottomAnchor, -4),
            ]);
        }

        public CommentCell(NativeHandle handle)
            : base(handle)
        {
        }

        public void Show(CommentRow comment)
        {
            _meta.StringValue = comment.Meta;
            _body.StringValue = comment.Body;
            ToolTip = comment.AttachmentLabel;
        }
    }

    /// <summary>The list's own keys, and a right-click that acts on the comment clicked.</summary>
    private sealed class CommentTable(CommentsPane owner) : NSTableView
    {
        private const string Return = "\r";
        private const string Enter = "\u0003";
        private const string Backspace = "\u007f";
        private const string ForwardDelete = "\uF728";
        private const string Esc = "\u001b";

        public override void KeyDown(NSEvent theEvent)
        {
            var plain = (theEvent.ModifierFlags & (NSEventModifierMask.CommandKeyMask
                | NSEventModifierMask.ControlKeyMask | NSEventModifierMask.AlternateKeyMask)) == 0;

            switch (plain ? theEvent.CharactersIgnoringModifiers : null)
            {
                case Return or Enter when owner._canComment && owner.SelectedRow is not null:
                    owner.BeginEdit();
                    return;

                // Only where the menu would offer it: a conversation that can't be written to can't
                // be deleted from either.
                case Backspace or ForwardDelete when owner._canComment && owner.SelectedId is { } id:
                    owner.Delete(id);
                    return;

                // Stops a transfer from the list as well as from the box.
                case Esc when owner.StopTransfer():
                    return;

                default:
                    base.KeyDown(theEvent);
                    return;
            }
        }

        /// <summary>Selects the comment under the pointer first, as Mail and Finder do, then greys the menu to suit it.</summary>
        public override NSMenu? MenuForEvent(NSEvent theEvent)
        {
            var row = GetRow(ConvertPointFromView(theEvent.LocationInWindow, null));
            if (row < 0)
                return null;

            if (!IsRowSelected(row))
                SelectRow(row, byExtendingSelection: false);

            return owner.UpdateRowMenu();
        }
    }

    /// <summary>The box, where ⌘↩ sends before the menu can take it as Complete.</summary>
    private sealed class ComposeView(CommentsPane owner) : NSTextView
    {
        private const string Return = "\r";
        private const string Enter = "\u0003";

        /// <summary>
        /// ⌘↩ is Complete in the Task menu. Views are asked for a key equivalent before the menus
        /// are, so the box gets it first while it has the keyboard, and the task stays as it was.
        /// </summary>
        public override bool PerformKeyEquivalent(NSEvent theEvent)
        {
            const NSEventModifierMask Modifiers = NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask
                | NSEventModifierMask.AlternateKeyMask | NSEventModifierMask.ControlKeyMask;

            if (Window?.FirstResponder == this
                && (theEvent.ModifierFlags & Modifiers) == NSEventModifierMask.CommandKeyMask
                && theEvent.CharactersIgnoringModifiers is Return or Enter)
            {
                owner.Commit();
                return true;
            }

            return base.PerformKeyEquivalent(theEvent);
        }
    }

    /// <summary>Esc in the box, and its own undo.</summary>
    private sealed class Typing(CommentsPane owner) : NSTextViewDelegate
    {
        /// <summary>
        /// Esc stops a transfer or gives up an edit, and is swallowed when there's neither: left to
        /// the text view, it opens a list of words to complete with.
        /// </summary>
        public override bool DoCommandBySelector(NSTextView textView, Selector commandSelector)
        {
            if (commandSelector.Name != "cancelOperation:")
                return false;

            owner.EscapeInBox();
            return true;
        }

        // Its own, so emptying it when the box empties takes nothing with it from anywhere else.
        public override NSUndoManager GetUndoManager(NSTextView view) => owner._undo;
    }
}
