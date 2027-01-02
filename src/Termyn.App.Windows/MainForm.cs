using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Termyn.Core;
using Termyn.Core.Api;
using Termyn.Core.Attachments;
using Termyn.Core.Capture;
using Termyn.Core.Logging;
using Termyn.Core.Model;
using Termyn.Core.Platform;
using Termyn.Core.Settings;
using Termyn.Core.Sync;
using Termyn.Core.Update;
using Termyn.Presentation;

// Both namespaces have a Label, and in a form file the control is what "Label" should mean.
using Label = System.Windows.Forms.Label;

namespace Termyn.App.Windows;

/// <summary>
/// The platform services the shell is built on, handed in so the window doesn't construct its own
/// and tests of the app could stand in for them.
/// </summary>
/// <param name="StartInTray">
/// Start with no window on screen — how a launch-at-login entry gets Termyn running, and its hotkey
/// live, without taking over what the user was doing.
/// </param>
/// <param name="StartWithQuickAdd">Open the quick-add box straight away, and nothing else.</param>
internal sealed record Shell(
    IAppPaths Paths,
    SettingsStore Store,
    AppSettings Settings,
    IGlobalHotkey Hotkey,
    IAutoStartService AutoStart,
    INotifier Notifier,
    ISingleInstance Instance,
    GitHubReleaseCheck Updates,
    ILog Log,
    bool StartInTray = false,
    bool StartWithQuickAdd = false,

    /// <summary>
    /// True when the cache on disk couldn't be read and was started again from nothing. Said in the
    /// status bar rather than swallowed: anything queued and unsent went with the old file.
    /// </summary>
    bool CacheRebuilt = false,

    /// <summary>
    /// What checks a token, for reconnecting once Todoist has turned the last one away. Null where
    /// there's nothing to reconnect with, which only a test window has.
    /// </summary>
    AuthPresenter? Auth = null);

/// <summary>Main window: sidebar, search box, task outline, and the keyboard map.</summary>
internal sealed class MainForm : Form
{
    private static string ReconnectMessage => Strings.MainReconnect;

    /// <summary>
    /// The space around the search box at 100%, so it sits in from the window's edges rather than
    /// running into them. The sides line its border up with the column of arrows in the sidebar
    /// below it, each centred in the room <see cref="ExpanderGlyph.RoomAt96"/> gives it.
    /// </summary>
    internal static readonly Padding SearchPadding = new(4, 6, 4, 6);

    /// <summary>
    /// The space around the search box at a display's scale.
    /// </summary>
    /// <param name="dpi">The display's dots per inch, which is 96 at 100%</param>
    /// <returns>The padding in the display's pixels</returns>
    internal static Padding SearchPaddingAt(int dpi) => new(
        StartupLayout.Scaled(SearchPadding.Left, dpi),
        StartupLayout.Scaled(SearchPadding.Top, dpi),
        StartupLayout.Scaled(SearchPadding.Right, dpi),
        StartupLayout.Scaled(SearchPadding.Bottom, dpi));

    private readonly MainPresenter _presenter;
    private readonly SyncScheduler _scheduler;
    private readonly Shell _shell;
    private readonly CancellationTokenSource _cts = new();

    private readonly SearchBox _search;
    private readonly Panel _searchHolder;
    private readonly SidebarTree _sidebar;

    /// <summary>The line above the outline: the path to the view, and the buttons beside it.</summary>
    private readonly ViewHeader _viewHeader;

    /// <summary>The description and the comments, as the two tabs of one panel.</summary>
    private readonly TabControl _tabs;
    private readonly TabPage _descriptionTab;
    private readonly TabPage _commentsTab;

    /// <summary>The line above those tabs, naming the task or project they are about.</summary>
    private readonly DetailHeader _panelHeader;

    /// <summary>True while a tab is being selected in code, so it isn't read as the user moving.</summary>
    private bool _switchingTabs;

    /// <summary>True while the search box is being put back in step with the presenter.</summary>
    /// <remarks>
    /// Opening a view drops the search, and the box catching up would otherwise read as the user
    /// having emptied it — asking the presenter for a search it has already let go of, and
    /// republishing rows it has already published. The same shape as <see cref="_switchingTabs"/>.
    /// </remarks>
    private bool _syncingSearch;

    /// <summary>Holds a search back until the typing pauses.</summary>
    private readonly System.Windows.Forms.Timer _searchIdle;

    /// <summary>How many times the panel has followed the selection, so a render can tell it already has.</summary>
    private int _follows;

    /// <summary>The row filled in while the tree hasn't got the focus, so it can be cleared again.</summary>
    private TreeNode? _markedRow;
    private readonly OutlineView _outline;
    private readonly Label _status;
    private readonly SplitContainer _split;

    /// <summary>The right-click menu on a task, refilled for whichever row it opens over.</summary>
    private readonly ContextMenuStrip _taskMenu;
    private readonly ContextMenuStrip _sidebarMenu;
    private readonly ContextMenuStrip _headerMenu;
    private readonly ContextMenuStrip _spaceMenu;

    /// <summary>The menu a right-click on a column's header opens, for a test to look inside.</summary>
    internal ContextMenuStrip HeaderMenu => _headerMenu;

    /// <summary>The menu on the empty space of the outline or the sidebar, for a test to read and click.</summary>
    internal ContextMenuStrip SpaceMenu => _spaceMenu;

    /// <summary>Splits the outline from the description panel under it.</summary>
    private readonly SplitContainer _detail;

    /// <summary>The task's description, in the markdown the account stores it as.</summary>
    private readonly MarkdownEditor _description;

    /// <summary>The same description, rendered.</summary>
    private readonly MarkdownView _rendered;

    /// <summary>The ring round the two, lit while typing would change the description.</summary>
    private readonly FocusFrame _descriptionFrame;

    /// <summary>The strip above the two, saying which is showing and offering the other.</summary>
    private readonly DescriptionBar _descriptionBar;

    /// <summary>The conversation on whatever the pane is pointed at.</summary>
    private readonly CommentsView _comments;

    /// <summary>
    /// Whether the panel is showing the comments rather than the description.
    /// </summary>
    /// <remarks>
    /// A third thing the one pane can be, alongside the markdown and its rendering. Kept apart from
    /// <see cref="_writingDescription"/>, which says which of the other two it would be showing —
    /// so leaving the comments puts the description back the way it was left.
    /// </remarks>
    private bool _showingComments;

    /// <summary>
    /// What the comments are of, and what the pane should call it.
    /// </summary>
    /// <remarks>
    /// Read off the selection rather than held. Held, it went stale the moment the selection moved
    /// without passing through whatever set it — which it did.
    ///
    /// The outline's selection is read once. Each read asks the native list for every row in it,
    /// and this is asked several times a render.
    /// </remarks>
    private PanelSubject Subject
    {
        get
        {
            var rows = _outline.SelectedRows;
            return PanelSubject.Of(rows is [var only] ? only : null, ViewRow(_sidebar.SelectedNode?.Tag as SidebarNode), rows.Count);
        }
    }

    /// <summary>The task or project the comments hang off, or null when neither is picked out.</summary>
    private string? CommentsOwner => Subject.Id;

    /// <summary>
    /// Whether the description panel is showing the markdown to type into rather than the rendering.
    /// </summary>
    /// <remarks>
    /// One pane, two things it can be, rather than both at once down a splitter. The panel is nine
    /// lines of a window at the best of times, and a description read beside itself gave each half
    /// of that half the width — while leaving only one of them able to take a keystroke and only
    /// the other able to follow a link.
    /// </remarks>
    private bool _writingDescription;

    /// <summary>Which task the description box is on and what it was opened with.</summary>
    private readonly DescriptionDraft _draft = new();

    /// <summary>
    /// What the description box said, so Ctrl+Z can put it back.
    /// </summary>
    /// <remarks>
    /// Ours because the control's own queue can't be used once the text is highlighted: applying a
    /// colour is recorded on it as an action, so Ctrl+Z would un-highlight rather than undo.
    /// </remarks>
    private readonly DescriptionHistory _history = new();

    /// <summary>
    /// Holds the rendering back until the typing stops. Re-parsing and re-styling on every
    /// keystroke is work nobody is waiting on, and it is done while they are still typing.
    /// </summary>
    private readonly System.Windows.Forms.Timer _renderIdle;

    /// <summary>
    /// Writes the description once the typing has stopped for a while, so an edit left on screen
    /// while the user goes elsewhere isn't held hostage to them coming back to it.
    /// </summary>
    private readonly System.Windows.Forms.Timer _saveIdle;

    /// <summary>Takes a ticked-off task off the list once it has been there long enough.</summary>
    private readonly System.Windows.Forms.Timer _tickedIdle;

    /// <summary>The panel size as the user last left it, which is what gets saved.</summary>
    /// <remarks>
    /// At 100%, like the other sizes saved with it, and scaled to the window's display as it's put
    /// back. Kept in the display's pixels they came back a size apart on a screen of another scale.
    /// </remarks>
    private int _descriptionHeight;

    /// <summary>The outline's column widths as they were saved, at 100%, until the window lays them out.</summary>
    private readonly Dictionary<TaskColumn, int> _savedColumns = [];

    /// <summary>The outline's columns to show, as they were saved, until the window lays them out.</summary>
    private IReadOnlyList<TaskColumn> _savedShown = OutlineColumns.Defaults;

    /// <summary>
    /// Widths the settings hold for columns this version hasn't got, written back as they came so
    /// a later version that has them doesn't find them gone.
    /// </summary>
    private readonly Dictionary<string, int> _foreignWidths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True while the panels are being sized by us rather than dragged by the user, so the layout
    /// settling doesn't get recorded as a size anybody chose. Starts true: everything up to the
    /// first apply is the window arranging itself.
    /// </summary>
    private bool _adjustingPanels = true;

    /// <summary>Shown in place of a result when the selected filter is beyond the local grammar.</summary>
    private readonly LinkLabel _unsupported;

    /// <summary>The width the notice was last measured against, so a resize isn't refitted twice.</summary>
    private int _unsupportedWidth;

    /// <summary>
    /// Built once and hidden between uses, so the hotkey has it ready. Made just after the window
    /// appears rather than during startup: the hundred-millisecond budget is on the hotkey, and
    /// building it before the first paint spends that time on every start instead.
    /// </summary>
    private QuickAddForm? _quickAdd;

    private AppSettings _settings;
    private Theme _theme;

    private string? _editingId;
    private string? _editingText;
    private bool _syncingSidebar;
    private bool _exiting;

    /// <summary>
    /// True once the window has closed because the user signed out rather than exited.
    /// </summary>
    /// <remarks>
    /// Nothing has been forgotten yet when this is set. The sync loop runs for as long as the
    /// window does, so the wipe is left to whoever ran the window, once they've stopped the loop.
    /// </remarks>
    public bool SignedOut { get; private set; }

    /// <summary>
    /// The token to go on with when the window closed to switch account: one pasted to reconnect,
    /// which turned out to be for a different account than the one held here.
    /// </summary>
    /// <remarks>
    /// <see cref="SignedOut"/> is set along with it, since the account held here is leaving either
    /// way. Nothing has been wiped yet, for the same reason as there.
    /// </remarks>
    public TokenCheck? SwitchTo { get; private set; }

    /// <summary>
    /// True once the window has closed so that Termyn can start again, which is how a new theme
    /// reaches the parts Windows draws.
    /// </summary>
    /// <remarks>
    /// The window has closed the way Exit closes it, so what was being typed and the view state are
    /// saved. Starting the next copy is left to whoever ran the window, once this one has let go of
    /// everything it held.
    /// </remarks>
    public bool RestartRequested { get; private set; }

    /// <summary>The sidebar row the user actually clicked, which the id alone can't identify.</summary>
    private string _sidebarKey = ViewSelection.Default.Key;

    /// <summary>The sidebar last rendered, so an unchanged one isn't rebuilt.</summary>
    private IReadOnlyList<SidebarNode>? _renderedSidebar;

    /// <summary>Branches the user had closed last time, until the first render puts them back.</summary>
    private HashSet<string>? _restoreCollapsed;

    private Font? _headerFont;

    /// <summary>False until the window is up, so the first paint isn't held up drawing a tray icon.</summary>
    private bool _trayReady;

    /// <summary>
    /// What to say about the hotkey, held until the user has something else worth reading. Sticky,
    /// not one-shot: the first render happens before any paint and the sync that follows overwrites
    /// the line immediately, so a one-shot notice was never on screen.
    /// </summary>
    private string? _hotkeyNotice;

    /// <summary>
    /// Said once the window is up, when the cache had to be rebuilt.
    /// </summary>
    /// <remarks>
    /// Held until the user does something, rather than until the next sync. Clearing it on the sync
    /// was tried and is no use: the sync lands a second or two after the window appears, so the one
    /// thing this exists to say — that anything queued and unsent went with the old file — was gone
    /// from the screen before anybody could read it. Measured, not guessed: three seconds after
    /// launch the status bar already said "Synced just now".
    ///
    /// Nothing here can be acted on, so there is nothing to wait for except the user being present.
    /// Touching anything is proof enough of that.
    /// </remarks>
    private string? _cacheNotice;

    /// <summary>Whether the signal subscription is live, so shutdown doesn't unhook what was never hooked.</summary>
    private bool _signalsWired;

    public MainForm(MainPresenter presenter, SyncScheduler scheduler, Shell shell)
    {
        _presenter = presenter;
        _heldDescriptions = new HeldDescriptions(presenter.CurrentIdOf);
        _scheduler = scheduler;
        _shell = shell;
        _settings = shell.Settings;
        _theme = Theme.Resolve(_settings.Theme);

        Text = "Termyn";
        Icon = AppIcon.Window;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        // Each search renders the whole outline, which is work nobody is waiting on between two
        // letters of a word still being typed.
        _searchIdle = new System.Windows.Forms.Timer { Interval = 150 };
        _searchIdle.Tick += (_, _) => SendSearch();

        _search = new SearchBox { Dock = DockStyle.Top, PlaceholderText = Strings.SearchPlaceholder };
        _search.TextChanged += (_, _) =>
        {
            if (_syncingSearch)
                return;

            _searchIdle.Stop();

            // Emptied in one go, by the cross or Escape, rather than typed: nothing more is coming.
            if (_search.TextLength == 0)
                SendSearch();
            else
                _searchIdle.Start();
        };

        _sidebar = new SidebarTree
        {
            Dock = DockStyle.Fill,

            // The unfocused selection is marked here rather than by Windows, which draws one so
            // faintly that which list you are on stops being obvious — and the outline beside it
            // holds the focus for most of a session. See MarkSidebarSelection.
            HideSelection = true,
            ShowLines = false,
            ShowRootLines = false,

            // The arrows are drawn with the rows, the outline's own, and the tree's boxes would be a
            // second kind beside them.
            ShowPlusMinus = false,
            FullRowSelect = true,
            Indent = SidebarIndent,
            BorderStyle = BorderStyle.None,

            // The whole row, background and selection included. Left to the tree, the selection
            // came out in Windows' own colours: system blue in the light theme, and in the dark one
            // a pale band with a focus box round it and the tree's copy of the name showing beside
            // ours.
            DrawMode = TreeViewDrawMode.OwnerDrawAll,
        };
        _sidebar.DrawNode += OnSidebarDrawNode;
        _sidebar.MouseDown += (_, _) => Noticed();
        _sidebar.AfterSelect += OnSidebarSelect;
        _sidebar.KeyDown += OnSidebarKeyDown;
        // Told which way the focus is going rather than asking: both of these are raised while it is
        // still moving, and the control answers Focused with where it is coming from.
        _sidebar.Enter += (_, _) => MarkSidebarSelection(focused: true);
        _sidebar.Leave += (_, _) => MarkSidebarSelection(focused: false);

        _outline = new OutlineView { Dock = DockStyle.Fill };

        // Which list you are looking at, said in words above it. The sidebar says the same by
        // highlighting a row, but a tree that has lost the focus draws its selection faintly, and
        // that question shouldn't be answered differently depending on where the focus went.
        _viewHeader = new ViewHeader();
        _viewHeader.Fill(Menus.ViewTools, Run);
        _viewHeader.Crumbs.LinkClicked += OnCrumbClicked;

        // So a row selected while its task still had the name we gave it isn't read as deleted the
        // moment the sync learns what the server calls it.
        _outline.Renamed = _presenter.CurrentIdOf;
        _outline.PriorityTips = _settings.ShowPriorityTips;
        _outline.PriorityNumbers = _settings.ShowPriorityNumbers;

        _outline.KeyDown += OnOutlineKeyDown;
        _outline.MouseDown += (_, _) => Noticed();
        _outline.BeforeLabelEdit += OnBeforeLabelEdit;
        _outline.AfterLabelEdit += OnAfterLabelEdit;
        _outline.SortRequested += column => Guarded(() => _presenter.SortBy(column));
        AskForDue = AskDueWithDialog;
        AskForDueOfSeveral = AskDueOfSeveralWithDialog;
        AskForDeadline = AskWithDialog;
        AskForDeadlineOfSeveral = AskOfSeveralWithDialog;
        ShowInFolder = AppVersion.ShowInFolder;
        OpenFile = AppVersion.OpenFile;
        _outline.CollapseRequested += (id, collapsed) => Guarded(() => Collapse(id, collapsed));
        _outline.ToggleRequested += id => Guarded(() => TickOff(id));
        _outline.CanDrop = _presenter.CanDrop;
        _outline.DropRequested += (id, target) => Guarded(() => Dropped(id, target));
        _sidebar.CanDrag = _presenter.CanDragInSidebar;
        _sidebar.CanDropRow = _presenter.CanDropInSidebar;
        _sidebar.DraggedTask = () => _outline.Dragging;
        _sidebar.CanDropTask = _presenter.CanDropTaskOn;
        _sidebar.RowDropRequested += (dragged, beside, after) => Guarded(() => DroppedInSidebar(dragged, beside, after));
        _sidebar.TaskDropRequested += (id, node) => Guarded(() => DroppedOnSidebar(id, node));
        _outline.SelectedIndexChanged += (_, _) => FollowSelection();

        // Empty until it opens, when it is filled for the row it opened over. Assigning it here is
        // also what makes Shift+F10 and the menu key reach it, without either being handled.
        _taskMenu = new ContextMenuStrip();
        _taskMenu.Opening += OnTaskMenuOpening;
        _outline.ContextMenuStrip = _taskMenu;

        // The same, for the sidebar's rows. The tree selects the row a right-click lands on
        // before this opens, so it's filled for that one.
        _sidebarMenu = new ContextMenuStrip();
        _sidebarMenu.Opening += OnSidebarMenuOpening;
        _sidebar.ContextMenuStrip = _sidebarMenu;

        // A column's header has a menu of its own, built for the column it opened over. Past the
        // last column it's built for none, which leaves only the columns to choose from.
        _headerMenu = new ContextMenuStrip();
        _outline.HeaderMenuRequested += (column, at) =>
        {
            Refill(_headerMenu.Items, Menus.HeaderContext(column, _presenter.GroupedBy != TaskColumn.None));
            _headerMenu.Show(at);
        };

        // The empty space in the outline and in the sidebar. They share a strip, since only one of
        // them can be open at a time.
        _spaceMenu = new ContextMenuStrip();
        _outline.SpaceMenuRequested += at => OpenSpaceMenu(Menus.TaskSpaceContext, at);
        _sidebar.SpaceMenuRequested += at => OpenSpaceMenu(Menus.SidebarSpaceContext, at);

        _unsupported = new LinkLabel
        {
            Dock = DockStyle.Top,
            Padding = new Padding(8, 4, 8, 4),
            Visible = false,

            // It quotes the filter, which is the account's text: an ampersand read as a mnemonic
            // vanished, and moved the link off the words it was meant to cover.
            UseMnemonic = false,
        };
        _unsupported.LinkClicked += (_, _) => OpenTodoist();

        // Only when the width actually changed. Fitting sets the height, which raises this again —
        // and the second pass has nothing to do, so comparing the width is what ends it.
        _unsupported.SizeChanged += (_, _) =>
        {
            if (_unsupported.Width == _unsupportedWidth)
                return;

            _unsupportedWidth = _unsupported.Width;
            FitUnsupported();
        };

        _description = new MarkdownEditor
        {
            Dock = DockStyle.Fill,
            Placeholder = Strings.MainDescriptionPlaceholder,

            // Until a task is selected there is nowhere for anything typed here to go. Set on the
            // way in because the selection has never changed at this point, so nothing else does.
            ReadOnly = true,
        };
        _description.TextChanged += OnDescriptionChanged;
        _description.KeyDown += OnDescriptionKeyDown;
        _description.ZoomWheeled += OnDescriptionWheeled;

        // The box is where the user is from here until the focus moves somewhere else in this
        // window. Deliberately not Focused: alt-tabbing away takes the keyboard focus off every
        // control here and must not be read as having finished with the description.
        _description.Enter += (_, _) => _draft.Editing = true;

        // Reading is where the panel rests, so the focus going elsewhere ends the edit as well as
        // saving it — clicking back into the outline shouldn't leave the markers on show.
        _description.Leave += (_, _) =>
        {
            _draft.Editing = false;
            StopWriting();

            // Anything a sync brought in while the box was in use was held back rather than
            // dropped, and this is where it lands.
            RefreshDescription();
        };

        _rendered = new MarkdownView { Dock = DockStyle.Fill };
        _rendered.LinkOpened += OnDescriptionLinkOpened;
        _rendered.EditRequested += StartWriting;
        _rendered.ZoomWheeled += OnDescriptionWheeled;

        _descriptionFrame = new FocusFrame();
        _descriptionFrame.Controls.Add(_description);
        _descriptionFrame.Controls.Add(_rendered);

        _descriptionBar = new DescriptionBar();
        _descriptionBar.PencilClicked += () => Guarded(TogglePencil);

        // Visible from the start, and never hidden by hand: the tab it lives on decides whether it
        // is on screen. Left hidden the way it used to be, its tab came up empty — no comments and,
        // worse, nowhere to type one.
        _comments = new CommentsView { Dock = DockStyle.Fill };
        _comments.Post = OnCommentPosted;
        _comments.Edit = OnCommentEdited;
        _comments.Deleted += OnCommentDeleted;
        _comments.ChangeRefused += OnCommentChangeRefused;
        _comments.OpenRequested += OnAttachmentOpened;
        _comments.DownloadRequested += OnAttachmentDownloaded;
        _comments.DetachRequested += OnAttachmentRemoved;
        _comments.AttachRequested += OnFileAttached;
        _comments.CancelRequested += () => _transfer?.Cancel();

        // The description goes under the outline rather than beside it: the outline is six columns
        // wide before it is useful, and a panel down the side of it takes that from the task names.
        _detail = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            FixedPanel = FixedPanel.Panel2,

            // Out of the tab order, so Tab goes from the list to the panel under it instead of
            // stopping on the divider between them. It's still dragged with the mouse.
            TabStop = false,
        };
        // The outline first and the path after it: a docked control added later sits nearer the
        // edge, so this is what puts the line above the list rather than below it.
        _detail.Panel1.Controls.Add(_outline);
        _detail.Panel1.Controls.Add(_viewHeader);

        // Two tabs rather than three controls stacked on each other. What the panel is showing used
        // to be a thing you could only find out by looking at it; now it says so, and the way to the
        // other one is in front of you rather than in a menu.
        //
        // The description keeps its own pair inside its tab — the markdown and the rendering, one
        // visible at a time — because that is a mode rather than a place, and reading and writing
        // the same text are not two tabs' worth of different.
        //
        // The frame first and the strip after, so the strip takes the top: a docked control added
        // later sits nearer the edge.
        _descriptionTab = new TabPage(Strings.MainDescriptionTab);
        _descriptionTab.Controls.Add(_descriptionFrame);
        _descriptionTab.Controls.Add(_descriptionBar);

        _commentsTab = new TabPage(Strings.MainCommentsTab);
        _commentsTab.Controls.Add(_comments);

        // Out of the tab order as well, so Tab goes straight to what the tab shows. The strip's
        // a click, or F6 and F7, and stopping on it only meant pressing Tab once more.
        _tabs = new TabControl { Dock = DockStyle.Fill, TabStop = false };
        _tabs.TabPages.Add(_descriptionTab);
        _tabs.TabPages.Add(_commentsTab);
        _tabs.SelectedIndexChanged += OnPanelTabChanged;

        _panelHeader = new DetailHeader();

        // The tabs first and the header after, so the header takes the top: a docked control added
        // later sits nearer the edge. The same order the path above the outline is added in.
        _detail.Panel2.Controls.Add(_tabs);
        _detail.Panel2.Controls.Add(_panelHeader);
        _detail.SplitterMoved += (_, _) => RememberPanelSizes();

        // Said here rather than left to the first selection, which may never come: a control that
        // is merely behind another is still in the tab order, so without this the markdown could
        // take the focus while nothing on screen showed it had.
        _description.Visible = false;

        // And for the same reason. Nothing is selected at this point and the selection changing is
        // what would otherwise settle this — so a window that opens with the panel showing and no
        // task under it would draw a pane that looks ready to take typing and isn't.
        ShowDescriptionEditable(DescriptionAccess.Nothing);

        // One pause, two things that wait for it: the rendering when the panel is reading, and the
        // highlighting and the undo state when it is being typed into.
        _renderIdle = new System.Windows.Forms.Timer { Interval = 300 };
        _renderIdle.Tick += (_, _) =>
        {
            _renderIdle.Stop();

            if (_writingDescription)
            {
                _description.Restyle();
                _history.Record(_description.Text, _description.SelectionStart);
            }
            else
            {
                RenderDescription();
            }
        };

        // Long enough that it isn't saving mid-sentence, short enough that walking away from a
        // half-written description doesn't leave it only in the window. Each save is a queued
        // item_update, which the outbox coalesces on the way out and which — unlike a completion
        // or a delete — records nothing on the undo stack, so a session of these can't push a
        // Ctrl+Z out of reach.
        _saveIdle = new System.Windows.Forms.Timer { Interval = 5000 };
        _saveIdle.Tick += (_, _) => SaveDescription();

        // A task ticked off stays on the list for a few seconds. This is what takes it away when
        // its time is up — a second's granularity on a five-second stay, which nobody can see, and
        // it only runs while there's something waiting to go.
        _tickedIdle = new System.Windows.Forms.Timer { Interval = 1000 };
        _tickedIdle.Tick += (_, _) => Guarded(() => _presenter.DropTicked());

        _split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel1,

            // The same as the divider under the list: Tab goes from the tree straight to the list.
            TabStop = false,
        };
        _split.Panel1.Controls.Add(_sidebar);
        _split.Panel2.Controls.Add(_detail);

        // Above the outline, so it reads as an explanation of the empty list below it.
        _split.Panel2.Controls.Add(_unsupported);

        // And reached before it by Tab too. Left to the order these were added in, which is about
        // docking, Tab got to it last, after the panel. It stays a stop, unlike the path above the
        // list: its link is the only way from the keyboard to a filter Termyn can't read.
        _unsupported.TabIndex = 0;
        _detail.TabIndex = 1;

        _status = new Label
        {
            Dock = DockStyle.Bottom,
            Height = StatusHeight,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(8, 0, 0, 0),
            Text = Strings.MainLoading,

            // What it says often names something of the account's: a file, a project, a filter.
            UseMnemonic = false,
        };

        // The failed count and a rejected token are the only parts of the status there is anything
        // to do about, and this is where the doing lives. Clicking anywhere on the status opens
        // whichever it is, which is coarse but discoverable — the alternative is hit-testing a
        // stretch of a label nobody would guess was a target. It does nothing at all while there
        // is nothing to show.
        _status.Click += (_, _) =>
        {
            if (_presenter.ReconnectNeeded)
                Guarded(Reconnect);
            else
                ShowFailures();
        };
        _status.Cursor = Cursors.Default;

        // A box docked to the window runs edge to edge, and docking ignores a control's margin, so
        // the space around it comes from a holder's padding. Sized to the box, so it grows with it.
        _searchHolder = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        _searchHolder.Controls.Add(_search);
        PadSearch();

        Controls.Add(_split);
        Controls.Add(_status);
        Controls.Add(_searchHolder);

        // Last, so it docks outermost and sits above the search box where a menu bar belongs.
        // Built after the outline and the sidebar exist: filling it asks both what is selected.
        var bar = BuildMenuBar();
        MainMenuStrip = bar;
        Controls.Add(bar);

        // Said rather than left to fall out of the order these were added in, which is what decides
        // it otherwise — and that order is about docking, so Tab began at the split and reached the
        // search box third. It goes down the window now: the search, then the tree and the list and
        // the panel, which follow from how those are nested inside the split.
        _searchHolder.TabIndex = 0;
        _split.TabIndex = 1;
        _status.TabIndex = 2;
        bar.TabIndex = 3;

        _headerFont = new Font(_sidebar.Font, FontStyle.Bold);

        // Raised for a font of the tree's own and for one it takes from the window, so a new scale
        // and a new font both come through here.
        _sidebar.FontChanged += (_, _) => RebuildHeaderFont();

        RestoreViewState(_settings.View);

        ApplyTheme();

        _presenter.RowsChanged += OnRowsChanged;
        _presenter.StatusChanged += OnStatusChanged;
        _scheduler.SyncFailed += OnSyncFailed;
        _shell.Hotkey.Pressed += OnHotkey;
        _shell.Notifier.Activated += OnTrayActivated;
        _shell.Notifier.MenuOpening += OnTrayMenuOpening;

        // Filled once here as well as on every opening: a menu with nothing in it is one the
        // desktop declines to show at all, which would make the first right-click do nothing.
        BuildTrayMenu();

        _hotkeyNotice = RegisterHotkey(announce: false);

        if (shell.CacheRebuilt)
        {
            _cacheNotice = Strings.MainCacheRebuilt;
        }

        Load += async (_, _) => await LoadAsync();
        Shown += OnShown;
        FormClosing += OnFormClosing;

        // The description box losing the focus to another control raises Leave; the whole window losing
        // it to another application does not — the box stays the window's active control and takes
        // the focus back on return. Without this, alt-tabbing away from a half-written description left it
        // sitting in the window: not queued, so not on the phone, and not there at all if the
        // process went without closing.
        Deactivate += (_, _) => SaveDescription();
        FormClosed += (_, _) => Teardown();
    }

    /// <summary>Whether the window has already let go of everything it holds.</summary>
    private bool _tornDown;

    /// <summary>
    /// Lets go of the timers, the subscriptions and the windows this one owns.
    /// </summary>
    /// <remarks>
    /// Reached from closing and from disposing both, because a window can be disposed without ever
    /// having been shown and FormClosed doesn't fire for one that wasn't. Hung off closing alone it
    /// left the idle timers running — and a timer with no window left to draw on goes on posting to
    /// whatever thread it was started on.
    /// </remarks>
    private void Teardown()
    {
        if (_tornDown)
            return;

        _tornDown = true;
        PerfTrace.WriteTimes(_shell.Paths);

        _presenter.RowsChanged -= OnRowsChanged;
        _presenter.StatusChanged -= OnStatusChanged;
        _scheduler.SyncFailed -= OnSyncFailed;
        _shell.Hotkey.Pressed -= OnHotkey;
        _shell.Notifier.Activated -= OnTrayActivated;
        _shell.Notifier.MenuOpening -= OnTrayMenuOpening;
        if (_signalsWired)
            _shell.Instance.SignalReceived -= OnInstanceSignal;

        _renderIdle.Dispose();
        _searchIdle.Dispose();
        _saveIdle.Dispose();
        _tickedIdle.Dispose();
        _quickAdd?.AllowClose();
        _quickAdd?.Dispose();
        _headerFont?.Dispose();
        _taskMenu.Dispose();
        _sidebarMenu.Dispose();
        _headerMenu.Dispose();
        _spaceMenu.Dispose();

        // Here rather than on closing, which is also Windows asking whether it may shut down. Any
        // other app can still say no to that, and the window then carries on with its work.
        _cts.Cancel();
        _cts.Dispose();
    }

    /// <summary>
    /// Whether the window has stopped the work it started, which it only does once it has closed.
    /// </summary>
    /// <remarks>Internal so a test can see that Windows asking about a shutdown leaves it running.</remarks>
    internal bool Stopped => _cts.IsCancellationRequested;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Teardown();

        base.Dispose(disposing);
    }

    // ---- Shell ---------------------------------------------------------------------------------

    /// <summary>
    /// Closing leaves Termyn in the tray when that is what the user asked for, because the global
    /// hotkey only works while the process is alive. Exit from the tray menu closes for real.
    /// </summary>
    /// <remarks>
    /// Raised when Windows asks whether it may shut down, as well as for a close. That's only a
    /// question, and another app can still refuse it, so nothing here may leave the window unable to
    /// carry on; what ends its work waits for <see cref="Teardown"/>.
    /// </remarks>
    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        // Before the state is written either way: closing to the tray leaves the window standing,
        // but it is still the moment the user stopped working in the description box.
        SaveDescription();

        if (!_exiting && _settings.CloseToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            SaveViewState();
            _shell.Notifier.Visible = true;
            Hide();
            return;
        }

        SaveViewState();

        // The run still being added to is only in memory until now, so this is what stops the last
        // thing somebody did going unrecorded. Safe to carry on from: it writes what it holds, and
        // the history goes on taking notes afterwards.
        _presenter.History.Dispose();
    }

    /// <summary>
    /// Drops straight to the tray when this launch wasn't meant to show a window. Done on Shown
    /// rather than before: the form has to be realised for the outline to have painted anything, and
    /// hiding it earlier leaves the first restore with nothing on it.
    /// </summary>
    private void OnShown(object? sender, EventArgs e)
    {
        // Painted here, the outline and the rest with it, rather than left to Windows. Shown comes
        // before the first paint, and Windows only paints once nothing else is waiting, so whatever's
        // posted below would run first and hold it back. A window with nothing on screen to paint,
        // minimised or off the edge, comes straight back.
        RedrawWindow(Handle, 0, 0, RedrawUpdateNow | RedrawAllChildren);

        // Painted and taking input, which is what the startup budget is measured to.
        PerfTrace.Interactive(_shell.Paths, _presenter.Rows.Count);

        // Posted, so it's after the paint: the first tray icon costs the best part of a tenth of a
        // second, the first sync sets its request up on this thread, and none of it is work the user
        // is waiting on.
        BeginInvoke(() =>
        {
            _painted.TrySetResult();

            _trayReady = true;
            RenderTray();
            _shell.Notifier.Visible = true;
            _ = QuickAdd; // built now, so the first hotkey press finds it ready

            // Subscribed here rather than in the constructor: anything a second launch signalled
            // during startup is handed over the moment this runs, and OnUi would have dropped it
            // while the window still had no handle.
            _signalsWired = true;
            _shell.Instance.SignalReceived += OnInstanceSignal;

            if (!_shell.StartInTray)
                return;

            Hide();

            if (_shell.StartWithQuickAdd)
                Guarded(QuickAdd.Summon);
        });
    }

    private const uint RedrawAllChildren = 0x0080;
    private const uint RedrawUpdateNow = 0x0100;

    // DllImport rather than LibraryImport, matching the rest of the app.
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(nint window, nint updateRect, nint updateRegion, uint flags);

    /// <summary>The quick-add box, built on first use.</summary>
    /// <remarks>Internal so a test can see a box that's been closed replaced by a new one.</remarks>
    internal QuickAddForm QuickAdd
    {
        get
        {
            // Built again if it's gone: the user closing the box only hides it, but a close from
            // anywhere else is a real one, another program's included.
            if (_quickAdd is { IsDisposed: false })
                return _quickAdd;

            _quickAdd = new QuickAddForm(_presenter, _theme);
            _quickAdd.Failed += ex => Report(ex);
            return _quickAdd;
        }
    }

    /// <summary>
    /// Runs work on the UI thread, dropping it if the window has gone.
    /// </summary>
    /// <remarks>
    /// Every event source here — the hotkey, the tray, a second launch, the sync loop, the presenter
    /// — can fire from another thread or after the form is disposed. The guard used to be written
    /// out at each of them, and omitted at the tray menu altogether.
    /// </remarks>
    private void OnUi(Action work)
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        if (InvokeRequired)
            BeginInvoke(work);
        else
            work();
    }

    private void OnHotkey() => SummonQuickAdd(Stopwatch.GetTimestamp());

    /// <summary>Brings the quick-add box up, noting how long that took when the trace is on.</summary>
    /// <param name="asked">When it was asked for, as a stopwatch timestamp</param>
    private void SummonQuickAdd(long asked) => OnUi(() => Guarded(() =>
    {
        QuickAdd.Summon();
        PerfTrace.QuickAdd(_shell.Paths, asked);
    }));

    private void OnTrayActivated() => OnUi(RestoreWindow);

    /// <summary>Fills the tray's menu as it opens, so what it offers is what has just been done.</summary>
    private void OnTrayMenuOpening() => OnUi(() => Guarded(BuildTrayMenu));

    private void OnInstanceSignal(string message)
    {
        if (message == InstanceSignals.QuickAdd)
        {
            SummonQuickAdd(Stopwatch.GetTimestamp());
        }
        else
        {
            OnUi(() => Guarded(RestoreWindow));
        }
    }

    private void RestoreWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();

        // A dialog the window is waiting on is what can take input, so it's what comes forward.
        OpenDialog()?.Activate();
    }

    /// <summary>
    /// The tray icon's menu: what the app can be asked for without its window, and the views most
    /// recently open.
    /// </summary>
    /// <remarks>
    /// Built here rather than in the window so a test can read the whole menu — its order, its
    /// rules, and which view each entry opens — without a tray to hang it on.
    ///
    /// The views sit in a group of their own between opening the window and the rest. They're the
    /// only part that changes while the app runs, and a menu whose bottom half moved under the
    /// pointer would be a menu nobody could learn.
    /// </remarks>
    /// <param name="recent">The views to offer, newest first</param>
    /// <param name="open">Show the window as it was</param>
    /// <param name="quickAdd">Open the quick-add box</param>
    /// <param name="sync">Sync now</param>
    /// <param name="settings">Open settings</param>
    /// <param name="updates">Check for updates</param>
    /// <param name="exit">Close for real</param>
    /// <param name="goTo">Open the window on the view with this sidebar key</param>
    /// <returns>The menu, in the order it is shown</returns>
    internal static IReadOnlyList<NotifierCommand> TrayCommands(
        IReadOnlyList<RecentView> recent,
        Action open,
        Action quickAdd,
        Action sync,
        Action settings,
        Action updates,
        Action exit,
        Action<string> goTo)
    {
        var commands = new List<NotifierCommand>
        {
            new(Strings.TrayOpen, open),
            new(Strings.TrayQuickAdd, quickAdd),
        };

        if (recent.Count > 0)
        {
            commands.Add(NotifierCommand.Rule);

            foreach (var view in recent)
            {
                var key = view.Key;
                commands.Add(new NotifierCommand(view.Label, () => goTo(key)));
            }
        }

        commands.Add(NotifierCommand.Rule);
        commands.Add(new NotifierCommand(Strings.TraySyncNow, sync));
        commands.Add(new NotifierCommand(Strings.TraySettings, settings));
        commands.Add(new NotifierCommand(Strings.TrayUpdates, updates));
        commands.Add(new NotifierCommand(Strings.TrayExit, exit));

        return commands;
    }

    /// <summary>
    /// Fills the tray's menu, as it is about to be shown.
    /// </summary>
    /// <remarks>
    /// Built at that moment rather than kept up to date: the views it offers follow what the user
    /// has been doing, and rewriting the menu on a timer would either show something stale or move
    /// the entries under the pointer of somebody reading them.
    /// </remarks>
    private void BuildTrayMenu()
    {
        _shell.Notifier.SetCommands(TrayCommands(
            _presenter.RecentViews,
            () => OnUi(RestoreWindow),
            () => OnUi(() => Guarded(QuickAdd.Summon)),
            () => _scheduler.RequestNow(),
            () => OnUi(() => UnlessModal(() => Guarded(OpenSettings))),
            () => OnUi(() => UnlessModal(() => _ = CheckForUpdatesAsync())),
            () => OnUi(() => UnlessModal(Exit)),
            key => OnUi(() => UnlessModal(() => Guarded(() => OpenFromTray(key))))));
    }

    /// <summary>
    /// Runs something the tray asked for, unless one of the window's dialogs is up, in which case
    /// that dialog is brought forward instead.
    /// </summary>
    /// <remarks>
    /// The tray's menu still works while a dialog has the window, and what it offers doesn't wait:
    /// a second Settings opened over the first, a view changed under a dialog about a task in it,
    /// or the window closed out from under a dialog that then went on to write to it.
    /// </remarks>
    /// <param name="action">What was asked for</param>
    private static void UnlessModal(Action action)
    {
        if (OpenDialog() is { } dialog)
        {
            dialog.Activate();
            return;
        }

        action();
    }

    /// <summary>The dialog the window is waiting on, or null when there isn't one.</summary>
    private static Form? OpenDialog()
        => Application.OpenForms.OfType<Form>().FirstOrDefault(f => f is { Modal: true, Visible: true });

    /// <summary>Opens the window on a view the tray offered.</summary>
    /// <param name="key">The sidebar key of the view to open</param>
    private void OpenFromTray(string key)
    {
        FlushSearch();
        if (_presenter.SelectByKey(key))
        {
            _sidebarKey = key;
            Highlight();
        }

        RestoreWindow();
    }

    private void Exit()
    {
        _exiting = true;
        Close();
        Application.Exit();
    }

    /// <summary>
    /// Asks for a new token once Todoist has turned the last one away, and goes on with it.
    /// </summary>
    /// <remarks>
    /// The same account's token is taken in place, and what was held is sent. Another account's is
    /// a sign-out followed by a sign-in, so after asking it closes the window the way signing out
    /// does, and the switch is made once the sync loop has stopped.
    /// </remarks>
    private void Reconnect()
    {
        if (_shell.Auth is not { } auth || !_presenter.ReconnectNeeded)
            return;

        using var dialog = new TokenEntryForm(auth, reconnecting: true);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Accepted is not { } check)
            return;

        if (_presenter.IsSameAccount(check.UserId))
        {
            _presenter.Reconnect(check.Token, check.UserId);

            // Whatever description was kept back for want of a token goes in with the sync it sets off.
            SaveDescription();
            _scheduler.RequestNow();
            return;
        }

        // The same reason as signing out: a transfer finishing after the wipe would write the last
        // account's file into the next one's cache.
        if (_transfer is not null)
        {
            MessageBox.Show(
                this,
                Strings.TransferBeforeReconnect,
                "Termyn",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (!Confirm(_presenter.SwitchAccountQuestion(check.UserId)))
            return;

        SwitchTo = check;
        SignedOut = true;
        _exiting = true;
        Close();
    }

    /// <summary>
    /// Asks, then closes the window so the account can be forgotten and the token asked for again.
    /// </summary>
    /// <remarks>
    /// Doesn't end the application the way <see cref="Exit"/> does: the process carries on to the
    /// first-run dialog, which is what signing out leads to.
    /// </remarks>
    private void SignOut()
    {
        // A download could land in the attachment cache after it had been emptied, and either
        // transfer finishes by writing to this window after it has gone. Stopping one is a keypress
        // away, so it's the user's call rather than something to do behind their back.
        if (_transfer is not null)
        {
            MessageBox.Show(
                this,
                Strings.TransferBeforeSignOut,
                "Termyn",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        // Before asking, so a description still being typed is counted among what would be lost
        // rather than queued behind the question and wiped without a mention.
        SaveDescription();

        if (!Confirm(_presenter.SignOutQuestion()))
            return;

        SignedOut = true;
        _exiting = true;
        Close();
    }

    /// <summary>Takes the global hotkey.</summary>
    /// <returns>What to tell the user, or null when there is nothing worth saying.</returns>
    private string? RegisterHotkey(bool announce) => RegisterHotkey(_settings, announce);

    /// <param name="settings">The settings to take it from, which may not be in force yet</param>
    /// <param name="announce">Whether to say so when it worked</param>
    private string? RegisterHotkey(AppSettings settings, bool announce)
    {
        if (!settings.HotkeyEnabled)
        {
            _shell.Hotkey.Unregister();
            return announce ? Strings.HotkeyNone : null;
        }

        var binding = settings.HotkeyBinding;
        if (_shell.Hotkey.Register(binding))
            return announce ? string.Format(CultureInfo.CurrentCulture, Strings.HotkeyIs, binding) : null;

        // Silence here would leave the user pressing a key that does nothing, with no way to tell
        // that something else on the machine already owns it. Said whether or not this was a change.
        return string.Format(CultureInfo.CurrentCulture, Strings.HotkeyTaken, binding);
    }

    /// <summary>
    /// Asks whether a newer Termyn has been published, and offers to open its page.
    /// </summary>
    /// <remarks>
    /// Manual, as the spec has it for v1: nothing checks on a timer, nothing downloads, and nothing
    /// about the account leaves the machine — this is a GET for a version number.
    /// </remarks>
    private async Task CheckForUpdatesAsync()
    {
        _status.Text = Strings.UpdatesChecking;

        await GuardedAsync(async () =>
        {
            var advice = (await _shell.Updates.LatestAsync(_cts.Token)).Advise(AppVersion.Current);

            if (IsDisposed)
                return;

            _status.Text = advice.Message;

            // Nothing to open means nothing to ask about — there is no update, or we never found
            // out. The status bar has said so, but only if there is a window to say it on: launched
            // with --tray, or closed to the tray, this was invoked from a menu attached to nothing
            // the user can see, and the commonest answer of all — "you're on the latest" — would
            // leave the menu item looking broken.
            if (advice.OpenUrl is not { } url)
            {
                if (!Visible || WindowState == FormWindowState.Minimized)
                    MessageBox.Show(advice.Message, "Termyn", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var answer = MessageBox.Show(
                Visible ? this : null,
                string.Format(CultureInfo.CurrentCulture, Strings.UpdatesOpenPrompt, advice.Message),
                "Termyn",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information);

            if (answer == DialogResult.OK && !AppVersion.OpenLink(url))
                _status.Text = Strings.UpdatesOpenFailed;
        });
    }

    private void ShowAbout()
        => AboutBox.Show(this, _shell.Paths, message => _status.Text = message);

    /// <summary>True while the settings dialog is up, so a second can't be opened over it.</summary>
    private bool _inSettings;

    private void OpenSettings()
    {
        if (_inSettings)
            return;

        _inSettings = true;
        try
        {
            if (SettingsForm.Edit(this, _settings, _theme, _presenter.ClearDownloads) is { } amended)
                ApplySettings(amended);
        }
        finally
        {
            _inSettings = false;
        }
    }

    /// <summary>
    /// Puts settings the dialog has just saved into effect, and writes them.
    /// </summary>
    /// <remarks>Internal so a test can save settings without a dialog to press Save on.</remarks>
    /// <param name="amended">The settings as the dialog handed them back</param>
    internal void ApplySettings(AppSettings amended)
    {
        var themeChanged = amended.Theme != _settings.Theme;

        // Against the theme on screen, which is the one the window was built in, rather than the
        // last one saved. Going back to it needs no restart, and nor does a choice that comes out
        // the same: System on a dark desktop is Dark.
        var themePending = Theme.Resolve(amended.Theme) != _theme;

        var hotkeyChanged = amended.HotkeyEnabled != _settings.HotkeyEnabled
                            || amended.HotkeyBinding != _settings.HotkeyBinding;
        var cadenceChanged = amended.SyncMode != _settings.SyncMode
                             || amended.ClampedInterval != _settings.ClampedInterval;
        var cacheChanged = amended.AttachmentCache != _settings.AttachmentCache;

        // Collected rather than each written straight to the label: four of these can happen in one
        // save, and the last to run used to be the only one the user saw — including the one saying
        // their launch-at-login change had been refused and quietly put back.
        var notices = new List<string>();

        if (amended.LaunchAtLogin != _settings.LaunchAtLogin && !_shell.AutoStart.SetEnabled(amended.LaunchAtLogin))
        {
            // Left where it was rather than saved as a wish the OS didn't grant.
            amended = amended with { LaunchAtLogin = _settings.LaunchAtLogin };
            notices.Add(Strings.NoticeLaunchAtLogin);
        }

        // Before the settings are replaced, since a refusal decides which binding gets saved.
        string? hotkeyNotice = null;
        if (hotkeyChanged)
        {
            // Cleared either way: whatever it said is about the binding that has just been replaced.
            _hotkeyNotice = null;
            var working = _shell.Hotkey.Current;
            hotkeyNotice = RegisterHotkey(amended, announce: true);

            // Refused, with the binding from before still held. That one is what the key does, so
            // it's what is saved, rather than a combination that would be refused again next start.
            if (amended.HotkeyEnabled && working is { } kept && _shell.Hotkey.Current == kept && kept != amended.HotkeyBinding)
            {
                hotkeyNotice = string.Format(CultureInfo.CurrentCulture, Strings.HotkeyTakenKept, amended.HotkeyBinding, kept);
                amended = amended with { Hotkey = kept.ToString() };
            }
        }

        _settings = amended;
        _outline.PriorityTips = _settings.ShowPriorityTips;
        _outline.PriorityNumbers = _settings.ShowPriorityNumbers;

        if (hotkeyNotice is not null)
            notices.Add(hotkeyNotice);

        if (cadenceChanged)
            notices.Add(Strings.NoticeSyncCadence);

        // Straight away rather than at the next start: tightening the caps and then finding the
        // cache still over them until tomorrow is not what the setting appears to promise.
        // Compared before the settings were replaced, like the rest: by now the two are the same.
        if (cacheChanged)
            _presenter.SetDownloadLimits(amended.AttachmentCache);

        // Saved last, so the hotkey is applied even when the file can't be written.
        //
        // A new theme isn't painted on. What Windows draws — the tab headers, scrollbars, menus, the
        // title bar and the sidebar tree's own look — takes the framework's colour mode, which is
        // only read as the first window is made, so repainting the rest left the window half in
        // each. It's said to be coming once it's on disk, since the next start reads it from there.
        var saved = SaveViewState();
        if (!saved)
            notices.Add(Strings.NoticeSettingsNotSaved);
        else if (themePending)
            notices.Insert(0, Strings.NoticeThemeAtNextStart);

        // With nothing to say after going back to the theme on screen, what was said about the
        // other one is put right rather than left standing.
        if (notices.Count > 0)
            _status.Text = string.Join("  ·  ", notices);
        else if (themeChanged)
            RenderStatus();

        // Only once it's on disk, since the next copy reads the theme from there. A file that
        // couldn't be written would restart into the same theme. Asked only when the theme has just
        // changed, so saving something else meanwhile doesn't ask again.
        if (themeChanged && themePending && saved)
            OfferRestart();
    }

    /// <summary>
    /// Asks whether to restart now for the new theme, and closes the window to do it if so.
    /// </summary>
    /// <remarks>
    /// Not offered while a file is on its way, which closing would cut off. The status bar already
    /// says the theme comes in at the next start, which is true either way.
    /// </remarks>
    private void OfferRestart()
    {
        if (_transfer is not null)
            return;

        if (!(AskToRestart ?? AskUserToRestart)())
            return;

        RestartRequested = true;
        _exiting = true;
        Close();
    }

    /// <summary>
    /// Asks whether to restart for a new theme. A property so a test can answer without a box
    /// appearing; null, as the window leaves it, asks the user.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? AskToRestart { get; set; }

    /// <summary>Puts the restart question to the user.</summary>
    /// <returns>True when they chose to restart now</returns>
    private bool AskUserToRestart()
    {
        var restart = new TaskDialogButton(Strings.ThemeRestartNow);
        var page = new TaskDialogPage
        {
            Caption = "Termyn",
            Heading = Strings.ThemeRestartHeading,
            Text = Strings.ThemeRestartText,
            Icon = TaskDialogIcon.Information,
            AllowCancel = true,
            Buttons = { restart, new TaskDialogButton(Strings.ThemeRestartLater) },
        };

        return TaskDialog.ShowDialog(this, page, TaskDialogStartupLocation.CenterOwner) == restart;
    }

    /// <summary>Paints the window's theme onto everything Termyn draws itself.</summary>
    /// <remarks>
    /// Only the colours. Loading publishes and renders a moment later anyway, and rendering the
    /// whole outline twice before the window is even up is time the user waits for.
    /// </remarks>
    private void ApplyTheme()
    {
        _theme.Apply(this);
        _outline.Theme = _theme;
        _rendered.Theme = _theme;
        _description.Theme = _theme;
        _descriptionFrame.Theme = _theme;
        _descriptionBar.Theme = _theme;
        _comments.Theme = _theme;
        _panelHeader.Theme = _theme;

        // Its cross is quiet at rest and lit under the pointer, so it wants the palette rather
        // than one colour out of it.
        _search.Theme = _theme;
        _viewHeader.Theme = _theme;

        _sidebar.BackColor = _theme.Background;
        _sidebar.MarkColour = _theme.Accent;
        _outline.BackColor = _theme.Panel;

        // The mark is a theme colour, and the headers' colours are set per node as the tree is built.
        MarkSidebarSelection();
        _renderedSidebar = null;
        Invalidate(invalidateChildren: true);
    }

    // ---- View state ----------------------------------------------------------------------------

    private void RestoreViewState(ViewState state)
    {
        // What isn't saved is sized for the screen the window opens on: the one under the pointer,
        // which is where a window with no owner is centred. At that screen's scale, asked of Windows,
        // since the window itself only knows the scale of the screen the app started on.
        var screen = Screen.FromPoint(MousePosition).WorkingArea;
        var dpi = ScreenScale.At(MousePosition) ?? DeviceDpi;

        var (leastWidth, leastHeight) = StartupLayout.Minimum(dpi, screen.Width, screen.Height);
        MinimumSize = new Size(leastWidth, leastHeight);

        // Only remembered here. The splitters are set once the window has a size to divide, which
        // is not yet: before it is parented a SplitContainer clamps every distance it is given
        // against its own default and quietly sticks there.
        //
        // At 100%. A figure saved before they were is taken as one too: what scale it was saved at
        // can't be known, and 100% is the commonest answer.
        _descriptionHeight = state.DescriptionHeight ?? StartupLayout.DescriptionHeight;

        // _adjustingPanels is still true here, so the layout this sets off doesn't record the
        // container's unparented default over what has just been read.
        _detail.Panel2Collapsed = !state.ShowDescription;

        // Outer bounds throughout, matching what CurrentViewState saves. Saving the outer size and
        // restoring it as the client size grew the window by the frame on every maximise-and-exit
        // cycle, compounding until it walked off the screen.
        var (width, height) = StartupLayout.Window(dpi, screen.Width, screen.Height);
        var size = new Size(
            Math.Max(state.WindowWidth ?? width, MinimumSize.Width),
            Math.Max(state.WindowHeight ?? height, MinimumSize.Height));

        if (state is { WindowX: { } x, WindowY: { } y })
        {
            var bounds = new Rectangle(new Point(x, y), size);

            // A monitor that has since been unplugged would otherwise put the window out of reach.
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds)))
            {
                StartPosition = FormStartPosition.Manual;
                Location = bounds.Location;
            }
        }

        Size = size;
        if (state.Maximized)
            WindowState = FormWindowState.Maximized;

        // Given to the presenter, not just to the tree: highlighting the saved row while the outline
        // showed Today was the opposite of remembering where the user was. It falls back to Today
        // when the view has gone, and the tree takes whatever it settled on.
        _presenter.RestoreView(state.SelectedKey);
        _sidebarKey = _presenter.SelectedKey;

        // By name, so a column added since they were saved keeps its default. Laid out once the
        // window is on its screen and has a size to give the outline.
        _savedColumns.Clear();
        _foreignWidths.Clear();
        foreach (var (name, saved) in state.ColumnWidths)
        {
            if (OutlineColumns.Named(name) is { } column) _savedColumns[column] = saved;
            else _foreignWidths[name] = saved;
        }

        _savedShown = OutlineColumns.Shown(state.ShownColumns);

        _restoreCollapsed = state.CollapsedKeys.Count > 0
            ? state.CollapsedKeys.ToHashSet(StringComparer.Ordinal)
            : null;

        // Straight to the presenter rather than held like the sidebar's: which rows exist is its
        // answer, so it needs these before it works the outline out rather than after.
        _presenter.RestoreCollapsed(state.CollapsedTasks);
        _presenter.SetGroupBySection(state.GroupBySection);
        _presenter.RestoreGroupedViews(state.GroupedViews);
        _presenter.RestoreSubtaskViews(state.SubtaskViews);
    }

    /// <summary>A size in the window's display pixels as it would be at 100%, which is how sizes are saved.</summary>
    /// <param name="pixels">The size on the window's display</param>
    /// <returns>The size at 100%</returns>
    private int AtHundred(int pixels) => (int)Math.Round(pixels * 96.0 / DeviceDpi);

    /// <summary>A size at 100% as it is at the window's display scale.</summary>
    /// <param name="logical">The size at 100%</param>
    /// <returns>The size in the display's pixels</returns>
    private int AtScale(int logical) => StartupLayout.Scaled(logical, DeviceDpi);

    /// <summary>Sets the space round the search box for the screen the window's on.</summary>
    private void PadSearch() => _searchHolder.Padding = SearchPaddingAt(DeviceDpi);

    /// <summary>How tall the status line is at 100%.</summary>
    internal const int StatusHeight = 24;

    /// <summary>
    /// Sizes the strips of a fixed height for a display's scale: the line above the outline and its
    /// buttons, the line naming what the panel's about, and the status line.
    /// </summary>
    /// <remarks>
    /// The text in each grows with the display's scale whether or not this is done, so a strip left
    /// at its 100% height cuts the bottoms off the letters on any screen scaled past that. Internal
    /// so a test can size them for a scale the machine it runs on hasn't got.
    /// </remarks>
    /// <param name="dpi">The display's dots per inch, which is 96 at 100%</param>
    internal void SizeStrips(int dpi)
    {
        _viewHeader.ScaleTo(dpi);
        _panelHeader.Height = StartupLayout.Scaled(DetailHeader.LogicalHeight, dpi);
        _descriptionBar.ScaleTo(dpi);
        _descriptionFrame.ScaleTo(dpi);
        _status.Height = StartupLayout.Scaled(StatusHeight, dpi);
    }

    /// <summary>
    /// Sizes the search box's padding and the strips of a fixed height again once the window knows
    /// which screen it's on.
    /// </summary>
    /// <remarks>
    /// Before its handle exists a window reports the scale of the screen the app started on, so the
    /// sizes set while it's built can be for the wrong one.
    /// </remarks>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        PadSearch();
        SizeStrips(DeviceDpi);
        _sidebar.Indent = StartupLayout.Scaled(SidebarIndent, DeviceDpi);
    }

    /// <summary>Sizes the same again for a screen of another scale.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        PadSearch();
        SizeStrips(e.DeviceDpiNew);
        _sidebar.Indent = StartupLayout.Scaled(SidebarIndent, e.DeviceDpiNew);
    }

    /// <summary>
    /// How far in each level of the sidebar sits at 100%. The tree takes it in pixels, so it's
    /// scaled for the screen the window's on rather than left a 100% screen's width everywhere.
    /// </summary>
    private const int SidebarIndent = 14;

    private ViewState CurrentViewState()
    {
        // The restored bounds, not the current ones, when maximised or minimised: those report the
        // maximised frame, which would become the window's size the next time it was un-maximised.
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;

        return new ViewState
        {
            SelectedKey = _sidebarKey,
            CollapsedKeys = CollapsedKeys().ToList(),
            CollapsedTasks = _presenter.CollapsedTasks,
            ColumnWidths = _foreignWidths
                .Concat(_outline.ColumnWidths.Select(c => KeyValuePair.Create(c.Key.ToString(), AtHundred(c.Value))))
                .ToDictionary(c => c.Key, c => c.Value),
            ShownColumns = OutlineColumns.Saved(_outline.ShownColumns),
            SidebarWidth = AtHundred(_split.SplitterDistance),
            ShowDescription = !_detail.Panel2Collapsed,
            GroupBySection = _presenter.GroupBySection,
            GroupedViews = _presenter.GroupedViews,
            SubtaskViews = _presenter.SubtaskViews,
            DescriptionHeight = _descriptionHeight,
            WindowX = bounds.X,
            WindowY = bounds.Y,
            WindowWidth = bounds.Width,
            WindowHeight = bounds.Height,
            Maximized = WindowState == FormWindowState.Maximized,
        };
    }

    /// <summary>Writes the settings and the current window state.</summary>
    /// <returns>False when the file couldn't be written.</returns>
    private bool SaveViewState()
    {
        var view = CurrentViewState();
        _settings = _settings with { View = SignedOut ? view.WithoutAccount() : view };
        return _shell.Store.Save(_settings);
    }

    /// <summary>
    /// Writes the view on screen to the settings as soon as it changes, rather than only when the
    /// window closes.
    /// </summary>
    /// <remarks>
    /// A process ended without closing its window — from the debugger, or Task Manager — never gets
    /// that far, and came back on whatever view it had been on the time before. Only the key goes
    /// in: the rest of the window's state is still written on the way out.
    /// </remarks>
    private void SaveSelectedView()
    {
        // The presenter's key rather than the tree's. This runs in the render that opening a view
        // sets off, and the tray and Ctrl+↑/↓ only copy the key across to the tree once it's over.
        var key = _presenter.SelectedKey;
        if (SignedOut || key == (_settings.View.SelectedKey ?? ViewSelection.Default.Key))
            return;

        _settings = _settings with { View = _settings.View with { SelectedKey = key } };
        _shell.Store.Save(_settings);
    }

    /// <summary>
    /// Hides or shows what is filed under a task, leaving the selection somewhere it can be seen.
    /// </summary>
    /// <remarks>
    /// Folding over the selected task takes its row off the list, and the panel beside it empties —
    /// so a glance at what is underneath something else would lose the user's place. The task that
    /// was folded is what they were pointing at, so that is where the selection goes instead.
    /// </remarks>
    /// <param name="id">The task whose sub-tasks are being hidden or shown</param>
    /// <param name="collapsed">True to hide them, false to show them again</param>
    private void Collapse(string id, bool collapsed)
        => Folding(() => _presenter.SetCollapsed(id, collapsed));

    /// <summary>
    /// Folds or unfolds every task in the view at once, from the View menu or the buttons above the
    /// outline.
    /// </summary>
    /// <param name="collapsed">True to put them all away, false to open them all up</param>
    private void FoldAll(bool collapsed) => Folding(() => _presenter.FoldAll(collapsed));

    /// <summary>
    /// Folds something, or stops showing sub-tasks, and leaves the selection somewhere it can still be
    /// seen.
    /// </summary>
    /// <remarks>
    /// A fold that closes over the selected task takes its row off the list, and the panel beside
    /// it empties — so a glance at what is under something else, or a collapse-all, would lose the
    /// user's place. It goes to the nearest task still on screen that the selected one was folded
    /// into, which is where they were looking.
    ///
    /// The rows are republished from inside the fold and the list has taken them by the time it
    /// returns, so the selection read here is the one the fold left behind.
    ///
    /// Several selected are left alone while any of them is still on screen. Folded away together,
    /// they go to the place the first of them was folded into.
    /// </remarks>
    /// <param name="fold">What to carry out, answering whether it changed anything</param>
    private void Folding(Func<bool> fold)
    {
        var was = _outline.SelectedIds;
        var copy = _outline.SelectedCopy;

        if (!fold() || was.Count == 0 || _outline.SelectedRows.Count > 0) return;

        // The same copy of it, where it's listed under more than one label: what was folded away went
        // with its parent to each of them.
        if (_presenter.NearestShown(was[0]) is { } instead) _outline.SelectId(instead, copy);
    }

    // ---- Rendering -----------------------------------------------------------------------------

    private void OnRowsChanged() => OnUi(Render);

    /// <summary>
    /// Only the status moved. Kept apart from a full render so a sync starting and finishing doesn't
    /// rebuild the outline twice, and doesn't disturb a row being renamed.
    /// </summary>
    private void OnStatusChanged() => OnUi(RenderStatus);

    private void RenderStatus()
    {
        if (IsDisposed)
            return;

        if (_presenter.ReconnectNeeded)
        {
            _status.Text = ReconnectMessage;
            _status.ForeColor = Theme.ForPriority(Priority.P1);
            _status.Cursor = Cursors.Hand;
            return;
        }

        // Ahead of the hotkey's notice, and sticky for the same reason: this one says something was
        // lost, and the sync that follows the first render would otherwise replace it unseen.
        if (_cacheNotice is { } cacheNotice)
        {
            _status.Text = cacheNotice;
            _status.ForeColor = _theme.Accent;
            return;
        }

        // Held until the hotkey is next set, rather than shown once: the first render runs before
        // any paint, and the sync that immediately follows would replace it unseen.
        if (_hotkeyNotice is { } notice)
        {
            _status.Text = notice;
            _status.ForeColor = _theme.Accent;
            return;
        }

        _status.Text = _presenter.Status;

        // Coloured by state, which is why the presenter hands back a status rather than a sentence:
        // offline, waiting and reconnect are worth noticing, and everything else is not.
        _status.ForeColor = _presenter.SyncStatus.State switch
        {
            SyncState.Offline or SyncState.Refused or SyncState.Paused or SyncState.WaitingForToken => _theme.Accent,
            SyncState.ReconnectNeeded => Theme.ForPriority(Priority.P1),
            _ => _theme.Muted,
        };

        // Only a target while there is something behind it, so the pointer doesn't promise a window
        // that never opens.
        _status.Cursor = _presenter.SyncStatus.Failed > 0 ? Cursors.Hand : Cursors.Default;
    }

    /// <summary>
    /// Shows the writes the server refused, so they can be read and let go.
    /// </summary>
    /// <remarks>
    /// The count in the status bar is the only sign of these, and until this it was the only thing
    /// there was: a "1 failed" that named nothing and lasted for good.
    /// </remarks>
    private void ShowFailures()
        => FailedChangesForm.Show(this, _theme, () => _presenter.FailedChanges, _presenter.DismissFailure);

    private void Render()
    {
        // A background sync must not wipe the row the user is currently renaming.
        if (IsDisposed || _editingId is not null)
            return;

        RenderSidebar();
        SaveSelectedView();
        RenderCrumbs();

        // The box follows the presenter rather than leading it. Opening a view drops the search,
        // and the words that were typed have to go with it — left up they would sit there filtering
        // nothing. Assigning what is already there raises nothing, so on every other render this is
        // a comparison.
        //
        // Not while a search is still waiting to be sent, though: the presenter is a few letters
        // behind the box then, and catching up would take the letters back off it.
        if (!_searchIdle.Enabled)
        {
            _syncingSearch = true;
            try
            {
                _search.Text = _presenter.SearchQuery;
            }
            finally
            {
                _syncingSearch = false;
            }
        }

        // Before the rows, so the header's arrow and the order beneath it are put up together.
        _outline.Ordering = _presenter.Sort;
        // Before the rows, so the first paint after a sync already knows what the labels look like.
        // Converted here, once a sync, rather than on every paint. The presenter's map already has
        // one entry a name, however it's cased, so this can't meet the same key twice.
        _outline.LabelColours = _presenter.LabelColours.ToDictionary(
            l => l.Key,
            l => Theme.ToColor(l.Value),
            StringComparer.OrdinalIgnoreCase);

        var follows = _follows;
        _outline.Rows = _presenter.Rows;

        // After the rows, which is what decides whether the selected task is still there. Only if
        // taking them didn't already: a selection that moved has been followed on the way.
        if (_follows == follows)
            FollowSelection();

        // After the rows as well: whether there's anything left to fold or unfold is read off them.
        // Every fold republishes the rows, so this is the one place that needs to ask.
        _viewHeader.Render(ToolsContext());
        RenderStatus();
        RenderUnsupported();
        RenderTray();

        // Only while something ticked off is still on the list, so an idle window ticks nothing.
        _tickedIdle.Enabled = _presenter.Lingering;
    }

    /// <summary>
    /// Keeps the tray icon in step: the count it badges is today's, which the sidebar has already
    /// worked out as part of the same pass.
    /// </summary>
    private void RenderTray()
    {
        if (!_trayReady)
            return;

        var today = _presenter.DueToday;

        var tooltip = today == 0
            ? Strings.TrayNothingDue
            : Plurals.Format(Strings.ResourceManager, nameof(Strings.TrayDue_Other), today);

        _shell.Notifier.SetStatus(tooltip, today);
    }

    private void RenderUnsupported()
    {
        if (_presenter.UnsupportedFilter is not { } unreadable)
        {
            _unsupported.Visible = false;
            return;
        }

        // A bare newline, and the offset found rather than counted back from the end: a link label
        // measures its link into text with the carriage returns already gone, so a \r\n separator
        // put the start one character late and left the O of Open outside the link.
        var link = Strings.UnreadableFilterLink;
        var text = string.Format(CultureInfo.CurrentCulture, Strings.UnreadableFilter, unreadable.Query) + "\n" + link;

        _unsupported.Text = text;
        _unsupported.LinkArea = new LinkArea(text.LastIndexOf(link, StringComparison.Ordinal), link.Length);
        _unsupported.Visible = true;

        FitUnsupported();
    }

    /// <summary>Sizes the notice to the text it is carrying.</summary>
    private void FitUnsupported()
        => _unsupported.Height = NoticeHeight(
            _unsupported.Text,
            _unsupported.Font,
            _unsupported.ClientSize.Width,
            _unsupported.Padding);

    /// <summary>
    /// How tall the notice has to be for all of its text to show at a given width.
    /// </summary>
    /// <remarks>
    /// It was a fixed forty pixels, which is two lines at the font it was written against and one
    /// and a bit at anything larger — so the way out of the filter it was refusing was cut in half.
    /// The query it names runs to eighty characters and the window is resizable, so the number of
    /// lines isn't something a constant in the constructor can know.
    /// </remarks>
    /// <param name="text">What the notice says</param>
    /// <param name="font">The font it says it in</param>
    /// <param name="width">How wide the notice is</param>
    /// <param name="padding">The room it keeps around the text</param>
    /// <returns>The height in pixels</returns>
    internal static int NoticeHeight(string text, Font font, int width, Padding padding)
    {
        // Never nothing: a control measured before it has been laid out has no width yet, and a
        // wrap width of zero measures every word onto a line of its own.
        var room = Math.Max(1, width - padding.Horizontal);
        var wrapped = TextRenderer.MeasureText(text, font, new Size(room, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);

        return wrapped.Height + padding.Vertical;
    }

    /// <summary>Opens the filter the notice is about, in the app that can read it.</summary>
    /// <remarks>
    /// The filter itself, not the page listing all of them. It used to be the list, which left the
    /// user to find again the one they had just clicked.
    /// </remarks>
    private void OpenTodoist()
    {
        if (_presenter.UnsupportedFilter is not { } unreadable)
            return;

        Guarded(() => AppVersion.OpenLink(unreadable.Link));
    }

    private void RenderSidebar()
    {
        // Nothing the tree shows has changed — a search keystroke, or a click, which republishes
        // the same rows because nothing in the sidebar depends on which one is selected. Identity
        // only answers the cheapest case: a publish builds a fresh list every time, so the contents
        // are what has to be compared. Rebuilding a tree that already matches is what made clicking
        // a row jump the scroll — clearing the nodes drops the view to the top, and the selection
        // that follows scrolls back down to the row that was clicked.
        // Read once. A sync can publish from its own thread between two reads, and the tree would
        // then be built from a different list than the one compared and remembered.
        var sidebar = _presenter.Sidebar;

        if (_renderedSidebar is { } rendered
            && (ReferenceEquals(rendered, sidebar) || rendered.SequenceEqual(sidebar)))
        {
            return;
        }

        // Where the tree is scrolled to and what it's sitting on, so a rebuild that doesn't move
        // the selection — a sync changing a count, say — doesn't move the viewport either.
        var top = SidebarKeyOf(_sidebar.TopNode);
        var selected = SidebarKeyOf(_sidebar.SelectedNode);

        _renderedSidebar = sidebar;
        _syncingSidebar = true;
        try
        {
            // Remember which branches are closed; the rebuild would otherwise reopen them. On the
            // first render there is nothing to read yet, so the saved set stands in.
            var collapsed = _restoreCollapsed ?? CollapsedKeys();
            _restoreCollapsed = null;

            _sidebar.BeginUpdate();
            _sidebar.Nodes.Clear();

            // The presenter hands back a flattened tree; rebuild the nesting from each row's depth.
            var parents = new Dictionary<int, TreeNode>();
            foreach (var node in sidebar)
            {
                var label = node.Count > 0 ? $"{node.Label}  ({node.Count})" : node.Label;
                var tree = new TreeNode(label) { Tag = node };

                if (node.Kind == SidebarKind.Header)
                {
                    tree.NodeFont = _headerFont;
                    tree.ForeColor = _theme.Muted;
                }

                // Quiet like a heading, since it isn't a view either, but not as loud as one.
                if (node.Kind == SidebarKind.Folder) tree.ForeColor = _theme.Muted;

                if (node.Depth > 0 && parents.TryGetValue(node.Depth - 1, out var parent))
                    parent.Nodes.Add(tree);
                else
                    _sidebar.Nodes.Add(tree);

                parents[node.Depth] = tree;

                // Match the exact row that was clicked: a favourited project appears twice.
                if (node.Key == _sidebarKey)
                    _sidebar.SelectedNode = tree;
            }

            _sidebar.ExpandAll();
            Recollapse(_sidebar.Nodes, collapsed);

            // The selected row may have gone — deleted here, removed by a sync, or renamed by the
            // server. Fall back to whatever the presenter is actually showing rather than
            // highlighting nothing: its row, which keeps the Favourites copy of a project that was
            // opened from there.
            if (_sidebar.SelectedNode is null)
            {
                _sidebarKey = _presenter.SelectedKey;
                _sidebar.SelectedNode = FindByKey(_sidebar.Nodes, _sidebarKey);
            }
        }
        finally
        {
            _sidebar.EndUpdate();
            _syncingSidebar = false;
        }

        // The nodes were all replaced, so whatever was marked is no longer in the tree.
        _markedRow = null;
        MarkSidebarSelection();

        // After EndUpdate, not inside it: with redraw suppressed the control doesn't scroll where
        // it's told. Only when the selection stayed put — if it moved, it has already scrolled
        // itself into view and that is where the user should be looking.
        if (top is not null
            && selected == SidebarKeyOf(_sidebar.SelectedNode)
            && FindByKey(_sidebar.Nodes, top) is { } was)
        {
            _sidebar.TopNode = was;
        }
    }

    private static string? SidebarKeyOf(TreeNode? node) => (node?.Tag as SidebarNode)?.Key;

    /// <summary>
    /// Makes the headings' bold font again from the tree's own, once that has changed.
    /// </summary>
    /// <remarks>
    /// Made once, the headings stayed at the size the window opened at: on a screen of another
    /// scale they were a size apart from every row under them.
    /// </remarks>
    private void RebuildHeaderFont()
    {
        var was = _headerFont;
        _headerFont = new Font(_sidebar.Font, FontStyle.Bold);

        foreach (var node in Flatten(_sidebar.Nodes))
        {
            if (node.Tag is SidebarNode { Kind: SidebarKind.Header })
                node.NodeFont = _headerFont;
        }

        // Only once nothing in the tree is drawn with it.
        was?.Dispose();
    }

    private HashSet<string> CollapsedKeys()
    {
        var collapsed = new HashSet<string>(StringComparer.Ordinal);
        Walk(_sidebar.Nodes);
        return collapsed;

        void Walk(TreeNodeCollection nodes)
        {
            foreach (TreeNode node in nodes)
            {
                if (node is { IsExpanded: false, Nodes.Count: > 0 } && node.Tag is SidebarNode tagged)
                    collapsed.Add(tagged.Key);
                Walk(node.Nodes);
            }
        }
    }

    private static void Recollapse(TreeNodeCollection nodes, HashSet<string> collapsed)
    {
        foreach (TreeNode node in nodes)
        {
            Recollapse(node.Nodes, collapsed);
            if (node.Tag is SidebarNode tagged && collapsed.Contains(tagged.Key))
                node.Collapse();
        }
    }

    /// <summary>
    /// The sidebar row whose view is on screen, which a heading or a folder being selected doesn't
    /// change. Folding one selects it too, when the open view's row is inside.
    /// </summary>
    /// <param name="selected">The row selected, or null for none</param>
    /// <returns>That row if it opens, and the open view's if it doesn't</returns>
    private SidebarNode? ViewRow(SidebarNode? selected)
        => selected is { Opens: false } ? FindByKey(_sidebar.Nodes, _sidebarKey)?.Tag as SidebarNode : selected;

    private static TreeNode? FindByKey(TreeNodeCollection nodes, string key)
    {
        foreach (TreeNode node in nodes)
        {
            if (node.Tag is SidebarNode tagged && tagged.Key == key)
                return node;
            if (FindByKey(node.Nodes, key) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>
    /// A background sync threw. Routed through the same reporting as everything else, so a
    /// cancellation raised inside a sync is swallowed here too rather than painted as a failure.
    /// </summary>
    private void OnSyncFailed(Exception ex) => OnUi(() => Report(ex, background: true));

    // ---- Navigation ----------------------------------------------------------------------------

    /// <summary>What the path separates its steps with, and what the steps are measured around.</summary>
    private const string CrumbSeparator = "  /  ";

    /// <summary>
    /// Writes the path to the current view, every step but the last one a way back up to it.
    /// </summary>
    /// <remarks>
    /// Cleared after the text is set and not before: assigning Text gives a LinkLabel a fresh link
    /// over the whole of it, so clearing first would leave the entire path underlined and every
    /// click on it going wherever the last link added happened to point.
    /// </remarks>
    private void RenderCrumbs()
    {
        var line = ViewPath.Line(_presenter.Breadcrumbs, CrumbSeparator);

        var crumbs = _viewHeader.Crumbs;
        crumbs.Text = line.Text;
        crumbs.Links.Clear();

        foreach (var link in line.Links)
            crumbs.Links.Add(link.Start, link.Length, link.Target);

        // Out of the tab order. With a link on it, it was a stop reached after the list though
        // it's drawn above it, and the tree goes to the same places anyway. Said here, after the
        // text and the links, since a LinkLabel decides for itself whether it's a stop as they
        // change, and a TabStop set once when it was made didn't last.
        crumbs.TabStop = false;
    }

    /// <summary>Hands the presenter what's in the search box.</summary>
    private void SendSearch()
    {
        _searchIdle.Stop();
        Guarded(() => _presenter.Search(_search.Text));
    }

    /// <summary>
    /// Sends a search still waiting on the typing to pause, ahead of opening another view.
    /// </summary>
    /// <remarks>
    /// Opening a view drops the search. One sent after it would put the words back over the view
    /// just opened, rather than being dropped with it.
    /// </remarks>
    private void FlushSearch()
    {
        if (_searchIdle.Enabled)
            SendSearch();
    }

    /// <summary>Whether a search is waiting on the typing to pause, for a test.</summary>
    internal bool SearchPending => _searchIdle.Enabled;

    /// <summary>
    /// Shortens the pause in the typing a description waits for before it saves, so a test
    /// needn't sit through the full five seconds.
    /// </summary>
    /// <param name="milliseconds">How long the typing has to stop for</param>
    internal void WaitBeforeSavingDescription(int milliseconds) => _saveIdle.Interval = milliseconds;

    private void OnCrumbClicked(object? sender, LinkLabelLinkClickedEventArgs e)
    {
        if (e.Link?.LinkData is ViewSelection target)
            GoTo(target);
    }

    private void OnSidebarSelect(object? sender, TreeViewEventArgs e)
    {
        if (_syncingSidebar || e.Node?.Tag is not SidebarNode node)
            return;

        // A group label or a folder isn't a view; leave the outline where it was.
        if (!node.Opens) return;

        _sidebarKey = node.Key;
        FlushSearch();

        // By key, not by selection: a favourited project is two rows, and telling the presenter only
        // which view to open would leave it believing the copy down in the tree was the one clicked.
        Guarded(() => _presenter.SelectByKey(node.Key));
    }

    /// <summary>
    /// Moves to the next or previous view — Ctrl+↑/↓ from anywhere in the window, so switching views
    /// doesn't need the sidebar to have focus first. The presenter owns which row is next, since it
    /// owns the sidebar's order.
    /// </summary>
    private void SwitchView(int offset)
    {
        FlushSearch();
        if (!_presenter.SelectAdjacent(offset))
            return;

        _sidebarKey = _presenter.SelectedKey;
        Highlight();
    }

    private void GoTo(ViewSelection selection)
    {
        FlushSearch();
        _sidebarKey = selection.Key;
        Guarded(() => _presenter.Select(selection));
        Highlight();
    }

    /// <summary>
    /// Moves the tree's highlight to the current row with the select handler suppressed, so
    /// navigating from the palette or a hotkey publishes once rather than twice.
    /// </summary>
    private void Highlight()
    {
        _syncingSidebar = true;
        try
        {
            _sidebar.SelectedNode = FindByKey(_sidebar.Nodes, _sidebarKey);
        }
        finally
        {
            _syncingSidebar = false;
        }

        MarkSidebarSelection();
    }

    /// <summary>How much room the dot takes from the text, beside the dot's own width, at 100%.</summary>
    private const int DotGap = 4;

    /// <summary>The largest a sidebar row's dot is drawn, at 100%.</summary>
    private const int DotSize = 8;

    /// <summary>
    /// How far past the arrow's room the dot starts.
    /// </summary>
    /// <remarks>
    /// The arrow is centred in its room, so it already has a little clear space on its right; this
    /// takes the dot far enough on that it reads as the row's and not as part of the arrow. Scaled
    /// with the display, since the arrow is.
    /// </remarks>
    private const int DotLead = 4;

    /// <summary>
    /// Draws a sidebar row: its arrow where it folds, its dot where it has one, and its name.
    /// </summary>
    /// <remarks>
    /// The arrow is the outline's, drawn here rather than left to the tree, whose own boxes didn't
    /// match it and which draws nothing at all for the headings: they're its top rows, and the tree
    /// only draws those an expander with lines running to them. Every row keeps the arrow's room
    /// whether or not it has one, so the names line up down the sidebar.
    ///
    /// The dot is sized from the row rather than fixed, so it follows the font and whatever the
    /// display is scaled to — an image list would have had to be rebuilt at every DPI.
    ///
    /// The background is drawn here too, in the theme: the accent behind the focused selection,
    /// as in the outline, and the row's own colour otherwise, which is how
    /// <see cref="MarkSidebarSelection(bool)"/> marks the selection while the tree hasn't got the
    /// focus.
    /// </remarks>
    private void OnSidebarDrawNode(object? sender, DrawTreeNodeEventArgs e)
    {
        if (e.Node is not { } drawn || drawn.Tag is not SidebarNode)
        {
            e.DrawDefault = true;
            return;
        }

        DrawSidebarRow(e.Graphics, drawn, e.Bounds, Lit(drawn, e.State));
    }

    /// <summary>Draws one sidebar row, from its background up.</summary>
    /// <remarks>Internal so a test can draw a row onto a bitmap and read back its colours.</remarks>
    /// <param name="g">Where to draw</param>
    /// <param name="drawn">The row, which carries a <see cref="SidebarNode"/></param>
    /// <param name="row">The whole row, edge to edge</param>
    /// <param name="lit">Whether it's the focused selection</param>
    internal void DrawSidebarRow(Graphics g, TreeNode drawn, Rectangle row, bool lit)
    {
        if (drawn.Tag is not SidebarNode node)
            return;

        var back = lit ? _theme.Accent : drawn.BackColor.IsEmpty ? _sidebar.BackColor : drawn.BackColor;
        using (var brush = new SolidBrush(back))
            g.FillRectangle(brush, row);

        // Where the tree would have put the name, which is after the row's indent, on the row
        // being drawn.
        var label = drawn.Bounds with { Y = row.Y, Height = row.Height };
        var bounds = Widened(label, _sidebar.ClientSize.Width);
        var taken = _sidebar.ExpanderRoom;

        if (drawn.Nodes.Count > 0)
        {
            ExpanderGlyph.Draw(
                g,
                bounds with { Width = taken },
                collapsed: !drawn.IsExpanded,
                _sidebar.LogicalToDeviceUnits(ExpanderGlyph.SizeAt96),
                lit ? _theme.OnAccent : _theme.Muted);
        }

        if (node.SitsInDotColumn)
        {
            var size = Math.Min(_sidebar.LogicalToDeviceUnits(DotSize), bounds.Height - _sidebar.LogicalToDeviceUnits(6));
            var lead = _sidebar.LogicalToDeviceUnits(DotLead);

            if (size > 0 && node.Colour is { } colour)
            {
                Dots.Fill(
                    g,
                    new Rectangle(bounds.X + taken + lead, bounds.Y + ((bounds.Height - size) / 2), size, size),
                    Theme.ToColor(colour));
            }

            taken += lead + Math.Max(0, size) + _sidebar.LogicalToDeviceUnits(DotGap);
        }

        // The text keeps its full width rather than losing the arrow's and the dot's room: the
        // row's background is already drawn, and a name shortened by them would be the wrong thing
        // to trim.
        TextRenderer.DrawText(
            g,
            drawn.Text,
            drawn.NodeFont ?? _sidebar.Font,
            bounds with { X = bounds.X + taken },
            lit ? _theme.OnAccent : drawn.ForeColor.IsEmpty ? _sidebar.ForeColor : drawn.ForeColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }

    /// <summary>
    /// Whether a sidebar row is drawn as the focused selection, on the accent and in its ink.
    /// </summary>
    /// <remarks>
    /// A row the button is being held on is lit, and it's the only one: the tree doesn't select it
    /// until the button comes up, in case the press turns into a drag, and lighting it straight
    /// away is how Windows' own trees show the click has landed. Lit whether or not the tree has
    /// the focus yet, since the press is about to give it the focus.
    ///
    /// Otherwise the selection is read from the tree as well as from the row handed over. The two
    /// can disagree for a moment as the selection moves, and either is enough.
    /// </remarks>
    /// <param name="drawn">The row being drawn</param>
    /// <param name="state">What the tree says about it</param>
    /// <returns>True when it's on the highlight</returns>
    internal bool Lit(TreeNode drawn, TreeNodeStates state)
        => _sidebar.Pressed is { } pressed
            ? pressed == drawn
            : ((state & TreeNodeStates.Selected) != 0 || _sidebar.SelectedNode == drawn) && _sidebar.Focused;

    /// <summary>
    /// A row's text given the rest of the sidebar's width to be written in.
    /// </summary>
    /// <remarks>
    /// The tree measures a row from its own font, so a row set in anything wider — a heading, in
    /// bold — is handed a rectangle its own words don't fit. Nothing is drawn over: the room taken
    /// here is the room to the right of the row, which on a tree one column wide is empty.
    /// </remarks>
    /// <param name="bounds">The room the tree offered</param>
    /// <param name="width">How wide the sidebar is</param>
    /// <returns>The same row, running to the edge of the tree</returns>
    internal static Rectangle Widened(Rectangle bounds, int width)
        => bounds with { Width = Math.Max(bounds.Width, width - bounds.X) };

    /// <summary>
    /// Marks the selected row for as long as the tree hasn't got the focus.
    /// </summary>
    /// <remarks>
    /// Windows draws an unfocused selection so faintly that which list you are on stops being
    /// obvious, and the outline beside it holds the focus for most of a session. So the tree is told
    /// to draw no selection of its own when it isn't focused, and the row is filled here instead —
    /// quieter than the focused selection, and a good deal louder than what was there before.
    /// </remarks>
    private void MarkSidebarSelection() => MarkSidebarSelection(_sidebar.Focused);

    /// <param name="focused">Whether the tree has the focus, or is about to</param>
    private void MarkSidebarSelection(bool focused)
    {
        if (_markedRow is { } was)
        {
            was.BackColor = Color.Empty;
            _markedRow = null;
        }

        if (focused || _sidebar.SelectedNode is not { } selected)
            return;

        selected.BackColor = _theme.Unfocused;
        _markedRow = selected;
    }

    private static IEnumerable<TreeNode> Flatten(TreeNodeCollection nodes)
    {
        foreach (TreeNode node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Nodes))
                yield return child;
        }
    }

    private void OnSidebarKeyDown(object? sender, KeyEventArgs e)
    {
        var command = CommandFor(e.KeyData, ShortcutScope.Sidebar);
        if (command == AppCommand.None)
            return;

        // The same rule the Organise menu greys by, asked of the same place: a smart view isn't
        // ours to rename, and a section has no star to take off.
        var node = _sidebar.SelectedNode?.Tag as SidebarNode;
        if (!Presentation.Commands.StateOf(command, NewContext(node)).Enabled)
            return;

        e.Handled = true;
        e.SuppressKeyPress = true;
        Run(command);
    }

    /// <returns>True when the rename went ahead</returns>
    private bool RenameStructure(SidebarNode node)
        => RenameStructure(node, InputDialog.Ask(this, Strings.RenameTitle, Strings.RenamePrompt, node.Label));

    /// <summary>Gives a sidebar row a new name.</summary>
    /// <remarks>
    /// Blank or unchanged is no rename, as it isn't on the Mac. Internal so a test can rename one
    /// without the box that asks for the name.
    /// </remarks>
    /// <param name="node">The row</param>
    /// <param name="name">Its new name, or null when the box was given up</param>
    /// <returns>True when the rename went ahead</returns>
    internal bool RenameStructure(SidebarNode node, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == node.Label) return false;

        Guarded(() =>
        {
            switch (node.Kind)
            {
                case SidebarKind.Project:
                    _presenter.RenameProject(node.Id, name);
                    break;
                case SidebarKind.Folder:
                    _presenter.RenameFolder(node.Id, name);
                    break;
                case SidebarKind.Section:
                    _presenter.RenameSection(node.Id, name);
                    break;
                case SidebarKind.Label:
                    _presenter.RenameLabel(node.Id, name);
                    break;
            }
        });

        return true;
    }

    /// <summary>
    /// Asks before something that can't simply be typed again.
    /// </summary>
    /// <remarks>
    /// Yes and No rather than OK and Cancel, because the thing being answered is a question and
    /// those are its answers. No is the default, so a Return pressed at a dialog nobody read does
    /// nothing.
    ///
    /// Everything asked about here is irreversible, and every question says so — "permanently" for
    /// the ones that go for good, and a line underneath for what else goes with them. That isn't
    /// decoration: an action that can be taken back should offer undo instead of a dialog, so
    /// anything reaching this has already failed that test and the user is owed the reason.
    ///
    /// A message box offering only those two cannot be dismissed with Escape or the close button —
    /// Windows leaves both inert without a Cancel. For a question about deleting something that is
    /// no bad thing: it has to be answered rather than waved away.
    /// </remarks>
    /// <param name="question">What is about to happen, as a question</param>
    /// <returns>True when the user said to go ahead</returns>
    private bool Confirm(string question)
        => MessageBox.Show(this, question, "Termyn", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
            == DialogResult.Yes;

    /// <returns>True when the delete went ahead</returns>
    private bool DeleteStructure(SidebarNode node)
    {
        // A label delete takes the label off its tasks; the other two take the tasks with them. All
        // three end in an undo barrier — Todoist has no undelete for any of them — so all three say
        // "permanently", which is the word for that.
        var question = node.Kind == SidebarKind.Label
            ? string.Format(CultureInfo.CurrentCulture, Strings.DeleteLabelConfirm, node.Label)
            : string.Format(CultureInfo.CurrentCulture, node.Kind == SidebarKind.Project ? Strings.DeleteProjectConfirm : Strings.DeleteSectionConfirm, node.Label);

        if (!Confirm(question))
            return false;

        Guarded(() =>
        {
            switch (node.Kind)
            {
                case SidebarKind.Project:
                    _presenter.DeleteProject(node.Id);
                    break;
                case SidebarKind.Section:
                    _presenter.DeleteSection(node.Id);
                    break;
                case SidebarKind.Label:
                    _presenter.DeleteLabel(node.Id);
                    break;
            }
        });

        return true;
    }

    // ---- Description ---------------------------------------------------------------------------

    /// <summary>
    /// Puts the description box on whichever task the outline is now on, writing anything typed
    /// into the one it was on before.
    /// </summary>
    /// <remarks>
    /// Called from the outline's selection and from every render, which is why it does nothing when
    /// the task hasn't actually changed: a sync republishes the rows every forty-five seconds, and
    /// each of those reassignments moves the native selection whether or not the user did.
    /// </remarks>
    private void FollowSelection()
    {
        _follows++;
        FollowSelectionForDescription();
        FollowSelectionForComments();

        // Last, and here rather than in Render: both read the selection, and Render settles that
        // after it has drawn everything else. Done there instead, they would answer for whichever
        // task was selected before this one.
        RenderCommentsTab();
        RenderPanelHeader();
    }

    /// <summary>Writes what the panel is about across the top of it.</summary>
    /// <remarks>
    /// Both tabs, not just the comments: the description belongs to the same task, and a panel that
    /// says which one it means is the point of the line. It reads the selection like everything else
    /// about the panel does, so there is nothing here to keep in step.
    /// </remarks>
    private void RenderPanelHeader() => _panelHeader.Subject = Subject.About;

    /// <summary>
    /// Keeps the comments pane on whatever the selection now points at.
    /// </summary>
    /// <remarks>
    /// Little enough to be worth naming: it used to hold the row it had last followed, so that a
    /// re-render wasn't read as a move and a project's comments weren't quietly re-aimed at a task.
    /// The pane reads the selection now, and a fetch on every render is what a sync needs to bring
    /// in comments on a task nobody has touched.
    /// </remarks>
    private void FollowSelectionForComments()
    {
        if (_showingComments)
            RefreshComments();
    }

    private void FollowSelectionForDescription()
    {
        var (kind, id, _) = Subject;

        if (kind == _draft.Kind && id == _draft.OwnerId)
        {
            // Asked again on the same subject, because it can change without the subject changing:
            // the token turned away while the box is open, or a new one taken.
            var access = _presenter.AccessToDescriptionOf(kind, id);
            if (_description.ReadOnly != access is not DescriptionAccess.Writable)
            {
                ShowDescriptionEditable(access);

                // Whatever was typed before it stopped being writable is still in the box, and
                // nothing else would write it until the box is next left.
                if (access is DescriptionAccess.Writable) SaveDescription();
            }

            RefreshDescription();
            return;
        }

        // The same task under a new name: created here a moment ago, and the sync has just learned
        // what the server calls it. Followed rather than reopened, because reopening would replace
        // what is being typed with what the account holds — which for a task that new is nothing.
        if (id is not null && kind == _draft.Kind && _draft.OwnerId is { } held && _presenter.CurrentIdOf(held) == id)
        {
            _draft.Retarget(id);
            RefreshDescription();
            return;
        }

        // What the box is on is changing, so whatever was typed into it belongs to the old one and
        // has to go before the box is refilled. If it's still unsaved after that, the token's been
        // turned away or the project won't have it, so it's held for its own subject rather than lost
        // under the next one's.
        SaveDescription();
        if (_draft.Take(_description.Text) is { } unsaved) _heldDescriptions.Hold(unsaved);

        _draft.Open(kind, id, _presenter.DescriptionOf(kind, id));

        // Back on the one held, the box opens on what was typed, still to be saved, rather than on
        // the account's copy.
        var shown = _heldDescriptions.Take(kind, id) ?? _draft.Opened;
        ShowDescription(shown);

        ShowDescriptionEditable(_presenter.AccessToDescriptionOf(kind, id));

        // Nothing written yet has nothing to read, and a rendering of nothing is a blank panel that
        // gives no sign it would take any typing. So an empty one opens ready to write.
        SetDescriptionMode(writing: shown.Length == 0 && !_description.ReadOnly, focus: false);
    }

    /// <summary>
    /// Descriptions typed and not yet written, each kept for the task or project it was typed into
    /// once the box has moved on from it. Written by the first save that can.
    /// </summary>
    private readonly HeldDescriptions _heldDescriptions;

    /// <summary>
    /// Takes a republished description, unless it would land on top of something being typed.
    /// </summary>
    private void RefreshDescription()
    {
        if (_draft.OwnerId is not { } id || !_draft.CanRefresh(_description.Text))
            return;

        var current = _presenter.DescriptionOf(_draft.Kind, id);
        if (current == DescriptionDraft.Normalised(_description.Text))
            return;

        // Changed elsewhere while the box sat open and untouched — on the web, or by an undo. The
        // place is kept because this text arrived under the reader rather than because they moved
        // to something else: the box may not be theirs to type in, but the caret in it is theirs.
        _draft.Open(_draft.Kind, id, current);
        ShowDescription(current, keepPlace: true);
    }

    /// <summary>Fills the box without it counting as something the user typed.</summary>
    /// <param name="text">What the box should hold</param>
    /// <param name="keepPlace">
    /// True to leave the caret and the scroll where they are — for text that arrived under the
    /// user, rather than because they went to something else and the box is being reused for it
    /// </param>
    private void ShowDescription(string text, bool keepPlace = false)
    {
        _description.TextChanged -= OnDescriptionChanged;
        try
        {
            // A rich edit control holds a line ending as the single newline the account stores,
            // so what goes in is what came out of the account and the offsets agree throughout.
            if (keepPlace)
            {
                _description.Refill(text);
            }
            else
            {
                _description.Text = text;
                _description.Restyle();
            }

            // Nothing before this belongs to this task. Without it, Ctrl+Z on a description you have just
            // opened replaces it with the previous task's.
            _history.Reset(text);
        }
        finally
        {
            _description.TextChanged += OnDescriptionChanged;
        }

        _renderIdle.Stop();
        _saveIdle.Stop();
        RenderDescription();
    }

    /// <summary>
    /// Draws the description as it reads, if there is anywhere to draw it.
    /// </summary>
    /// <remarks>
    /// Asked rather than assumed, because the wait for the typing to stop outlives the panel: close
    /// it a moment after typing and the tick still arrives, to parse and style a description into a
    /// control nobody can see. Everything that puts the panel back on screen renders as it does so,
    /// which is what keeps skipping it here from leaving a stale rendering behind.
    /// </remarks>
    private void RenderDescription()
    {
        if (!_detail.Panel2Collapsed && !_writingDescription)
            _rendered.Markdown = _description.Text;
    }

    /// <summary>
    /// Says whether the description can be typed into, and makes the panel look like the answer.
    /// </summary>
    /// <remarks>
    /// Read-only rather than disabled, and deliberately: disabling a control that has the focus
    /// hands the focus to the next one and never gives it back, so a sync arriving mid-sentence
    /// used to leave the user typing into the outline — where space ticks a task off and delete
    /// removes it. So the pane is kept out of use by refusing the text and drawn as inactive, which
    /// between them do the job that disabling would have done and the job it wouldn't.
    ///
    /// Without the drawing it was a blank pane that looked exactly like a blank pane you could type
    /// into, and the way you found out was to try: Enter, F2 and a double-click all did nothing at
    /// all, silently.
    /// </remarks>
    /// <param name="access">What the account will let the user do with this description</param>
    private void ShowDescriptionEditable(DescriptionAccess access)
    {
        _description.ReadOnly = access is not DescriptionAccess.Writable;
        _rendered.Inert = _description.ReadOnly;
        RenderDescriptionMode();

        // A completed task's description is shown and can't be edited, and there is no room to say so
        // over the top of them — the recessed background carries that one on its own.
        _rendered.Placeholder = access switch
        {
            DescriptionAccess.Writable => string.Empty,
            DescriptionAccess.ReadOnly => Strings.DescriptionReadOnly,
            DescriptionAccess.NotKept => Strings.DescriptionNotKept,
            _ => Strings.DescriptionNothingSelected,
        };
    }

    /// <summary>
    /// Puts the panel into writing or reading, and draws whichever of the two it has become.
    /// </summary>
    /// <param name="writing">True for the markdown, false for the rendering</param>
    /// <param name="focus">Whether the pane being shown should also be given the keyboard</param>
    private void SetDescriptionMode(bool writing, bool focus)
    {
        _writingDescription = writing;

        // One of the two, always, whichever tab is in front. Which tab that is has nothing to do
        // with it — the comments are on a tab of their own now, and hiding both of these because
        // that tab was selected is how the comments pane itself came to be invisible.
        _description.Visible = writing;
        _rendered.Visible = !writing;
        RenderDescriptionMode();

        // Anything typed while the panel was reading — which is nothing, but also anything the
        // theme changed under it — is drawn before the box is looked at.
        if (writing)
            _description.Restyle();

        // Nothing was drawn into the rendering while the markdown was on top of it, so coming back
        // to it is one of the ways it can be out of date.
        if (!writing)
            RenderDescription();

        if (focus && !_detail.Panel2Collapsed && !_showingComments)
            (writing ? (Control)_description : _rendered).Focus();
    }

    /// <summary>
    /// Puts the pencil above the description and the ring round it in step with what the panel is
    /// showing and whether the account would take typing.
    /// </summary>
    /// <remarks>
    /// The ring only round the markdown. The rendering takes Enter and F2 to open it, but typing
    /// at it changes nothing, so a ring there would promise something that doesn't happen.
    /// </remarks>
    private void RenderDescriptionMode()
    {
        var writable = !_description.ReadOnly;
        _descriptionFrame.TakesTyping = _writingDescription && writable;
        _descriptionBar.Render(_writingDescription, writable);
    }

    // ---- Comments ----------------------------------------------------------------------------------

    /// <summary>
    /// Shows the comments in the panel, or gives it back to the description.
    /// </summary>
    /// <remarks>
    /// Opens the panel when it was closed: asking for the comments is asking to see them, and a
    /// command that appeared to do nothing would be the alternative.
    /// </remarks>
    /// <param name="showing">True for the comments, false for the description</param>
    private void ShowComments(bool showing)
    {
        _showingComments = showing;

        if (showing)
        {
            // Anything half-typed belongs to the task it was typed against, and switching away is
            // one of the moments it would otherwise be lost.
            SaveDescription();

            if (_detail.Panel2Collapsed)
                ShowDescriptionPanel(shown: true);
        }

        // Selected rather than shown: the tabs own which one is in front now, and this is the same
        // move the user makes by clicking one. Held quiet so the handler doesn't answer back into
        // the middle of this.
        //
        // Selecting a tab from code moves the keyboard as well, into the page coming forward or
        // onto the strip of tabs when nothing on the page takes it. So a keyboard that was outside
        // the panel is put back where it was, and a caller that wants it in the panel takes it there.
        var keyboard = ContainsFocus && !_tabs.ContainsFocus ? KeyboardAt() : null;

        _switchingTabs = true;
        try
        {
            _tabs.SelectedTab = showing ? _commentsTab : _descriptionTab;
        }
        finally
        {
            _switchingTabs = false;
        }

        if (keyboard is { Focused: false })
            keyboard.Focus();

        // Puts whichever of the two was behind the comments back on top.
        SetDescriptionMode(_writingDescription, focus: false);

        if (showing)
            RefreshComments();
    }

    /// <summary>
    /// Whether the panel is open, and which of its tabs is in front. Internal so a test can ask
    /// without reading a control's private state.
    /// </summary>
    internal (bool Open, bool Comments) PanelTab => (!_detail.Panel2Collapsed, _showingComments);

    /// <summary>
    /// Puts one of the panel's two tabs in front, opening the panel if it was shut.
    /// </summary>
    /// <remarks>
    /// Nothing at all when that tab is already the one showing. These name a tab rather than toggle
    /// one, so asking for where you already are is a question already answered — and the old
    /// behaviour, which toggled, meant the same keystroke took you off the description as often as
    /// it took you to it.
    ///
    /// Editing isn't started here any more, whatever the tab was left on. The description is opened
    /// for writing from inside it — Enter, F2, or a double-click — which keeps a key called "view"
    /// from being the one that starts changing things.
    /// </remarks>
    /// <param name="comments">True for the comments, false for the description</param>
    internal void ShowPanelTab(bool comments)
    {
        var closed = _detail.Panel2Collapsed;

        // Already looking at it, so there is nothing to ask for.
        if (!closed && _showingComments == comments)
            return;

        // A shut panel always reopens on the description, so asking for either tab has to open it
        // first — otherwise the description would be the one request that quietly did nothing.
        if (closed)
            ShowDescriptionPanel(shown: true);

        ShowComments(comments);
    }

    /// <summary>
    /// View → Description or View → Comments, on F6 and F7: puts that tab in front and leaves the
    /// keyboard where it is.
    /// </summary>
    /// <remarks>
    /// The keyboard's nearly always in the list, and it stays there, so you can carry on moving
    /// between tasks with the panel following. Tab is the way into the panel.
    ///
    /// The one exception is the keyboard being in the tab that's going behind. Left there, it'd be
    /// on something no longer showing, so it goes to the tab coming forward instead.
    /// </remarks>
    /// <param name="comments">True for the comments, false for the description</param>
    private void ViewPanelTab(bool comments)
    {
        var leaving = _tabs.ContainsFocus && _showingComments != comments;

        ShowPanelTab(comments);

        if (!leaving)
            return;

        if (comments)
            _comments.Focus();
        else
            FocusDescription();
    }

    /// <summary>
    /// Follows the user clicking a tab, so the panel's own state agrees with what is in front.
    /// </summary>
    /// <remarks>
    /// The same move as the Comments menu entry, and it goes through the same method — a tab that
    /// changed only what was visible would leave the comments unfetched and the entry unticked.
    ///
    /// Clicking the Comments tab takes the keyboard there, ready to type one, which F7 doesn't. A
    /// click has already taken the keyboard off the list, onto the tab itself.
    /// </remarks>
    private void OnPanelTabChanged(object? sender, EventArgs e)
    {
        if (_switchingTabs)
            return;

        Guarded(() =>
        {
            ShowComments(_tabs.SelectedTab == _commentsTab);

            if (_showingComments)
                _comments.Focus();
        });
    }

    /// <summary>
    /// Writes how many comments there are onto the tab, and nothing when there are none.
    /// </summary>
    /// <remarks>
    /// A count of zero is what every task without a conversation would wear, on a tab that is
    /// already called Comments — so it says nothing rather than saying none.
    ///
    /// Counted off the same owner the pane reads, so the number on the tab is the number you get
    /// by clicking it, whether that is a task's conversation or the project's.
    /// </remarks>
    private void RenderCommentsTab()
    {
        var count = _presenter.CommentCountOn(CommentsOwner);
        var caption = count > 0 ? string.Format(CultureInfo.CurrentCulture, Strings.MainCommentsTabCount, count) : Strings.MainCommentsTab;

        if (_commentsTab.Text != caption)
            _commentsTab.Text = caption;
    }

    /// <summary>Fills the pane with the comments on whatever it is currently pointed at.</summary>
    private void RefreshComments()
    {
        if (!_showingComments)
            return;

        var owner = Subject.Id;

        _comments.Comments = _presenter.CommentsOn(owner);

        // A project is always something the account holds; a task may not be, once it has been
        // pulled out of the archive — and a comment on one of those would be declined, not queued.
        _comments.CanComment = owner is not null && _presenter.CanCommentOn(owner);
        _comments.Placeholder = owner is null
            ? Strings.CommentsNothingSelected
            : _comments.CanComment
                ? Strings.CommentsNone
                : _presenter.CommentRefusal(owner) ?? Strings.CommentsReadOnly;

        _comments.Invalidate();
    }

    private bool OnCommentPosted(string text) => SendComment(() => _presenter.AddComment(CommentsOwner, text));

    private bool OnCommentEdited(string id, string text) => SendComment(() => _presenter.EditComment(id, text));

    /// <summary>Posts or rewrites a comment, saying so when it couldn't be.</summary>
    /// <param name="send">The write, answering whether it was made</param>
    /// <returns>True when it was, which is what lets the box empty</returns>
    private bool SendComment(Func<bool> send)
    {
        try
        {
            if (!send())
            {
                // Turned down without an exception: what it was on has gone from the account.
                _status.Text = Strings.CommentNotSent;
                return false;
            }

            RefreshComments();
            return true;
        }
        catch (Exception ex)
        {
            Report(ex);
            return false;
        }
    }

    /// <summary>
    /// Deletes a comment, having asked first.
    /// </summary>
    /// <remarks>
    /// The one delete here that Ctrl+Z can't answer for: a comment goes as a barrier on the undo
    /// stack, because Todoist has no undelete and the server has it the moment the outbox flushes.
    /// The question says so, since that is what makes this worth stopping for.
    /// </remarks>
    private void OnCommentDeleted(string id)
    {
        if (!Confirm(Strings.DeleteCommentConfirm))
            return;

        Guarded(() =>
        {
            _presenter.DeleteComment(id);
            RefreshComments();
        });
    }

    /// <summary>Says why a comment can't be changed, when it's somebody else's.</summary>
    /// <param name="why">The reason</param>
    private void OnCommentChangeRefused(string why) => _status.Text = why;

    // ---- Attachments -------------------------------------------------------------------------------

    /// <summary>The transfer currently running, so a second can't start and this one can be called off.</summary>
    private CancellationTokenSource? _transfer;

    /// <summary>
    /// Fetches a comment's file if it isn't already here, and hands it to the desktop.
    /// </summary>
    /// <remarks>
    /// A file of a kind that runs something is asked about first, with No as the default: the
    /// name is whatever a collaborator called it, and the desktop would run "invoice.scr" on the
    /// one click. Saving a copy isn't asked about, since nothing's run by that.
    ///
    /// Guarded throughout, since nothing above an async void handler would catch what it threw.
    /// </remarks>
    private async void OnAttachmentOpened(string commentId) => await GuardedAsync(async () =>
    {
        if (await FetchFileAsync(commentId, _presenter.FetchAttachmentAsync, Strings.FileOpenFailed) is not { } fetched)
            return;

        var (path, file) = fetched;

        var name = DownloadName.Safe(file.FileName);
        if (FileRisk.RunsCode(path) && !(AskBeforeRunning?.Invoke(name) ?? Confirm(string.Format(CultureInfo.CurrentCulture, Strings.OpenRunnableConfirm, name))))
            return;

        if (!OpenFile(path) && !IsDisposed)
            _status.Text = string.Format(CultureInfo.CurrentCulture, Strings.FileNotOpened, name);
    });

    /// <summary>
    /// Asks whether to open a file that runs something, given its name. A property so a test can
    /// answer without a box appearing; null, as the window leaves it, asks the user.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, bool>? AskBeforeRunning { get; set; }

    /// <summary>
    /// Hands a fetched file to the desktop to open. A property so a test can see it asked for without
    /// a program starting; the window sets it to the real one as it's built.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, bool> OpenFile { get; set; }

    /// <summary>
    /// Saves a copy of a comment's file in the Downloads folder, under the name it has on the account.
    /// </summary>
    /// <remarks>
    /// Said in the status bar rather than in a box, since nothing's wrong. The name it gives is the
    /// one the copy was saved under: a name the folder already had gets a number added, and the
    /// original would send the user looking for the wrong file. Explorer's given that same path, so
    /// the file it selects is the copy just made.
    ///
    /// The setting's read now rather than when the window opened, so turning it off holds from the
    /// next download. When Explorer can't be got to show the file, the status bar says so, since
    /// otherwise the setting would just appear not to work.
    /// </remarks>
    private async void OnAttachmentDownloaded(string commentId) => await GuardedAsync(async () =>
    {
        var folder = _shell.Paths.DownloadsDirectory;

        if (await FetchFileAsync(commentId, (file, progress, ct) => _presenter.SaveAttachmentAsync(file, folder, progress, ct), Strings.FileSaveFailed) is not { } fetched)
            return;

        var path = fetched.Path;

        var name = Path.GetFileName(path);
        _status.Text = string.Format(CultureInfo.CurrentCulture, Strings.AttachmentSaved, name);

        if (_settings.ShowAfterDownloading && !await ShowInFolder(path) && !IsDisposed)
            _status.Text = string.Format(CultureInfo.CurrentCulture, Strings.AttachmentSavedNotShown, name);
    });

    /// <summary>
    /// Opens Explorer with a saved file selected, answering whether it could. A property so a test can
    /// see it asked for without a window opening; the window sets it to the real one as it's built.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, Task<bool>> ShowInFolder { get; set; }

    /// <summary>
    /// Gets a comment's file, showing the wait under the comments.
    /// </summary>
    /// <remarks>
    /// The one place in Termyn where the user deliberately waits on the network. Every outcome that
    /// isn't the file arriving is said out loud: not having it offline is the expected state of most
    /// files most of the time, and a silent nothing would read as the app being broken.
    /// </remarks>
    /// <param name="commentId">The comment whose file is wanted</param>
    /// <param name="fetch">What getting it means: into the cache to open, or a copy into a folder</param>
    /// <param name="failed">What to say if it goes wrong with nothing more particular to say</param>
    /// <returns>Where the file is and which it is, or null when it isn't anywhere, having already said why</returns>
    private async Task<(string Path, FileAttachment File)?> FetchFileAsync(
        string commentId,
        Func<FileAttachment, IProgress<long>, CancellationToken, Task<FetchResult>> fetch,
        string failed)
    {
        if (_transfer is not null)
            return null;

        if (_presenter.CommentsOn(CommentsOwner).FirstOrDefault(c => c.Id == commentId)?.Attachment is not { } file)
            return null;

        using var transfer = new CancellationTokenSource();
        _transfer = transfer;

        // Shown as it would be saved, so a name can't use invisible characters to read as some
        // other kind of file while it's coming in.
        var name = DownloadName.Safe(file.FileName);
        _comments.Progress = string.Format(CultureInfo.CurrentCulture, Strings.DownloadStarting, name);

        try
        {
            var progress = new Progress<long>(read => _comments.Progress =
                file.FileSize > 0
                    ? string.Format(CultureInfo.CurrentCulture, Strings.DownloadPercent, name, read * 100 / file.FileSize)
                    : string.Format(CultureInfo.CurrentCulture, Strings.DownloadKilobytes, name, read / 1024));

            var result = await fetch(file, progress, transfer.Token);

            switch (result.Outcome)
            {
                case FetchOutcome.Ready when result.Path is { } path:
                    return (path, file);

                case FetchOutcome.Cancelled:
                    return null;

                default:
                    MessageBox.Show(this, result.Message ?? failed, "Termyn", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return null;
            }
        }
        finally
        {
            _transfer = null;
            _comments.Progress = null;
        }
    }

    /// <summary>
    /// Puts a file on a new comment, uploading it first.
    /// </summary>
    /// <remarks>
    /// Online only, and the refusals come before the transfer rather than after it: no connection,
    /// or a file over what the plan takes, are both answered without sending anything.
    /// </remarks>
    private async void OnFileAttached()
    {
        if (_transfer is not null || CommentsOwner is null)
            return;

        using var picker = new OpenFileDialog { Title = Strings.AttachPickerTitle, CheckFileExists = true };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;

        var path = picker.FileName;
        var name = Path.GetFileName(path);
        using var transfer = new CancellationTokenSource();

        // Everything inside, the file's size included: an async void handler has nothing above it to
        // catch what gets out, and a file can vanish between being picked and being read.
        try
        {
            var size = new FileInfo(path).Length;

            if (_presenter.UploadRefusal(CommentsOwner, name, size) is { } refusal)
            {
                MessageBox.Show(this, refusal, "Termyn", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _transfer = transfer;
            _comments.Progress = string.Format(CultureInfo.CurrentCulture, Strings.Uploading, name);

            var posted = await _presenter.AddCommentWithFileAsync(CommentsOwner, _comments.Draft, path, transfer.Token);

            // Only once it has landed. Clearing the box first would lose what was typed alongside a
            // file whose upload then failed, or whose task went while it was on its way.
            if (posted)
            {
                _comments.ClearDraft();
            }
            else
            {
                MessageBox.Show(
                    this,
                    string.Format(CultureInfo.CurrentCulture, Strings.AttachOwnerGone, name),
                    "Termyn",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            RefreshComments();
        }
        catch (OperationCanceledException)
        {
            // Called off from the keyboard. Nothing was posted and the box still holds the words,
            // which is the state the user asked for — so there is nothing to report.
        }
        catch (Exception ex) when (ex is TodoistNetworkException or TodoistAuthException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                this,
                string.Format(CultureInfo.CurrentCulture, Strings.UploadFailed, name, ex.Message),
                "Termyn",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            // Anything else, such as the cache refusing the write. The box keeps the words either way.
            Report(ex);
        }
        finally
        {
            if (ReferenceEquals(_transfer, transfer))
            {
                _transfer = null;
                _comments.Progress = null;
            }
        }
    }

    /// <summary>
    /// Takes a file off a comment, leaving what was said.
    /// </summary>
    /// <remarks>
    /// Confirmed first, since Todoist has no undelete for the upload, which goes once the comment's
    /// change has synced.
    /// </remarks>
    private void OnAttachmentRemoved(string commentId)
    {
        if (_transfer is not null) return;

        Guarded(() =>
        {
            if (_presenter.CommentsOn(CommentsOwner).FirstOrDefault(c => c.Id == commentId)?.Attachment is not { } file)
            {
                return;
            }

            if (!Confirm(string.Format(CultureInfo.CurrentCulture, Strings.RemoveAttachmentConfirm, file.FileName))) return;

            var trouble = _presenter.DetachFile(commentId);
            RefreshComments();

            if (trouble is not null)
            {
                MessageBox.Show(this, trouble, "Termyn", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        });
    }

    /// <summary>
    /// Opens the markdown to type into, with the caret where the reading was pointing.
    /// </summary>
    /// <param name="source">Where in the markdown to put the caret</param>
    private void StartWriting(int source)
    {
        // Nothing to type into. A completed task pulled out of the archive is held apart from the
        // live model, so an edit to it would be declined rather than queued.
        if (_description.ReadOnly)
            return;

        SetDescriptionMode(writing: true, focus: true);

        // Straight through, with no arithmetic on the line endings: the rendering is drawn from
        // this box's own text, and a rich edit control holds a line ending as the single newline
        // the account stores it as — so an offset into the markdown is already an offset into the
        // box, and both agree with what gets saved.
        _description.SelectionStart = Math.Clamp(source, 0, _description.TextLength);
        _description.SelectionLength = 0;
        _description.ScrollToCaret();
    }

    /// <summary>
    /// Edit description, from the Task menu or Ctrl+E: on to the description, in the markdown,
    /// with the keyboard.
    /// </summary>
    /// <remarks>
    /// One way only, like Rename: Escape is how you leave. So it does nothing with the markdown
    /// already in front, where the menu has it greyed, and nothing where typing wouldn't be kept.
    /// From a shut panel it opens the panel, since this is asked for by name.
    /// </remarks>
    private void EditDescription()
    {
        if (_description.ReadOnly)
            return;

        if (_writingDescription && !_detail.Panel2Collapsed && !_showingComments)
            return;

        ShowPanelTab(comments: false);

        if (_writingDescription)
            _description.Focus();
        else
            StartWriting(_rendered.SourceAt(_rendered.SelectionStart));
    }

    /// <summary>
    /// The pencil above the description: switches it between the rendering and the markdown.
    /// </summary>
    /// <remarks>
    /// A real switch, unlike the menu entry, since a button can show which way it's set by being
    /// pressed in. Going back takes the keyboard to the rendering only if the description had it:
    /// an empty description opens in the markdown without the focus, and looking at it formatted
    /// shouldn't pull the keyboard off the outline.
    /// </remarks>
    private void TogglePencil()
    {
        if (_detail.Panel2Collapsed || _showingComments)
            return;

        if (!_writingDescription)
        {
            StartWriting(_rendered.SourceAt(_rendered.SelectionStart));
            return;
        }

        var hadFocus = _descriptionFrame.ContainsFocus;
        StopWriting();

        if (hadFocus)
            _rendered.Focus();
    }

    /// <summary>
    /// Takes the keyboard to whichever half of the description is showing.
    /// </summary>
    private void FocusDescription() => (_writingDescription ? (Control)_description : _rendered).Focus();

    /// <summary>
    /// Return on a task in the outline, with the panel open: on to its description, in the markdown.
    /// </summary>
    /// <remarks>
    /// A second key for Edit description, kept out of the menus and the shortcut table, which list
    /// each command once. It differs in two ways. It's only answered with the panel open, so Return
    /// can't open a panel somebody shut. And a description that can't be written to is shown rather
    /// than left alone, so the key still lands somewhere that says why.
    /// </remarks>
    private void WriteSelectedDescription()
    {
        ShowPanelTab(comments: false);

        if (_description.ReadOnly || _writingDescription)
        {
            FocusDescription();
            return;
        }

        StartWriting(_rendered.SourceAt(_rendered.SelectionStart));
    }

    /// <summary>Writes what was typed and goes back to reading.</summary>
    private void StopWriting()
    {
        SaveDescription();

        if (_writingDescription)
            SetDescriptionMode(writing: false, focus: false);
    }

    private void OnDescriptionKeyDown(object? sender, KeyEventArgs e)
    {
        // Back to reading, the way Escape leaves every other thing you are part-way through here.
        // The outline's own Escape does nothing, so this doesn't take a keystroke off anything.
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;

            StopWriting();
            _rendered.Focus();
            return;
        }

        // Ours rather than the control's, whose queue is switched off — see DescriptionHistory for why.
        // Ctrl+Z is bound to the task-level undo with the outline focused, and that is a different
        // scope from this one, so neither takes the other's keystroke.
        if (e.Control && e.KeyCode == Keys.Z && !e.Shift)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            PutDescriptionBack(_history.Undo(_description.Text, _description.SelectionStart));
            return;
        }

        if (e.Control && (e.KeyCode == Keys.Y || (e.KeyCode == Keys.Z && e.Shift)))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            PutDescriptionBack(_history.Redo(_description.Text, _description.SelectionStart));
        }
    }

    /// <summary>Puts an undone or redone state back into the box.</summary>
    /// <param name="state">What the box said, or null when there was nothing to go back to</param>
    private void PutDescriptionBack(DescriptionHistory.Snapshot? state)
    {
        if (state is not { } snapshot)
            return;

        _description.TextChanged -= OnDescriptionChanged;
        try
        {
            _description.Text = snapshot.Text;
            _description.Restyle();

            // Where the edit was, not where the caret happened to be. Undoing to the top of a long
            // description and leaving the caret at the bottom of it reads as a broken undo even
            // when the text is right.
            _description.SelectionStart = Math.Clamp(snapshot.Caret, 0, _description.TextLength);
            _description.SelectionLength = 0;
            _description.ScrollToCaret();
        }
        finally
        {
            _description.TextChanged += OnDescriptionChanged;
        }

        // An undo is an edit like any other as far as the account is concerned, and the handler
        // that would have said so was unhooked while this happened.
        _saveIdle.Stop();
        _saveIdle.Start();
    }

    /// <summary>Follows a link out of the description.</summary>
    /// <remarks>
    /// Whether it is worth following was settled when it was drawn: a link the shell has no
    /// business being handed isn't coloured as one, isn't given a pointer, and never reaches here.
    /// The check inside <see cref="AppVersion.OpenExternal"/> is the one that decides, and this is
    /// downstream of it rather than a second opinion.
    /// </remarks>
    private void OnDescriptionLinkOpened(string url) => Guarded(() => AppVersion.OpenExternal(url));

    private void OnDescriptionChanged(object? sender, EventArgs e)
    {
        // Both restarted on each keystroke, so each happens once the typing pauses rather than
        // between two letters.
        _renderIdle.Stop();
        _renderIdle.Start();

        _saveIdle.Stop();
        _saveIdle.Start();
    }

    /// <summary>
    /// Writes what was typed, if anything was. Called whenever the box stops being the place the
    /// user is working: the focus leaving it, another task selected, the window closing.
    /// </summary>
    private void SaveDescription()
    {
        // Whatever brought us here has done what the wait was for.
        _saveIdle.Stop();

        // Left in the box while the token's been turned away, and still there to save once one comes.
        // Tried anyway, it'd only be refused, and the status line already says why.
        if (_presenter.ReconnectNeeded)
            return;

        // Any the box moved on from while they couldn't be written.
        Guarded(() => _heldDescriptions.Save(_presenter.SetDescription));

        // The draft puts the box's line endings back to the account's before it compares or saves. One
        // that's refused stays in the box unsaved, with the reason on the status line.
        Guarded(() => _draft.Save(_description.Text, _presenter.SetDescription));
    }

    /// <summary>Opens or closes the description panel.</summary>
    private void ShowDescriptionPanel(bool shown)
    {
        // Saved on the way out: the panel closing is the box losing the user as surely as the focus
        // leaving it, and a collapsed panel gives nothing back. The edit is ended here outright
        // rather than left to whatever Leave event collapsing the panel does or doesn't raise — a
        // box still counted as being edited after it has gone off screen would hold back every
        // refresh from then on.
        if (!shown)
        {
            _draft.Editing = false;
            SaveDescription();
        }

        _adjustingPanels = true;
        try
        {
            _detail.Panel2Collapsed = !shown;
        }
        finally
        {
            _adjustingPanels = false;
        }

        if (!shown)
        {
            // Nothing left to draw on, so the wait for the typing to stop has nothing to wait for.
            _renderIdle.Stop();

            // And out of the comments on the way out, for the same reason as the mode below: the
            // panel should open showing what it rests on rather than whatever it was left on. The
            // tab is moved rather than the control hidden, since the tabs own what is on screen.
            ShowComments(showing: false);

            // Back to reading on the way out, so the panel opens the way it rests rather than in
            // whatever it was left mid-edit. Set through the same path as every other mode change,
            // since a flag moved on its own would disagree with which pane is actually on top.
            SetDescriptionMode(writing: false, focus: false);
            return;
        }

        ApplyPanelSizes();

        // The panel takes its room from the bottom of the outline, so a task selected near the
        // bottom can end up behind it — and the panel that just opened is showing that task's
        // description, with the task itself nowhere on screen. Done after the sizes are applied,
        // because what counts as in view depends on the height the outline has just been left with.
        _outline.ShowSelection();

        FollowSelection();
        RenderDescription();
    }

    /// <summary>Puts the panels back to the sizes the user left them at.</summary>
    private void ApplyPanelSizes()
    {
        _adjustingPanels = true;
        try
        {
            Restore();
        }
        finally
        {
            _adjustingPanels = false;
        }
    }

    private void Restore()
    {
        // Clamped against what the container can actually take, not against a figure of ours. The
        // sidebar splitter can be dragged until the outline is its own minimum width, and asking a
        // panel for more room than exists throws rather than settling for what there is.
        Restore(_detail, _detail.Height, AtScale(_descriptionHeight), AtScale(60));

        static void Restore(SplitContainer split, int across, int wanted, int preferred)
        {
            if (split.Panel2Collapsed || across <= 0)
                return;

            var room = across - split.SplitterWidth;
            var least = Math.Max(preferred, split.Panel1MinSize);
            var most = room - Math.Max(preferred, split.Panel2MinSize);

            // No room for both halves at the sizes they each insist on. Left as it is rather than
            // set to something the control would refuse.
            if (most < least)
                return;

            split.SplitterDistance = Math.Clamp(room - wanted, least, most);
        }
    }

    /// <summary>Notes what the user has dragged the splitters to, for the next start.</summary>
    /// <remarks>
    /// Only a drag. SplitterMoved fires for every distance the layout settles on as well, and the
    /// window is laid out several times before it is on screen — each of those firing here wrote
    /// the container's unparented default over the size read out of the settings, so the saved
    /// height never survived to be applied and the collapsed figure was then saved back in its
    /// place.
    /// </remarks>
    private void RememberPanelSizes()
    {
        if (_adjustingPanels)
            return;

        if (!_detail.Panel2Collapsed)
            _descriptionHeight = AtHundred(_detail.Panel2.Height);
    }

    // ---- Commands ------------------------------------------------------------------------------

    /// <summary>
    /// What a key event in the window asks for where it happened.
    /// </summary>
    /// <remarks>
    /// Which keystroke means which command is <see cref="Shortcuts"/>' to say; this only turns
    /// WinForms' key codes into the keystrokes that table is written in. Internal so a test can
    /// press a key by its WinForms code without a window to type into.
    /// </remarks>
    /// <param name="keys">The key and its modifiers, as a key event carries them</param>
    /// <param name="scope">Where it was pressed</param>
    /// <returns>The command, or <see cref="AppCommand.None"/> when it asks for nothing there</returns>
    internal static AppCommand CommandFor(Keys keys, ShortcutScope scope)
        => KeyMap.KeystrokeOf(keys) is { } keystroke ? Shortcuts.CommandFor(keystroke, scope) : AppCommand.None;

    /// <summary>
    /// What the buttons above the outline read from: only what their commands ask about.
    /// </summary>
    /// <remarks>
    /// Not <see cref="Context"/>, which asks the engine what the selected task could be made to do
    /// and works out what a new task would begin with. That's nothing once per menu opening, but
    /// this is asked on every publish — every sync, and every key typed into the search. The
    /// buttons still go through the menu's own <see cref="Presentation.Commands.StateOf"/>; they're
    /// just handed a context holding the two answers it decides them with. A button whose command
    /// reads anything else needs that adding here.
    /// </remarks>
    /// <returns>What the buttons read from</returns>
    private CommandContext ToolsContext() => new(
        CanExpandAll: _presenter.CanExpandAll,
        CanCollapseAll: _presenter.CanCollapseAll);

    /// <summary>
    /// What the menus should be reading from right now — what is selected where, and what can be
    /// done to it. Gathered per open, so nothing has to be kept in step between times.
    /// </summary>
    private CommandContext Context()
    {
        var selection = _sidebar.SelectedNode?.Tag as SidebarNode;

        return NewContext(selection);
    }

    /// <summary>
    /// The same, for a row that isn't the one selected. Internal so a test can ask what a menu
    /// would say over a given row without driving the tree to stand on it.
    /// </summary>
    /// <param name="selection">The sidebar row to answer about, or null for none</param>
    /// <returns>What the menus would read from</returns>
    internal CommandContext NewContext(SidebarNode? selection)
    {
        var rows = _outline.SelectedRows;
        var view = ViewRow(selection);
        var elsewhere = view != selection;

        return new(
            rows is [var only] ? only : null,
            _presenter.AbilitiesForAll(rows.Select(r => r.Id).ToList()),
            selection,
            _presenter.ShowingCompleted,
            _presenter.CanUndo,
            _presenter.Sort,
            !_detail.Panel2Collapsed,
            _writingDescription,
            _showingComments,
            Zoomed,
            _presenter.CanExpandAll,
            _presenter.CanCollapseAll,
            _presenter.SelectionAbilitiesFor(selection),
            NewTaskText(view),
            _presenter.ReconnectNeeded,
            _presenter.ScheduleDays,
            rows.Count > 1 ? rows : null,
            _presenter.GroupBySection,
            _presenter.CanGroupBySection,
            !_description.ReadOnly,
            _presenter.CanRedo,
            _presenter.GroupedBy,
            _presenter.GroupableColumns,
            _outline.ShownColumns,
            rows is [var shown] ? _presenter.ProjectToShow(shown.Id) : null,
            _presenter.ShowingSubtasks,
            _presenter.CanShowSubtasks,
            elsewhere ? view : null,
            elsewhere ? _presenter.SelectionAbilitiesFor(view) : null);
    }

    /// <summary>What a task started from a sidebar row begins with, or null when it has nothing.</summary>
    /// <param name="selection">The row, or null for none</param>
    /// <returns>The words to put in the quick-add box</returns>
    private string? NewTaskText(SidebarNode? selection)
        => selection is not { Opens: true } ? null : _presenter.NewTaskText(MainPresenter.SelectionOf(selection));

    /// <summary>
    /// How a command's shortcut is written here. Quick-add is the odd one out: its keystroke is the
    /// global hotkey, which the user picks and can switch off, so it is read from the settings
    /// rather than from the table.
    /// </summary>
    private string MenuShortcut(AppCommand command)
        => command != AppCommand.QuickAdd
            ? Shortcuts.ShortcutFor(command)
            : _settings.HotkeyEnabled ? _settings.HotkeyBinding.ToString() : string.Empty;

    /// <summary>
    /// Renders menu entries into a strip, naming and greying each from <paramref name="context"/>.
    /// </summary>
    /// <remarks>
    /// Static, and given what to run and how to write a shortcut rather than reaching into the
    /// window for either, so a test can build a menu and click it with no window to hang it on.
    /// </remarks>
    /// <param name="items">The strip, or a submenu of one, to add to</param>
    /// <param name="entries">What to render, in order</param>
    /// <param name="context">What is selected, which decides the wording and what is greyed</param>
    /// <param name="shortcut">How to write a command's keystroke</param>
    /// <param name="run">Called with the command of whichever entry is clicked</param>
    internal static void FillMenu(
        ToolStripItemCollection items,
        IReadOnlyList<MenuEntry> entries,
        CommandContext context,
        Func<AppCommand, string> shortcut,
        Action<AppCommand> run)
    {
        foreach (var entry in entries)
        {
            if (entry.SeparatorBefore && items.Count > 0)
                items.Add(new ToolStripSeparator());

            if (entry.Children is { Count: > 0 } children)
            {
                var heading = new ToolStripMenuItem(entry.Heading);
                FillMenu(heading.DropDownItems, children, context, shortcut, run);

                // A submenu with nothing runnable in it is greyed, so Priority reads the same way
                // as everything beside it when no task is selected — rather than opening onto four
                // greyed priorities, which is a longer way of saying the same thing. The bar's own
                // headings never come through here: they stay open whatever is selected, because a
                // menu you can't look inside teaches nothing, and being able to look is the point.
                heading.Enabled = heading.DropDownItems.OfType<ToolStripMenuItem>().Any(i => i.Enabled);

                items.Add(heading);
                continue;
            }

            var state = Presentation.Commands.StateOf(entry.Command, context);

            // Ampersands are doubled because a menu reads a single one as a mnemonic, and a label can
            // have a project's name in it: "R&D" would be drawn as "RD".
            var item = new ToolStripMenuItem((entry.Label ?? state.Label).Replace("&", "&&"))
            {
                Enabled = state.Enabled,
                Checked = state.Checked,

                // Written on, not bound to. Setting ShortcutKeys would register the keystroke on
                // the strip as well as the control it belongs to, and which of the two answered
                // would stop being ours to say.
                //
                // A hint takes the same place, since nothing that has one has a shortcut: it's the
                // column Todoist's scheduler puts the day in, too.
                ShortcutKeyDisplayString = state.Hint ?? shortcut(entry.Command),
            };

            item.Click += (_, _) => run(entry.Command);
            items.Add(item);
        }
    }

    /// <summary>Empties a strip and builds it again for what is selected now.</summary>
    private void Refill(ToolStripItemCollection items, IReadOnlyList<MenuEntry> entries)
    {
        // Disposed rather than dropped: the strip stops owning what it no longer holds, and a menu
        // rebuilt every time it opens would leak an item's worth of handles on each one.
        var stale = items.Cast<ToolStripItem>().ToList();
        items.Clear();
        foreach (var item in stale)
            item.Dispose();

        FillMenu(items, entries, Context(), MenuShortcut, Run);
    }

    /// <summary>
    /// Rebuilds the menu for the row it is about to open over. Built per open rather than once:
    /// what it says depends on the task — Complete or Reopen, which priority is ticked, whether
    /// there is anywhere left to move it — and a right-click is not a moment where fifteen menu
    /// items cost anything.
    /// </summary>
    private void OnTaskMenuOpening(object? sender, CancelEventArgs e)
    {
        // The outline asks for a different menu when there's no task for one to be about, so this
        // only makes sure a task's menu never opens without a task.
        if (_outline.SelectedRows.Count == 0)
        {
            e.Cancel = true;
            return;
        }

        Refill(_taskMenu.Items, Menus.TaskContext);

        // Said again rather than left as it came: WinForms raises this already cancelled when the
        // strip is empty, which it is until the first opening fills it.
        e.Cancel = _taskMenu.Items.Count == 0;
    }

    /// <summary>
    /// Opens the task menu the way a right-click does, for a test with no pointer to click with.
    /// </summary>
    /// <returns>Whether the menu would be shown</returns>
    internal bool OpenTaskMenu()
    {
        var opening = new CancelEventArgs(_taskMenu.Items.Count == 0);
        OnTaskMenuOpening(_taskMenu, opening);
        return !opening.Cancel;
    }

    /// <summary>
    /// Rebuilds the sidebar's menu for the row it's about to open over, as the task menu is.
    /// </summary>
    private void OnSidebarMenuOpening(object? sender, CancelEventArgs e)
    {
        // The keyboard asking with nothing selected, or with a heading selected, which the arrow
        // keys can land on. A right-click that missed every row never gets this far, since it
        // gets a menu of its own.
        if (_sidebar.SelectedNode?.Tag is not SidebarNode { Kind: not SidebarKind.Header })
        {
            e.Cancel = true;
            return;
        }

        Refill(_sidebarMenu.Items, Menus.SidebarContext);
        e.Cancel = _sidebarMenu.Items.Count == 0;
    }

    /// <summary>Opens the menu for the empty space of the outline or the sidebar.</summary>
    /// <param name="entries">What it offers</param>
    /// <param name="at">Where to open it, on the screen</param>
    private void OpenSpaceMenu(IReadOnlyList<MenuEntry> entries, Point at)
    {
        Refill(_spaceMenu.Items, entries);
        _spaceMenu.Show(at);
    }

    /// <summary>The menu bar, one top-level heading per group, each refilled as it opens.</summary>
    private MenuStrip BuildMenuBar()
    {
        var bar = new MenuStrip();

        foreach (var group in Menus.Bar)
        {
            var heading = new ToolStripMenuItem(group.Heading) { Tag = group };

            // Filled now as well as on opening: a heading with nothing under it has no dropdown to
            // open, so it would never get the chance to ask for one.
            Refill(heading.DropDownItems, group.Children ?? []);
            heading.DropDownOpening += OnMenuOpening;

            bar.Items.Add(heading);
        }

        return bar;
    }

    /// <summary>
    /// How much one step of the menu's zoom moves it, as a multiplier.
    /// </summary>
    /// <remarks>
    /// A tenth up or down, so a step is noticeable without being a jump, and multiplied rather than
    /// added so stepping out undoes stepping in exactly.
    /// </remarks>
    private const float ZoomStep = 1.1f;

    /// <summary>
    /// How far the description panel may be scaled either way.
    /// </summary>
    /// <remarks>
    /// The control itself allows a great deal more in both directions, and the far ends of that are
    /// a panel you cannot read and a panel with two words in it — reachable by holding a menu item
    /// down, and awkward to come back from without a reset to go with these.
    /// </remarks>
    private const float MinZoom = 0.5f;
    private const float MaxZoom = 4f;

    /// <summary>
    /// Scales the description panel, reading and writing alike.
    /// </summary>
    /// <remarks>
    /// Both halves together, because they are one panel as far as anybody using it is concerned:
    /// zooming what you are reading and then editing it should not hand back the size you started
    /// with. This is the same <c>ZoomFactor</c> the wheel moves, so the two agree by construction
    /// rather than by being kept in step.
    /// </remarks>
    /// <param name="by">What to multiply the current scale by</param>
    private void Zoom(float by)
    {
        if (!CanZoom)
            return;

        SetZoom(Math.Clamp(Scaled.ZoomFactor * by, MinZoom, MaxZoom));
    }

    /// <summary>Puts both halves of the panel at one scale. No argument means back to its own.</summary>
    /// <param name="to">The scale to set</param>
    private void SetZoom(float to = 1f)
    {
        // Guarded here and not only in the menu: a keystroke reaches this without asking whether the
        // entry was offered, and scaling a panel that isn't on screen is a surprise kept in reserve.
        if (!CanZoom)
            return;

        _rendered.ZoomFactor = to;
        _description.ZoomFactor = to;
    }

    /// <summary>
    /// Brings both halves of the panel to the scale the wheel has just taken one of them to.
    /// </summary>
    /// <remarks>
    /// The wheel only scales the control under it, so the half you read and the half you write in
    /// came apart, and stayed apart now that neither goes back to its own size when it draws. Held to
    /// the menu's bounds as well: the control's own run from a tenth to five times, and Zoom in on a
    /// panel wheeled past the top was clamped back down — zooming in made it smaller.
    /// </remarks>
    /// <param name="scale">Where the wheel left the half it was turned over</param>
    private void OnDescriptionWheeled(float scale) => SetZoom(Math.Clamp(scale, MinZoom, MaxZoom));

    /// <summary>Whether the panel is showing something that can be scaled at all.</summary>
    private bool CanZoom => !_detail.Panel2Collapsed && !_showingComments;

    /// <summary>
    /// The half of the panel on show, which is the half the wheel has been scaling.
    /// </summary>
    /// <remarks>
    /// Exactly one of the two is ever visible. The wheel brings the other along with it, but a step
    /// taken from the half on show is a step from what's on screen whatever the other one says.
    /// </remarks>
    private RichTextBox Scaled => _writingDescription ? _description : _rendered;

    /// <summary>
    /// Whether the panel is scaled away from the size it rests at, for the entry that puts it back.
    /// </summary>
    /// <remarks>
    /// Either half, though the two are kept together: were they ever to come apart, asking only one
    /// could leave the way back greyed out on a panel that plainly isn't its own size. Read off the
    /// controls rather than remembered, since the wheel scales them without asking us — a figure of
    /// ours would only be right until somebody scrolled. Compared with room either side, since the
    /// control keeps this as a float and stepping out and back lands near one rather than on it.
    /// </remarks>
    private bool Zoomed
        => Math.Abs(_rendered.ZoomFactor - 1f) > 0.01f || Math.Abs(_description.ZoomFactor - 1f) > 0.01f;

    private void OnMenuOpening(object? sender, EventArgs e)
    {
        if (sender is ToolStripMenuItem { Tag: MenuEntry { Children: { } children } } heading)
            Refill(heading.DropDownItems, children);
    }

    /// <summary>
    /// Puts the outline back in the account's own order when the column it's sorted by has been
    /// hidden.
    /// </summary>
    /// <remarks>
    /// The arrow on the header is the only thing that says a sort is on, so a sort by a column
    /// nobody can see would leave the rows in an order there's no way to read off the screen.
    /// </remarks>
    private void KeepSortShowing()
    {
        if (!_presenter.Sort.IsDefault && !_outline.ShownColumns.Contains(_presenter.Sort.Column))
        {
            _presenter.ClearSort();
        }
    }

    /// <summary>Runs a command from wherever it was asked for.</summary>
    /// <remarks>
    /// Internal so a test can run one the way a keystroke does. A menu isn't the same road: opening
    /// one reads the window's state on the way, and a keystroke goes straight here.
    /// </remarks>
    /// <param name="command">The command to run</param>
    internal void Run(AppCommand command)
    {
        Noticed();
        Dispatch(command);
    }

    /// <summary>
    /// Drops the cache notice, the user having demonstrably been at the keyboard.
    /// </summary>
    /// <remarks>
    /// Hung off input rather than off the selection, which moves on the first render as the rows
    /// arrive — that would clear it before the window had finished appearing. A keystroke, a click
    /// in either list, or a command from a menu are all things only a person does. Sitting and
    /// reading it leaves it up, which is the point.
    /// </remarks>
    private void Noticed()
    {
        if (_cacheNotice is null)
            return;

        _cacheNotice = null;
        RenderStatus();
    }

    /// <summary>
    /// Carries out a command, whichever surface asked for it — a keystroke, a menu, or the palette
    /// — so the three can't come to mean different things.
    /// </summary>
    /// <param name="command">The command to run</param>
    /// <returns>True when it changed something the server has yet to hear about</returns>
    private bool Dispatch(AppCommand command)
    {
        // The menus grey these, but a key reaches here without a menu, and a dialog opened for a
        // change that can't be kept only throws away what's typed into it.
        if (_presenter.ReconnectNeeded && Presentation.Commands.IsWrite(command))
        {
            RenderStatus();
            return false;
        }

        if (Presentation.Commands.IsTaskCommand(command))
        {
            return _outline.SelectedRows switch
            {
                [var only] => RunTaskCommand(command, only.Id),
                { Count: > 1 } several => RunOnSeveral(command, several),
                _ => false,
            };
        }

        if (Presentation.Commands.IsSelectionCommand(command))
            return RunSelectionCommand(command);

        switch (command)
        {
            case AppCommand.NewTask:
                // Greyed in the menu, but Ctrl+N, Insert and the palette all reach this without it
                // having been opened, so the reason still has to be said somewhere.
                var over = ViewRow(_sidebar.SelectedNode?.Tag as SidebarNode);
                if (over is not null && _presenter.RefusalFor(command, over) is { } refused)
                {
                    _status.Text = refused;
                    return false;
                }

                if (NewTaskText(over) is not { } start)
                {
                    _status.Text = Strings.NewTaskNowhere;
                    return false;
                }

                // Guarded like the hotkey and the tray, which are the other two ways in: the popup
                // is built the first time it is asked for, and Run has no guard of its own.
                Guarded(() => QuickAdd.Summon(start));
                return false;

            case AppCommand.NewProject:
                return AddProject();

            case AppCommand.NewSection:
                return AddSection();

            case AppCommand.QuickAdd:
                Guarded(QuickAdd.Summon);
                return false;

            case AppCommand.SyncNow:
                _scheduler.RequestNow();
                return false;

            case AppCommand.ToggleCompleted:
                _ = ToggleCompletedAsync();
                return false;

            // Only where the menu entry's lit, since the palette lists it in every view.
            case AppCommand.ToggleSubtasks:
                if (_presenter.CanShowSubtasks)
                {
                    Guarded(() => Folding(() => _presenter.SetShowSubtasks(!_presenter.ShowingSubtasks)));
                }

                return false;

            // Only where the menu entry's lit. Ctrl+G reaches here from any view, and flipping the
            // setting where it changes nothing on screen would leave the next project looking
            // different with no idea why.
            case AppCommand.GroupBySection:
                if (_presenter.CanGroupBySection)
                {
                    Guarded(() => _presenter.SetGroupBySection(!_presenter.GroupBySection));
                }

                return false;

            case AppCommand.GroupByNone or AppCommand.GroupByPriority or AppCommand.GroupByProject
                or AppCommand.GroupByDue or AppCommand.GroupByDeadline or AppCommand.GroupByLabels:
                Guarded(() => _presenter.ToggleGroupBy(Commands.GroupColumnOf(command) ?? TaskColumn.None));
                return false;

            case AppCommand.ColumnTask or AppCommand.ColumnPriority or AppCommand.ColumnProject
                or AppCommand.ColumnSection or AppCommand.ColumnDue or AppCommand.ColumnDeadline
                or AppCommand.ColumnLabels or AppCommand.ColumnCreated or AppCommand.ColumnCompleted:
                if (Commands.ShownColumnOf(command) is { } column)
                {
                    Guarded(() =>
                    {
                        _outline.ShowColumn(column, !_outline.ShownColumns.Contains(column));
                        KeepSortShowing();
                    });
                }

                return false;

            case AppCommand.ResetColumns:
                Guarded(() =>
                {
                    _outline.ResetColumns();
                    KeepSortShowing();
                });
                return false;

            case AppCommand.History:
                Guarded(() => HistoryForm.Show(this, _theme, _presenter.History.Recent, _presenter.History.Clear));
                return false;

            case AppCommand.SortDefault:
                Guarded(() => _presenter.ClearSort());
                return false;

            case AppCommand.ExpandAll:
                Guarded(() => FoldAll(collapsed: false));
                return false;

            case AppCommand.CollapseAll:
                Guarded(() => FoldAll(collapsed: true));
                return false;

            case AppCommand.ToggleDescription:
                Guarded(() => ShowDescriptionPanel(_detail.Panel2Collapsed));
                return false;

            case AppCommand.ViewDescription:
                Guarded(() => ViewPanelTab(comments: false));
                return false;

            case AppCommand.ViewComments:
                Guarded(() => ViewPanelTab(comments: true));
                return false;

            case AppCommand.EditDescription:
                Guarded(EditDescription);
                return false;

            case AppCommand.ZoomIn:
                Guarded(() => Zoom(ZoomStep));
                return false;

            case AppCommand.ZoomOut:
                Guarded(() => Zoom(1 / ZoomStep));
                return false;

            case AppCommand.ZoomReset:
                Guarded(() => SetZoom());
                return false;

            case AppCommand.Undo:
                var undone = false;
                Guarded(() =>
                {
                    undone = _presenter.Undo(out var refusal);
                    if (refusal is not null) _status.Text = refusal;
                    else if (!undone) _status.Text = Strings.NothingToUndo;
                });
                return undone;

            case AppCommand.Redo:
                var redone = false;
                Guarded(() =>
                {
                    redone = _presenter.Redo(out var refusal);
                    if (refusal is not null) _status.Text = refusal;
                    else if (!redone) _status.Text = Strings.NothingToRedo;
                });
                return redone;

            case AppCommand.Search:
                _search.Focus();
                _search.SelectAll();
                return false;

            case AppCommand.Palette:
                Guarded(OpenPalette);
                return false;

            case AppCommand.PreviousView:
                SwitchView(-1);
                return false;

            case AppCommand.NextView:
                SwitchView(1);
                return false;

            case AppCommand.Settings:
                Guarded(OpenSettings);
                return false;

            case AppCommand.CheckForUpdates:
                _ = CheckForUpdatesAsync();
                return false;

            case AppCommand.About:
                ShowAbout();
                return false;

            case AppCommand.Reconnect:
                Guarded(Reconnect);
                return false;

            case AppCommand.SignOut:
                Guarded(SignOut);
                return false;

            case AppCommand.Exit:
                Exit();
                return false;

            default:
                return false;
        }
    }

    /// <summary>Carries out a command on whichever sidebar row is selected.</summary>
    /// <returns>True when it wrote</returns>
    private bool RunSelectionCommand(AppCommand command)
    {
        if (_sidebar.SelectedNode?.Tag is not SidebarNode node)
            return false;

        // Said, though the menus grey it: the palette reaches here without one having opened.
        if (_presenter.RefusalFor(command, node) is { } refusal)
        {
            _status.Text = refusal;
            return false;
        }

        return command switch
        {
            AppCommand.RenameSelection => RenameStructure(node),
            AppCommand.DeleteSelection => DeleteStructure(node),
            AppCommand.ToggleFavourite => ToggleFavourite(node),
            AppCommand.MoveSelectionUp => MoveStructure(node, -1),
            AppCommand.MoveSelectionDown => MoveStructure(node, 1),
            AppCommand.ShowSelectionInTodoist => ShowInTodoist(node),
            _ => false,
        };
    }

    /// <summary>
    /// Opens a sidebar row's page in the Todoist web app.
    /// </summary>
    /// <remarks>
    /// Still says why when it can't, though the menus grey it: Ctrl+O and the palette reach this
    /// without a menu having opened to grey anything.
    /// </remarks>
    /// <param name="node">The row to open</param>
    /// <returns>False, since opening a page writes nothing</returns>
    private bool ShowInTodoist(SidebarNode node)
    {
        Guarded(() =>
        {
            if (_presenter.TodoistLinkForSelection(node) is not { } link)
            {
                _status.Text = node.Kind switch
                {
                    SidebarKind.Project => Strings.ShowProjectInTodoistNotYet,
                    SidebarKind.WorkspaceFilter => Strings.ShowTeamFilterInTodoistNowhere,
                    _ => Strings.ShowRowInTodoistNowhere,
                };
            }
            else if (!AppVersion.OpenLink(link))
            {
                _status.Text = Strings.ShowRowInTodoistFailed;
            }
        });

        return false;
    }

    /// <summary>
    /// Moves a project or a section one place, and keeps the tree's cursor on it.
    /// </summary>
    /// <remarks>
    /// The sidebar is rebuilt from the presenter after a write, and it finds its row again by key —
    /// which a move doesn't change. So nothing has to be put back here; what would go wrong without
    /// saying so is the focus, since a rebuild hands it nowhere in particular.
    /// </remarks>
    /// <param name="node">The row to move</param>
    /// <param name="offset">How far, and which way</param>
    /// <returns>True when it wrote</returns>
    private bool MoveStructure(SidebarNode node, int offset)
    {
        var moved = false;
        Guarded(() => moved = _presenter.MoveSelection(node, offset));

        if (moved)
            _sidebar.Focus();

        return moved;
    }

    /// <summary>Stars a project or a label, or takes the star off.</summary>
    /// <returns>True when it wrote — false over a row that has no star of its own</returns>
    private bool ToggleFavourite(SidebarNode node)
    {
        switch (node.Kind)
        {
            case SidebarKind.Project:
                Guarded(() => _presenter.ToggleProjectFavorite(node.Id));
                return true;

            case SidebarKind.Label:
                Guarded(() => _presenter.ToggleLabelFavorite(node.Id));
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Runs an action on a task, however it was asked for — a keystroke, a menu, or the palette.
    /// </summary>
    /// <param name="command">The action to run</param>
    /// <param name="id">The task to run it on</param>
    /// <returns>True when it changed something the server has yet to hear about</returns>
    private bool RunTaskCommand(AppCommand command, string id)
    {
        // Said, though the menus grey it: a keystroke reaches here without one having opened. Before
        // anything's opened, so nobody picks a date for a task they can't change.
        if (_presenter.RefusalFor(command, id) is { } refusal)
        {
            _status.Text = refusal;
            return false;
        }

        var wrote = false;

        switch (command)
        {
            // Ticking off a task that is already done means putting it back.
            case AppCommand.ToggleComplete:
                Guarded(() =>
                {
                    if (_outline.SelectedRow is { Completed: true })
                        _presenter.Reopen(id);
                    else
                        _presenter.Complete(id);
                });
                return true;

            case AppCommand.NewSubtask:
                return AddSubtask(id);

            // Nothing is written here: the editor commits when it closes, and that path syncs.
            case AppCommand.Rename:
                // Focused first, because this can come from a menu, and a menu has just taken the
                // focus off the outline — where the editor is about to open, on the row itself.
                _outline.Focus();
                BeginRename();
                return false;

            case AppCommand.Due:
                Guarded(() => wrote = PromptForDue(id));
                return wrote;

            case AppCommand.DueToday:
            case AppCommand.DueTomorrow:
            case AppCommand.DueWeekend:
            case AppCommand.DueNextWeek:
                Guarded(() => wrote = _presenter.ScheduleDays.For(command) is { } day && _presenter.Reschedule(id, day));
                return wrote;

            // Nothing to write on a task with no due date, which the menu greys it for.
            case AppCommand.DueNone:
                Guarded(() =>
                {
                    if (_presenter.DueWritten(id).Length == 0)
                        return;

                    _presenter.SetDue(id, null);
                    wrote = true;
                });
                return wrote;

            case AppCommand.Deadline:
                Guarded(() => wrote = PromptForDeadline(id));
                return wrote;

            case AppCommand.Labels:
                Guarded(() => wrote = PickLabels(id));
                return wrote;

            case AppCommand.Reminders:
                Guarded(() => wrote = ShowReminders(id));
                return wrote;

            case AppCommand.Priority1:
            case AppCommand.Priority2:
            case AppCommand.Priority3:
            case AppCommand.Priority4:
                Guarded(() => _presenter.SetPriority(id, Presentation.Commands.PriorityOf(command) ?? Priority.P4));
                return true;

            case AppCommand.Indent:
            case AppCommand.Outdent:
                Guarded(() =>
                {
                    var outdent = command == AppCommand.Outdent;
                    wrote = outdent ? _presenter.Outdent(id) : _presenter.Indent(id);

                    // Still said, though the menus now grey these out: the keyboard reaches them
                    // without a menu having opened to grey anything.
                    // Which of the two refused it, since they send the reader different places: one
                    // is "not here" and the other is "not ever", and naming the wrong one has them
                    // looking for a task above that is sitting right there.
                    if (!wrote)
                        _status.Text = outdent
                            ? Strings.IndentTopLevel
                            : _presenter.IndentTooDeep(id)
                                ? Strings.IndentTooDeep
                                : Strings.IndentNothingAbove;
                });
                return wrote;

            case AppCommand.MoveUp:
            case AppCommand.MoveDown:
                Guarded(() =>
                {
                    wrote = _presenter.Move(id, command == AppCommand.MoveUp ? -1 : 1);
                    if (!wrote)
                        _status.Text = Strings.MoveAtEnd;
                });
                return wrote;

            case AppCommand.MoveTo:
                Guarded(() => wrote = MoveElsewhere(id));
                return wrote;

            case AppCommand.ShowInProject:
                Guarded(() => ShowInProject(id));
                return false;

            case AppCommand.ShowInTodoist:
                Guarded(() =>
                {
                    // Still said, though the menus grey it: Ctrl+O reaches it without a menu having
                    // opened to grey anything.
                    if (_presenter.TodoistLinkFor(id) is not { } link)
                        _status.Text = Strings.ShowInTodoistNotYet;
                    else if (!AppVersion.OpenLink(link))
                        _status.Text = Strings.ShowInTodoistFailed;
                });
                return false;

            // Deliberately unconfirmed: Ctrl+Z brings the task back, and Windows asks for a
            // confirmation only where it can't offer that — the same reason deleting a file to the
            // Recycle Bin doesn't stop to ask. A dialog on every delete is one people learn to
            // dismiss without reading, which costs the ones that matter their force.
            case AppCommand.Delete:
                Guarded(() => _presenter.Delete(id));
                return true;

            default:
                return false;
        }
    }

    /// <summary>Opens the project a task is in, and selects the task there.</summary>
    /// <param name="id">The task to show</param>
    private void ShowInProject(string id)
    {
        // Still said, though the menus grey it: Ctrl+Shift+O reaches it without a menu having opened to
        // grey anything. Asked before a waiting search is sent, since it's about the rows on screen.
        if (_presenter.ShowingOneProject)
        {
            _status.Text = Strings.ShowInProjectAlready;
            return;
        }

        FlushSearch();

        // A sync can take either away while the menu's open.
        if (!_presenter.ShowInProject(id))
        {
            _status.Text = Strings.ShowInProjectGone;
            return;
        }

        _sidebarKey = _presenter.SelectedKey;
        Highlight();

        _outline.SelectId(id);
        _outline.Focus();
    }

    /// <summary>
    /// Runs an action on several tasks at once, or says why it can't be.
    /// </summary>
    /// <remarks>
    /// The menus grey whatever needs a single task, but a keystroke reaches here without a menu
    /// having opened, so the reason is still said.
    /// </remarks>
    /// <param name="command">The action to run</param>
    /// <param name="rows">The tasks to run it on, top to bottom</param>
    /// <returns>True when it changed something the server has yet to hear about</returns>
    private bool RunOnSeveral(AppCommand command, IReadOnlyList<TaskRow> rows)
    {
        if (!Presentation.Commands.ActsOnSeveral(command))
        {
            _status.Text = Strings.OneTaskOnly;
            return false;
        }

        var ids = Ids(rows);
        if (_presenter.RefusalFor(command, ids) is { } refusal)
        {
            _status.Text = refusal;
            return false;
        }

        var wrote = false;

        switch (command)
        {
            // Put back only when every one of them is done already, which is when the menu says
            // Reopen. Otherwise the open ones are ticked off and the done ones left as they are.
            case AppCommand.ToggleComplete:
                Guarded(() =>
                {
                    if (Presentation.Commands.Reopens(rows)) _presenter.Reopen(ids);
                    else _presenter.Complete(rows.Where(r => !r.Completed).Select(r => r.Id).ToList());
                });
                return true;

            case AppCommand.Priority1:
            case AppCommand.Priority2:
            case AppCommand.Priority3:
            case AppCommand.Priority4:
                Guarded(() => wrote = _presenter.SetPriority(ids, Presentation.Commands.PriorityOf(command) ?? Priority.P4));
                return wrote;

            case AppCommand.Due:
                Guarded(() => wrote = ChangeDates(rows, PromptForDue));
                return wrote;

            case AppCommand.DueToday:
            case AppCommand.DueTomorrow:
            case AppCommand.DueWeekend:
            case AppCommand.DueNextWeek:
                Guarded(() => wrote = ChangeDates(
                    rows,
                    held => _presenter.ScheduleDays.For(command) is { } day && _presenter.Reschedule(Ids(held), day)));
                return wrote;

            case AppCommand.DueNone:
                Guarded(() => wrote = ChangeDates(rows, held => ClearDue(Ids(held))));
                return wrote;

            case AppCommand.Deadline:
                Guarded(() => wrote = ChangeDates(rows, PromptForDeadline));
                return wrote;

            case AppCommand.MoveTo:
                Guarded(() => wrote = MoveElsewhere(ids));
                return wrote;

            // Unconfirmed for the reason a single delete is: Ctrl+Z brings the lot back.
            case AppCommand.Delete:
                Guarded(() => _presenter.Delete(ids));
                return true;

            default:
                return false;
        }
    }

    // ---- Outline keys --------------------------------------------------------------------------

    private void OnOutlineKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyData == Keys.Return && _outline.SelectedRows.Count == 1 && !_detail.Panel2Collapsed)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            Guarded(WriteSelectedDescription);
            return;
        }

        var command = CommandFor(e.KeyData, ShortcutScope.Outline);
        if (command == AppCommand.None)
            return;

        // A task command with no row under the cursor was never handled here: swallowing the key
        // would leave an empty list eating keystrokes that mean nothing in it.
        if (Presentation.Commands.IsTaskCommand(command) && _outline.SelectedRows.Count == 0) return;

        // Left unhandled deliberately: the editor is open by the time the control sees its own F2,
        // and suppressing the key would stop the two agreeing about what is being edited.
        if (command == AppCommand.Rename)
        {
            BeginRename();
            return;
        }

        e.Handled = true;
        e.SuppressKeyPress = true;
        Run(command);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Every key in the window comes through here, which makes it the one place that sees the
        // user arrive however they arrive.
        Noticed();

        // Ahead of the table, because this runs before any control's own key handling and so the
        // sidebar can't claim Ctrl+N for itself: with a project under its cursor, Ctrl+N means a
        // section in that project rather than a task.
        if (keyData == (Keys.Control | Keys.N) && FocusedProject() is not null)
        {
            Run(AppCommand.NewSection);
            return true;
        }

        var command = CommandFor(keyData, ShortcutScope.Window);
        if (command == AppCommand.None && !Typing())
            command = CommandFor(keyData, ShortcutScope.OutsideText);

        if (command == AppCommand.None)
            return base.ProcessCmdKey(ref msg, keyData);

        Run(command);
        return true;
    }

    /// <summary>
    /// Whether the focus is in a box that takes typing, where keys like Insert and AltGr+Shift+N
    /// belong to the text. A read-only one is only being read, so the window's keys still apply.
    /// </summary>
    private bool Typing() => KeyboardAt() is TextBoxBase { ReadOnly: false } or ComboBox { DropDownStyle: not ComboBoxStyle.DropDownList };

    /// <summary>
    /// The control the keyboard's in, looking inside the splits and panels that hold it.
    /// </summary>
    /// <returns>The innermost active control, or null when there's none</returns>
    private Control? KeyboardAt()
    {
        Control? focused = ActiveControl;
        while (focused is ContainerControl { ActiveControl: { } inner })
            focused = inner;

        return focused;
    }

    /// <summary>Shows or hides completed tasks, fetching them the first time they're asked for.</summary>
    private async Task ToggleCompletedAsync()
    {
        // The fetch is a round trip over up to three months of history, so it is worth saying that
        // something is happening rather than leaving the list unchanged for a moment. Not for the
        // press that calls a fetch off, which is not one starting.
        var callingOff = _presenter.FetchingCompleted;
        if (!_presenter.ShowingCompleted && !callingOff)
            _status.Text = Strings.CompletedFetching;

        await GuardedAsync(async () =>
        {
            // Not for a rate limit, which isn't a lost connection: the status the publish put up
            // already says Todoist asked to wait. Asked of this fetch rather than of the status,
            // which can still be showing a pause from an earlier one when this one finds the
            // network gone.
            if (await _presenter.ShowOrHideCompletedAsync(_cts.Token) == CompletedToggle.Offline)
                _status.Text = Strings.CompletedOffline;
        });

        // The fetch that was called off says nothing more, so "fetching" would otherwise stay up.
        if (callingOff && _status.Text == Strings.CompletedFetching)
            RenderStatus();
    }

    private void OpenPalette()
    {
        if (CommandPaletteForm.Pick(this, _presenter.Palette, _theme) is not { } chosen)
            return;

        if (chosen.Selection is { } selection)
        {
            GoTo(selection);
            _outline.Focus();
            return;
        }

        // Through the same dispatch as a menu entry or a keystroke, so the palette can't be the
        // one surface where an action means something slightly different.
        Run(chosen.Command);
    }

    /// <summary>The project the sidebar is sitting on, when the sidebar is the one with focus.</summary>
    private SidebarNode? FocusedProject()
        => _sidebar.Focused && _sidebar.SelectedNode?.Tag is SidebarNode { Kind: SidebarKind.Project } node
            ? node
            : null;

    /// <summary>The project the sidebar is sitting on, wherever the focus happens to be.</summary>
    private SidebarNode? SelectedProject()
        => ViewRow(_sidebar.SelectedNode?.Tag as SidebarNode) is { Kind: SidebarKind.Project } node ? node : null;

    /// <returns>True when a project was created</returns>
    private bool AddProject()
    {
        var name = InputDialog.Ask(this, Strings.NewProjectTitle, Strings.NewProjectPrompt);
        if (string.IsNullOrWhiteSpace(name))
            return false;

        Guarded(() => _presenter.AddProject(name));
        return true;
    }

    /// <summary>
    /// Adds a task under the one selected, and puts the selection on it.
    /// </summary>
    /// <remarks>
    /// The prompt takes quick-add text, so a priority or a day can be typed with the words. Where
    /// it goes is not up for discussion — a sub-task lives in its parent's project — so a name in
    /// the text stays in the words rather than moving it somewhere it cannot be.
    ///
    /// The view can then refuse to show it. A sub-task with no due date added while the outline is
    /// on Today belongs to the account but not to the list in front of you, and a row that never
    /// appears reads as a task that was never created — so it says so rather than leaving that to
    /// be worked out.
    /// </remarks>
    /// <param name="parentId">The task the new one goes under</param>
    /// <returns>True when a task was queued</returns>
    private bool AddSubtask(string parentId)
    {
        // Named rather than left to be remembered. Raised by the keystroke there is no menu open
        // over the row to say which task it was, and the row itself can be scrolled out of sight by
        // the time the dialog is up — so the prompt says what it is about to hang the sub-task on.
        var parent = _outline.Rows.FirstOrDefault(r => r.Id == parentId)?.Content;

        var text = InputDialog.AskForSubtask(this, parent);
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string? id = null;
        try
        {
            id = _presenter.AddSubtask(parentId, text);
        }
        catch (CaptureRefusedException refused)
        {
            // Not a failure: a sub-task the app won't make, such as one that repeats. Said on the
            // status bar like any other refusal, and not logged as though something broke.
            _status.Text = refused.Message;
            return false;
        }
        catch (Exception ex)
        {
            Report(ex);
            return false;
        }

        if (id is null)
            return false;

        if (_outline.Rows.Any(r => r.Id == id))
            _outline.SelectId(id);
        else
            _status.Text = Strings.AddedNotShown;

        return true;
    }

    /// <summary>Adds a section to whichever project the sidebar is sitting on.</summary>
    /// <returns>True when a section was created</returns>
    private bool AddSection()
    {
        // Greyed in the menus, but the palette and Ctrl+N both reach this without one having been
        // opened, so the reason still has to be said out loud somewhere.
        if (SelectedProject() is not { } project)
        {
            _status.Text = Strings.NewSectionNeedsProject;
            return false;
        }

        if (_presenter.RefusalFor(AppCommand.NewSection, project) is { } refusal)
        {
            _status.Text = refusal;
            return false;
        }

        var name = InputDialog.Ask(this, Strings.NewSectionTitle, Strings.NewSectionPrompt);
        if (string.IsNullOrWhiteSpace(name))
            return false;

        Guarded(() => _presenter.AddSection(name, project.Id));
        return true;
    }

    // ---- Inline rename -------------------------------------------------------------------------

    private void BeginRename()
    {
        // The row of the task rather than the first index selected, which can be a day's heading
        // that Shift took in along with it.
        if (_outline.SelectedRow is { } row && _outline.RowOf(row.Id) is var index and >= 0)
        {
            _outline.Items[index].BeginEdit();
            return;
        }

        if (_outline.SelectedRows.Count > 1) _status.Text = Strings.OneTaskOnly;
    }

    private void OnBeforeLabelEdit(object? sender, LabelEditEventArgs e)
    {
        // A rename can't be kept while the token's been turned away, so it isn't started.
        if (_presenter.ReconnectNeeded)
        {
            e.CancelEdit = true;
            RenderStatus();
            return;
        }

        // The list starts an edit of its own on F2, on whichever row has the focus. With several
        // selected there's no one task it's the name of.
        if (_outline.SelectedRows.Count > 1)
        {
            e.CancelEdit = true;
            _status.Text = Strings.OneTaskOnly;
            return;
        }

        // The row the box is open over, which isn't always the one selected. The list's own F2
        // opens it over whichever row has the focus, and Ctrl+click can leave the focus on a task
        // it's just let go of. Taken from the selection, what was typed over one task renamed
        // another.
        var row = e.Item >= 0 && e.Item < _outline.Rows.Count ? _outline.Rows[e.Item] : null;

        // Asked again of this row, since the list's own F2 gets here without going through the command.
        if (row is not null && _presenter.RefusalFor(AppCommand.Rename, row.Id) is { } refusal)
        {
            e.CancelEdit = true;
            _status.Text = refusal;
            return;
        }

        _editingId = row?.Id;
        _editingText = row?.Content;
    }

    private void OnAfterLabelEdit(object? sender, LabelEditEventArgs e)
    {
        // The list is rebuilt from the presenter before this returns, and the control then indexes
        // the edited row again — which throws if the rebuild dropped or moved it. Cancelling the
        // control's own commit on every path leaves the repaint to us.
        e.CancelEdit = true;

        var id = _editingId;
        var opened = _editingText;
        _editingId = null;
        _editingText = null;

        var text = e.Label;

        // Compare against what the editor was opened with, not the latest published content: a sync
        // may have renamed this task elsewhere while the box was open, and closing it unchanged
        // must not push that remote rename back.
        if (id is null || string.IsNullOrWhiteSpace(text) || text == opened)
        {
            OnRowsChanged(); // catch up on anything a sync published while the edit was open
            return;
        }

        Guarded(() => _presenter.Rename(id, text));
    }

    /// <summary>
    /// Asks when a task is due. A property so a test can answer without a dialog to click; the
    /// window sets it to the real one as it's built.
    /// </summary>
    /// <remarks>
    /// Given the task and the due date as the box opens on it, and answers with the words to set it
    /// to — empty to clear it — or null when the dialog was cancelled.
    /// </remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<TaskRow, string, string?> AskForDue { get; set; }

    /// <summary>Asks for a due date and applies it. Returns false when nothing was changed.</summary>
    /// <remarks>
    /// The row is found by the id the command names rather than read off the selection, for the
    /// same reason the deadline's is.
    /// </remarks>
    private bool PromptForDue(string id)
    {
        if (_presenter.Rows.FirstOrDefault(r => r.Id == id) is not { } row)
            return false;

        var opened = _presenter.DueWritten(id);

        if (AskForDue(row, opened) is not { } answer)
            return false;

        // The dialog closed on what it opened with, or on other words for the same moment, is not a
        // change. Writing anyway would queue a command to Todoist, note it in what you've done, and
        // set a sync going, all for nothing.
        if (answer.Trim() == opened.Trim()
            || (_presenter.ReadDay(answer) is { Kind: DayReadingKind.Day } read && read == _presenter.ReadDay(opened)))
        {
            return false;
        }

        _presenter.SetDueFromText(id, answer);
        return true;
    }

    /// <summary>Puts the due-date dialog up, which is what <see cref="AskForDue"/> is by default.</summary>
    /// <param name="row">The task being asked about</param>
    /// <param name="opened">The due date as the box opens on it</param>
    /// <returns>The words to set the due date to, empty to clear it, or null when cancelled</returns>
    private string? AskDueWithDialog(TaskRow row, string opened)
        => DueForm.Ask(this, row.Content, opened, _presenter.Today, _presenter.ReadDay, _presenter.DatesInEnglish, row.DueOn);

    /// <summary>
    /// Asks when several tasks are due. A property for the reason <see cref="AskForDue"/> is.
    /// </summary>
    /// <remarks>
    /// Given the tasks and the day they're all due, or null when they aren't all due on one, and
    /// answers as <see cref="AskForDue"/> does.
    /// </remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<IReadOnlyList<TaskRow>, DateOnly?, string?> AskForDueOfSeveral { get; set; }

    /// <summary>
    /// Changes the dates of the selected tasks the account holds, and says so when that isn't all
    /// of them.
    /// </summary>
    /// <remarks>
    /// The rest are completed tasks out of the archive, which an edit is declined for. They're left
    /// out before anything is asked, so a dialog counts and describes only what it can change, and
    /// doesn't open at all when that's nothing.
    /// </remarks>
    /// <param name="rows">The tasks selected, top to bottom</param>
    /// <param name="change">Makes the change to the ones held, saying whether it wrote</param>
    /// <returns>True when it wrote</returns>
    private bool ChangeDates(IReadOnlyList<TaskRow> rows, Func<IReadOnlyList<TaskRow>, bool> change)
    {
        var held = rows.Where(r => _presenter.HasTask(r.Id)).ToList();

        if (held.Count == 0)
        {
            _status.Text = Strings.DatesCompletedRefused;
            return false;
        }

        if (!change(held)) return false;

        if (held.Count < rows.Count) _status.Text = Strings.DatesCompletedLeft;

        return true;
    }

    /// <summary>The ids of some tasks, in the order they're given.</summary>
    /// <param name="rows">The tasks</param>
    /// <returns>Their ids</returns>
    private static List<string> Ids(IReadOnlyList<TaskRow> rows) => rows.Select(r => r.Id).ToList();

    /// <summary>Asks for a due date for several tasks and applies it to each.</summary>
    /// <param name="rows">The tasks, top to bottom, all of them held by the account</param>
    /// <returns>False when nothing was changed</returns>
    private bool PromptForDue(IReadOnlyList<TaskRow> rows)
    {
        // One left once the archived ones are out, so it's asked about as one task.
        if (rows is [var only]) return PromptForDue(only.Id);

        if (AskForDueOfSeveral(rows, Shared(rows, r => r.DueOn)) is not { } answer) return false;

        var ids = Ids(rows);

        return _presenter.ReadDay(answer).Kind switch
        {
            DayReadingKind.Blank => ClearDue(ids),

            // Nobody here knows whether the words are a repeat or a day, so either way the repeats
            // they replace are asked about.
            DayReadingKind.Unread => MayEndRepeats(ids, nameof(Strings.ReplaceRepeats_Other))
                && _presenter.SetDueFromText(ids, answer, replaceRepeats: true),

            _ => _presenter.SetDueFromText(ids, answer),
        };
    }

    /// <summary>Puts the due-date dialog up for several tasks, which is what <see cref="AskForDueOfSeveral"/> is by default.</summary>
    /// <remarks>
    /// It opens on the day alone, even when they share a time or a repeat. Each task keeps its own
    /// of those unless it's given another, so a time shown in the box and then taken out of it
    /// would look as if it had been taken off them.
    /// </remarks>
    /// <param name="rows">The tasks being asked about</param>
    /// <param name="day">The day they're all due, or null</param>
    /// <returns>The words to set the due dates to, empty to clear them, or null when cancelled</returns>
    private string? AskDueOfSeveralWithDialog(IReadOnlyList<TaskRow> rows, DateOnly? day)
        => DueForm.Ask(
            this,
            Plurals.Format(Strings.ResourceManager, nameof(Strings.TasksCount_Other), rows.Count),
            day is { } shared ? QuickAddParser.Written(shared, null, _presenter.DatesInEnglish) : string.Empty,
            _presenter.Today,
            _presenter.ReadDay,
            _presenter.DatesInEnglish,
            day,
            new DueForm.Several(rows.Any(r => r.Due.Length > 0), rows.Any(r => r.IsRecurring)));

    /// <summary>
    /// Asks before ending repeats by clearing or replacing several due dates, so a test can answer
    /// without a box to click. Null asks with the real one.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, bool>? AskBeforeEndingRepeats { get; set; }

    /// <summary>
    /// Takes the due date off several tasks, asking first when any of them repeats.
    /// </summary>
    /// <remarks>
    /// A repeat is part of the due date and goes with it. In a selection, the one that repeats is
    /// easy to miss, and Ctrl+Z is only any use to somebody who saw it go.
    /// </remarks>
    /// <param name="ids">The tasks</param>
    /// <returns>False when nothing was changed</returns>
    private bool ClearDue(IReadOnlyList<string> ids)
        => MayEndRepeats(ids, nameof(Strings.ClearDueRepeats_Other)) && _presenter.ClearDue(ids);

    /// <summary>Asks before a change that would end the repeat of any of several tasks.</summary>
    /// <param name="ids">The tasks</param>
    /// <param name="question">The name of the question's <c>_Other</c> entry, which is given how many repeat</param>
    /// <returns>True when none of them repeats, or the user said to go ahead</returns>
    private bool MayEndRepeats(IReadOnlyList<string> ids, string question)
    {
        if (_presenter.RepeatingAmong(ids) is not (var repeating and > 0)) return true;

        var asked = Plurals.Format(Strings.ResourceManager, question, repeating);
        return AskBeforeEndingRepeats?.Invoke(asked) ?? Confirm(asked);
    }

    /// <summary>The day several tasks all have, or null when they differ or have none.</summary>
    /// <param name="rows">The tasks</param>
    /// <param name="dayOf">The day to compare: when it's due, or its deadline</param>
    /// <returns>The day</returns>
    private static DateOnly? Shared(IReadOnlyList<TaskRow> rows, Func<TaskRow, DateOnly?> dayOf)
        => rows.Select(dayOf).Distinct().ToList() is [var only] ? only : null;

    /// <summary>
    /// Asks for the day a task has to be finished by. A property so a test can answer without a
    /// dialog to click; the window sets it to the real one as it's built.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<TaskRow, (bool Answered, DateOnly? Day)> AskForDeadline { get; set; }

    /// <summary>
    /// Ticks a task off, or puts it back, from the box on its row.
    /// </summary>
    /// <remarks>
    /// The row is found by the id the box belongs to rather than read off the selection: clicking
    /// a box deliberately leaves the selection where it was, so the two are usually different rows.
    /// </remarks>
    /// <param name="id">The task whose box was clicked</param>
    private void TickOff(string id)
    {
        Noticed();

        if (_presenter.Rows.FirstOrDefault(r => r.Id == id) is not { } row)
            return;

        if (row.Completed)
            _presenter.Reopen(id);
        else
            _presenter.Complete(id);
    }

    /// <summary>
    /// Puts a task down where it was dragged to.
    /// </summary>
    /// <remarks>
    /// The pointer only offered the drop because the presenter said it could be made, so a refusal
    /// here means something changed in between, such as a sync taking away the task it was dropped
    /// by. Said, because otherwise the drop looks like it was ignored.
    /// </remarks>
    /// <param name="id">The task that was dragged</param>
    /// <param name="target">Where it was let go</param>
    private void Dropped(string id, DropTarget target)
    {
        Noticed();

        if (!_presenter.Drop(id, target))
            _status.Text = Strings.DragTaskFailed;
    }

    /// <summary>Puts a project or section down where it was dragged to in the sidebar.</summary>
    /// <remarks>Refused only when something changed during the drag, as with a task dropped in the outline.</remarks>
    /// <param name="dragged">The row that was dragged</param>
    /// <param name="beside">The row it was let go next to</param>
    /// <param name="after">Whether it goes after that row rather than before it</param>
    private void DroppedInSidebar(SidebarNode dragged, SidebarNode beside, bool after)
    {
        Noticed();

        if (!_presenter.DropInSidebar(dragged, beside, after))
            _status.Text = Strings.DragFailed;
    }

    /// <summary>Moves a task dragged out of the outline to the project or section it was let go on.</summary>
    /// <param name="id">The task that was dragged</param>
    /// <param name="node">The row it was let go on</param>
    private void DroppedOnSidebar(string id, SidebarNode node)
    {
        Noticed();

        if (!_presenter.DropTaskOn(id, node))
            _status.Text = Strings.DragTaskFailed;
    }

    /// <summary>
    /// Whether the timer that takes ticked-off tasks away is running, so a test can ask without
    /// waiting out the seconds it takes.
    /// </summary>
    internal bool DroppingTicked => _tickedIdle.Enabled;

    /// <summary>Asks for a deadline and applies it. Returns false when nothing was changed.</summary>
    /// <remarks>
    /// The row is found by the id the command names rather than read off the selection: the two are
    /// the same row today, and a dialog headed with one task while writing to another is not a thing
    /// to leave resting on that.
    /// </remarks>
    private bool PromptForDeadline(string id)
    {
        if (_presenter.Rows.FirstOrDefault(r => r.Id == id) is not { } row)
            return false;

        var (answered, day) = AskForDeadline(row);

        // A dialog closed on the day it opened with is not a change. Writing anyway would queue a
        // command to Todoist, note it in what you've done, and set a sync going, all for nothing.
        if (!answered || day == row.DeadlineOn)
            return false;

        return _presenter.SetDeadline(id, day);
    }

    /// <summary>Puts the deadline dialog up, which is what <see cref="AskForDeadline"/> is by default.</summary>
    /// <param name="row">The task being asked about</param>
    /// <returns>Whether a day was settled on, and which — null being a deadline cleared</returns>
    private (bool Answered, DateOnly? Day) AskWithDialog(TaskRow row)
        => DeadlineForm.Ask(this, row.Content, row.DeadlineOn, _presenter.Today, _presenter.ReadDay, _presenter.DatesInEnglish, out var day)
            ? (true, day)
            : (false, null);

    /// <summary>
    /// Asks for the day several tasks have to be finished by. A property for the reason
    /// <see cref="AskForDeadline"/> is.
    /// </summary>
    /// <remarks>Given the tasks and the deadline they all have, or null when they differ or have none.</remarks>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<IReadOnlyList<TaskRow>, DateOnly?, (bool Answered, DateOnly? Day)> AskForDeadlineOfSeveral { get; set; }

    /// <summary>Asks for a deadline for several tasks and applies it to each.</summary>
    /// <param name="rows">The tasks, top to bottom, all of them held by the account</param>
    /// <returns>False when nothing was changed</returns>
    private bool PromptForDeadline(IReadOnlyList<TaskRow> rows)
    {
        if (rows is [var only]) return PromptForDeadline(only.Id);

        var (answered, day) = AskForDeadlineOfSeveral(rows, Shared(rows, r => r.DeadlineOn));

        return answered && _presenter.SetDeadline(Ids(rows), day);
    }

    /// <summary>Puts the deadline dialog up for several tasks, which is what <see cref="AskForDeadlineOfSeveral"/> is by default.</summary>
    /// <param name="rows">The tasks being asked about</param>
    /// <param name="current">The deadline they all have, or null</param>
    /// <returns>Whether a day was settled on, and which — null being the deadlines cleared</returns>
    private (bool Answered, DateOnly? Day) AskOfSeveralWithDialog(IReadOnlyList<TaskRow> rows, DateOnly? current)
        => DeadlineForm.Ask(
            this,
            Plurals.Format(Strings.ResourceManager, nameof(Strings.TasksCount_Other), rows.Count),
            current,
            _presenter.Today,
            _presenter.ReadDay,
            _presenter.DatesInEnglish,
            out var day,
            rows.Any(r => r.DeadlineOn is not null))
            ? (true, day)
            : (false, null);

    /// <summary>Runs a command on a task, for a test with no keyboard or menu to reach it by.</summary>
    /// <param name="command">The command to run</param>
    /// <param name="id">The task to run it on</param>
    /// <returns>True when it changed something the server has yet to hear about</returns>
    internal bool RunOnTask(AppCommand command, string id) => RunTaskCommand(command, id);

    /// <summary>Shows the reminders on a task.</summary>
    /// <returns>True when one was added or removed.</returns>
    private bool ShowReminders(string id)
        => _outline.SelectedRow is { } row && ReminderForm.Show(this, _presenter, id, row.Content);

    /// <summary>
    /// Asks which project or section a task should go to, and sends it there.
    /// </summary>
    /// <remarks>
    /// The view can then stop showing it, and usually will: moving a task out of the project on
    /// screen is most of what this is for. A row that vanishes reads as a task that was deleted, so
    /// it says where it went. One the view still shows is put back under the cursor, since it'll
    /// have landed last among its new siblings and could be anywhere in the list.
    /// </remarks>
    /// <param name="id">The task to move</param>
    /// <returns>True when it was moved</returns>
    private bool MoveElsewhere(string id)
    {
        if (_outline.SelectedRow is not { } row)
            return false;

        // Greyed in the menus, but the keystroke reaches this without one having opened. Said before
        // the picker rather than after it, so nobody chooses somewhere only to be told it was no use.
        if (!_presenter.HasTask(id))
        {
            _status.Text = Strings.MoveCompletedRefused;
            return false;
        }

        if (MoveTaskForm.Pick(this, row.Content, _presenter.DestinationsFor(id), _theme) is not { } destination)
            return false;

        // Only reached when something changed while the picker was open: it won't confirm the place
        // the task already sits, so what's gone is the task or where it was going.
        if (!_presenter.MoveTo(id, destination))
        {
            _status.Text = Strings.MoveTargetGone;
            return false;
        }

        if (_outline.Rows.Any(r => r.Id == id))
            _outline.SelectId(id);
        else
            _status.Text = string.Format(CultureInfo.CurrentCulture, Strings.MovedNotShown, destination.Path);

        return true;
    }

    /// <summary>Sends several tasks to another project or section together.</summary>
    /// <param name="ids">The tasks, top to bottom</param>
    /// <returns>True when any of them moved</returns>
    private bool MoveElsewhere(IReadOnlyList<string> ids)
    {
        // Refused whole rather than moving the rest: a completed task left behind where it was would
        // look like the move hadn't worked for it.
        if (!ids.All(_presenter.HasTask))
        {
            _status.Text = Strings.MoveCompletedRefused;
            return false;
        }

        var heading = Plurals.Format(Strings.ResourceManager, nameof(Strings.TasksCount_Other), ids.Count);
        if (MoveTaskForm.Pick(this, heading, _presenter.DestinationsFor(ids), _theme) is not { } destination) return false;

        if (_presenter.MoveTo(ids, destination) == 0)
        {
            _status.Text = Strings.MoveTargetGoneSeveral;
            return false;
        }

        // The ones still in view stay selected by themselves. Only when none is left is there
        // anything to say about where they went.
        if (!_outline.Rows.Any(r => ids.Contains(r.Id)))
        {
            _status.Text = string.Format(CultureInfo.CurrentCulture, Strings.MovedNotShown, destination.Path);
        }

        return true;
    }

    /// <summary>Ticks the labels on a task, creating any the account doesn't have yet.</summary>
    private bool PickLabels(string id)
    {
        if (_outline.SelectedRow is not { } row)
            return false;

        var known = _presenter.Labels.Select(l => l.Name).ToList();
        var picked = LabelPickerForm.Pick(this, row.Content, known, row.Labels);
        if (picked is null)
            return false;

        // Opening the picker and pressing OK unchanged is not an edit. Writing anyway would queue a
        // command that owns this task until it lands, and a web-side edit arriving in the meantime
        // would be dropped for nothing.
        if (picked.Count == row.Labels.Count && !picked.Except(row.Labels, StringComparer.OrdinalIgnoreCase).Any())
            return false;

        // A name the user typed has to become a label first, so the item_update that follows refers
        // to something the account has. Names the task already wore are left alone: the picker
        // carries those so they aren't stripped, not so they're adopted into the account.
        var fresh = picked
            .Where(p => !known.Contains(p, StringComparer.OrdinalIgnoreCase))
            .Where(p => !row.Labels.Contains(p, StringComparer.OrdinalIgnoreCase));

        foreach (var name in fresh)
            _presenter.AddLabel(name);

        _presenter.SetLabels(id, picked);
        return true;
    }

    // ---- Plumbing ------------------------------------------------------------------------------

    /// <remarks>
    /// Each step guarded on its own, since this runs from an async void handler with nothing above
    /// it to catch: a layout that can't be put back is no reason not to load, and a load that fails
    /// is no reason not to start syncing.
    /// </remarks>
    private async Task LoadAsync()
    {
        Guarded(() =>
        {
            // Restored here rather than in the constructor: before the splitter is parented and sized
            // it clamps the distance against the container's default width and silently sticks there.
            var least = AtScale(StartupLayout.SidebarLeast);
            _split.SplitterDistance = Math.Clamp(
                AtScale(_settings.View.SidebarWidth ?? StartupLayout.SidebarWidth),
                least,
                Math.Max(least, ClientSize.Width - AtScale(StartupLayout.OutlineLeast)));
            ApplyPanelSizes();

            // After the sidebar, whose width decides what the outline is left with.
            _outline.LayColumns(_savedColumns.ToDictionary(c => c.Key, c => AtScale(c.Value)), _savedShown);
        });

        PerfTrace.Mark("layout");
        Guarded(_presenter.ShowCached);
        PerfTrace.Mark("rows");

        // Not until the window's painted. Up to its first wait, a sync runs on this thread, and
        // setting up the request — the proxy, the connection handler, the body — was about 25 ms on
        // the way to the first paint, for a reply that can't be on screen any sooner.
        await _painted.Task;

        // The loop's told what the first sync asked for. Otherwise it starts on its ordinary
        // interval, and a token that couldn't be read yet waited 45 seconds, or for ever in manual
        // mode, rather than being tried again in ten.
        SyncOutcome? first = null;
        await GuardedAsync(async () => first = await _presenter.SyncAsync(_cts.Token));
        Guarded(() => _scheduler.Start(first));
    }

    /// <summary>Done once the window's first paint has been dealt with, for the first sync to wait on.</summary>
    private readonly TaskCompletionSource _painted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Guarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private async Task<bool> GuardedAsync(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            Report(ex);
            return false;
        }
    }

    /// <summary>
    /// Says on the status bar that something failed, and writes it to the log.
    /// </summary>
    /// <param name="ex">What went wrong</param>
    /// <param name="background">Whether it was a background sync rather than something the user asked for</param>
    private void Report(Exception ex, bool background = false)
    {
        if (IsDisposed)
            return;

        // Once the token is gone every later sync and write fails the same way; keep the message
        // that tells the user what to do rather than replacing it with the consequence. Only that
        // way, though: anything else going wrong meanwhile is still said and written down.
        if (ex is TodoistAuthException && _presenter.ReconnectNeeded)
        {
            RenderStatus();
            return;
        }

        // Turned down rather than gone wrong: the account isn't allowed to make the change. Said in
        // its own words, and not logged as though something broke.
        if (ex is NotPermittedException)
        {
            _status.Text = ex.Message;
            return;
        }

        // What the caller was doing — a background sync, or whatever the user asked for — is the
        // difference between two identical-looking lines in the log. The log stays in English
        // whatever the window says, since it's what gets read when somebody reports a problem.
        if (ex is not OperationCanceledException)
            _shell.Log.Error(background ? "Background sync failed" : "Something went wrong", ex);

        _status.Text = ex switch
        {
            OperationCanceledException => _status.Text, // window closed mid-flight
            _ => string.Format(
                CultureInfo.CurrentCulture,
                background ? Strings.StatusSyncFailed : Strings.StatusSomethingWrong,
                ex.Message),
        };
    }
}
