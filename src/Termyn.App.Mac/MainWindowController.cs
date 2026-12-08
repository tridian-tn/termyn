using System.Globalization;
using CoreGraphics;
using Termyn.Core.Api;
using Termyn.Core.Logging;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The main window: a sidebar of views beside the tasks in the selected one, under a unified
/// toolbar, with the view's name as the title and how the sync stands as the subtitle.
/// </summary>
/// <remarks>
/// A subtitle rather than the Windows app's status bar, which isn't a thing Mac apps have: Mail
/// says how its accounts stand in the same place. The window's size and the sidebar's width are
/// AppKit's to remember, by autosave name.
///
/// The menus reach the window through the responder chain, and it answers the ones about tasks
/// with <see cref="TaskCommands"/>, validating each before it's shown so its name, tick and
/// whether it's enabled are the presenter's.
/// </remarks>
internal sealed class MainWindowController : NSWindowController
{
    private const string FrameName = "Main";
    private const string NewTaskItemId = "NewTask";
    private const string SyncItemId = "Sync";
    private const string StyleItemId = "ViewStyle";
    private const string SortItemId = "Sort";
    private const string SearchItemId = "Search";
    private const string InspectorItemId = "Inspector";

    /// <summary>What shows and hides the inspector, from the View menu and the toolbar.</summary>
    public const string ToggleInspector = "toggleInspector:";

    /// <summary>What opens the inspector on the description, from the View menu.</summary>
    public const string ShowDescription = "showDescription:";

    /// <summary>What opens the inspector on the comments, from the View menu.</summary>
    public const string ShowComments = "showComments:";

    /// <summary>What the toolbar's list-or-table control sends when one of its two is chosen.</summary>
    private const string StyleChosen = "styleChosen:";

    private readonly MainPresenter _presenter;
    private readonly SyncScheduler _scheduler;
    private readonly ILog _log;
    private readonly AuthPresenter _auth;
    private readonly Action<TokenCheck> _switchAccount;
    private readonly TaskCommands _commands;
    private readonly SidebarCommands _edits;
    private readonly SidebarController _sidebar;
    private readonly TaskListController _tasks;
    private readonly SearchSync _search;
    private readonly DetailPane _detail;
    private readonly NSSplitViewItem _inspectorItem;
    private readonly IDisposable _collapsing;
    private readonly Toolbar _toolbar;
    private readonly CancellationTokenSource _cts = new();

    private NSTimer? _ticker;
    private NSTimer? _lingering;
    private NSPopover? _popover;
    private string? _notice;

    /// <summary>The rows there were when the notice was said, which it's taken to be about.</summary>
    private IReadOnlyList<TaskRow>? _noticeRows;
    private NSObject? _activated;
    private NSObject? _woke;

    /// <param name="switchAccount">Forgets this account for another's token, once the user has agreed</param>
    /// <param name="downloads">The folder a saved attachment goes in, or null for the user's Downloads</param>
    /// <param name="showAfterDownloading">Whether Finder shows a saved attachment, read as each lands; null for always</param>
    public MainWindowController(
        MainPresenter presenter,
        SyncScheduler scheduler,
        AuthPresenter auth,
        ILog log,
        Action<TokenCheck> switchAccount,
        Func<string>? downloads = null,
        Func<bool>? showAfterDownloading = null)
        : base(new NSWindow(
            new CGRect(0, 0, 1180, 640),
            NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.Miniaturizable
                | NSWindowStyle.Resizable | NSWindowStyle.FullSizeContentView,
            NSBackingStore.Buffered,
            deferCreation: false))
    {
        _presenter = presenter;
        _scheduler = scheduler;
        _log = log;
        _auth = auth;
        _switchAccount = switchAccount;
        _commands = new TaskCommands(presenter, log, Say)
        {
            OpenDue = OpenDue,
            OpenDeadline = OpenDeadline,
            OpenReminders = OpenReminders,
            OpenNewTask = OpenNewTask,
            OpenNewSubtask = OpenNewSubtask,
            OpenLabels = OpenLabels,
            OpenMoveTo = OpenMoveTo,
            OpenProjectOf = OpenProjectOf,
        };
        _edits = new SidebarCommands(presenter, _commands, Say)
        {
            Confirm = Confirm,
            AskName = AskName,
        };
        _search = new SearchSync(presenter, _commands.Guarded);
        _sidebar = new SidebarController(key => OpenView(() => _presenter.SelectByKey(key)), _commands, _edits);
        _tasks = new TaskListController(_commands);
        _detail = new DetailPane(presenter, _commands.Guarded) { Switched = comments => ViewHalf(comments, clicked: true) };

        var comments = _detail.CommentsPane;
        comments.Confirm = Confirm;
        comments.Tell = Tell;
        comments.Say = Say;
        comments.PickFile = PickFile;
        if (downloads is not null)
            comments.DownloadsFolder = downloads;
        if (showAfterDownloading is not null)
            comments.ShowAfterDownloading = showAfterDownloading;

        // The pane follows the task picked out as it's picked, not only at the next render.
        _tasks.SelectionChanged = FollowSelection;

        var split = new NSSplitViewController();
        var sidebarItem = NSSplitViewItem.CreateSidebar(_sidebar);
        sidebarItem.MinimumThickness = 180;
        sidebarItem.MaximumThickness = 360;
        split.AddSplitViewItem(sidebarItem);
        split.AddSplitViewItem(NSSplitViewItem.FromViewController(_tasks));

        // An inspector beside the list, as Mail and Notes keep theirs, shut until asked for.
        _inspectorItem = NSSplitViewItem.CreateInspector(_detail);
        _inspectorItem.MinimumThickness = 240;
        _inspectorItem.MaximumThickness = 520;
        _inspectorItem.Collapsed = true;
        split.AddSplitViewItem(_inspectorItem);

        // However it's shut or opened: the menu, the toolbar, or the divider dragged shut.
        _detail.Open = false;
        _collapsing = _inspectorItem.AddObserver("collapsed", NSKeyValueObservingOptions.New, _ => InspectorCollapsedChanged());
        split.SplitView.AutosaveName = "MainSplit";

        _toolbar = new Toolbar(() => _tasks.Style, _search.Field);
        var window = Window;
        window.ContentViewController = split;
        window.MinSize = new CGSize(600, 380);
        window.ToolbarStyle = NSWindowToolbarStyle.Unified;
        window.Toolbar = new NSToolbar("Main")
        {
            Delegate = _toolbar,
            DisplayMode = NSToolbarDisplayMode.Icon,
            AllowsUserCustomization = false,
        };

        // The frame AppKit saved last time, or a sensible one centred on a first launch.
        if (!window.SetFrameUsingName(FrameName))
        {
            window.SetContentSize(new CGSize(1180, 640));
            window.Center();
        }

        window.FrameAutosaveName = FrameName;
    }

    /// <summary>Shows the cache straight away, then syncs, then hands over to the background loop.</summary>
    /// <param name="savedKey">The view the last session ended on</param>
    /// <param name="showDescription">Whether the inspector was open when the app last closed</param>
    public async void Start(string? savedKey, bool showDescription = false)
    {
        _inspectorItem.Collapsed = !showDescription;
        _presenter.RestoreView(savedKey);
        _presenter.RowsChanged += OnRowsChanged;
        _presenter.StatusChanged += OnStatusChanged;
        _scheduler.SyncFailed += OnSyncFailed;
        Render();
        Window.MakeFirstResponder(_tasks.FocusView);

        // Republished each minute so "Synced 3m ago" keeps telling the truth between syncs.
        _ticker = NSTimer.CreateRepeatingScheduledTimer(60, _ => _presenter.PublishStatus());

        // A token out of reach is most often a Keychain waiting on its prompt, or a Mac waiting to
        // be unlocked, so coming back to the app or the Mac waking is the moment to try again —
        // rather than leaving it to the next round of the loop.
        _activated = NSNotificationCenter.DefaultCenter.AddObserver(NSApplication.DidBecomeActiveNotification, _ => RetryForToken());
        _woke = NSWorkspace.SharedWorkspace.NotificationCenter.AddObserver(NSWorkspace.DidWakeNotification, _ => RetryForToken());

        SyncOutcome? first = null;
        try
        {
            // A token out of reach doesn't throw: the presenter says it's waiting, and what it
            // returns has the loop try again soon.
            first = await _presenter.LoadAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (TodoistAuthException) when (_presenter.ReconnectNeeded)
        {
            // Turned away, which the presenter says from here on.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OnSyncFailed(ex);
        }

        _scheduler.Start(first);
    }

    /// <summary>Stops listening, so nothing arrives for a window on its way out.</summary>
    public void Stop()
    {
        // What's being written goes before anything else does, and a file on its way stops.
        _detail.DescriptionPane.Save();
        _detail.CommentsPane.Stop();
        _cts.Cancel();
        _ticker?.Invalidate();
        _lingering?.Invalidate();
        if (_activated is not null)
            NSNotificationCenter.DefaultCenter.RemoveObserver(_activated);
        if (_woke is not null)
            NSWorkspace.SharedWorkspace.NotificationCenter.RemoveObserver(_woke);
        _presenter.RowsChanged -= OnRowsChanged;
        _presenter.StatusChanged -= OnStatusChanged;
        _scheduler.SyncFailed -= OnSyncFailed;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _collapsing.Dispose();

        base.Dispose(disposing);
    }

    [Export(TaskMenu.Action)]
    private void RunTaskCommand(NSMenuItem sender) => _commands.Run(TaskMenu.CommandOf(sender), _tasks.SelectedId);

    [Export(MainMenu.ShowToday)]
    private void ShowToday(NSObject sender) => OpenView(() => _presenter.Select(ViewSelection.Of(SmartView.Today)));

    [Export(MainMenu.ShowUpcoming)]
    private void ShowUpcoming(NSObject sender) => OpenView(() => _presenter.Select(ViewSelection.Of(SmartView.Upcoming)));

    [Export(MainMenu.ShowInbox)]
    private void ShowInbox(NSObject sender) => OpenView(() => _presenter.Select(ViewSelection.Of(SmartView.Inbox)));

    [Export(MainMenu.SyncNow)]
    private void SyncNow(NSObject sender) => _scheduler.RequestNow();

    [Export(MainMenu.OpenProjectPage)]
    private void OpenProjectPage(NSObject sender)
        => NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl("https://github.com/tridian-tn/termyn"));

    [Export(NewTaskAction)]
    private void NewTaskClicked(NSObject sender) => _commands.Run(AppCommand.NewTask, null);

    [Export(MainMenu.NewProject)]
    private void NewProject(NSObject sender) => _edits.Run(AppCommand.NewProject, null);

    /// <summary>
    /// Puts the cursor in the toolbar's search field, showing the toolbar first if it's been hidden.
    /// </summary>
    [Export(MainMenu.Find)]
    private void FindTasks(NSObject sender)
    {
        if (Window.Toolbar is { Visible: false } toolbar)
            toolbar.Visible = true;

        _toolbar.SearchItem?.BeginSearchInteraction();
    }

    /// <summary>
    /// Opens a view, sending first any search still waiting on the typing to pause, so it's dropped
    /// with the view it was over rather than landing on this one.
    /// </summary>
    private void OpenView(Action open)
    {
        _search.Flush();
        open();
    }

    /// <summary>Opens the project a task is in, with the task selected and the keyboard in the list.</summary>
    private void OpenProjectOf(string id) => OpenView(() =>
    {
        if (_commands.ShowInProject(id)) Window.MakeFirstResponder(_tasks.FocusView);
    });

    [Export(MainMenu.ShowCompleted)]
    private void ShowCompletedClicked(NSObject sender) => ToggleCompleted();

    [Export(MainMenu.PreviousView)]
    private void PreviousView(NSObject sender) => OpenView(() => _presenter.SelectAdjacent(-1));

    [Export(MainMenu.NextView)]
    private void NextView(NSObject sender) => OpenView(() => _presenter.SelectAdjacent(1));

    [Export(MainMenu.Palette)]
    private void OpenPalette(NSObject sender) => OpenPalette();

    /// <summary>Opens the palette over the list, as the new-task popover opens with no toolbar.</summary>
    private void OpenPalette()
    {
        var content = new PaletteController(_presenter.Palette, RunPaletteEntry, ClosePopover);
        Popover(content).Show(_tasks.View.Bounds, _tasks.View, NSRectEdge.MaxYEdge);
    }

    /// <summary>
    /// Goes where a palette entry points, or does what it names, the same way the menus do it, so the
    /// palette can't be the one place an action means something slightly different.
    /// </summary>
    internal void RunPaletteEntry(PaletteEntry entry)
    {
        if (entry.Selection is { } selection)
        {
            OpenView(() => _commands.Guarded(() => _presenter.Select(selection)));
            Window.MakeFirstResponder(_tasks.FocusView);
            return;
        }

        switch (entry.Command)
        {
            case AppCommand.NewTask:
            case AppCommand.Undo:
            case AppCommand.Redo:
                _commands.Run(entry.Command, null);
                break;

            case AppCommand.NewProject:
            case AppCommand.NewSection:
                _edits.Run(entry.Command, _sidebar.SelectedNode);
                break;

            case AppCommand.SyncNow:
                _scheduler.RequestNow();
                break;

            case AppCommand.ToggleCompleted:
                ToggleCompleted();
                break;

            case AppCommand.ToggleSubtasks:
                ToggleSubtasks(this);
                break;

            case AppCommand.GroupBySection:
                ToggleGroupBySection(this);
                break;

            case AppCommand.About:
                NSApplication.SharedApplication.OrderFrontStandardAboutPanel(this);
                break;

            case AppCommand.Reconnect:
                Reconnect();
                break;

            // The app's rather than the window's, so sent the way their menu items send them, to
            // be answered at the end of the responder chain.
            case AppCommand.Settings:
                AppAction(MainMenu.ShowSettings);
                break;

            case AppCommand.CheckForUpdates:
                AppAction(MainMenu.CheckForUpdates);
                break;

            case AppCommand.SignOut:
                AppAction(MainMenu.SignOut);
                break;
        }
    }

    /// <summary>Sends a menu action down the responder chain from this window, as its item would.</summary>
    private void AppAction(string action)
        => NSApplication.SharedApplication.SendAction(new ObjCRuntime.Selector(action), null, this);

    /// <summary>
    /// Shows finished tasks in the list, or hides them, saying so while they're fetched.
    /// </summary>
    /// <remarks>
    /// The fetch is a round trip over months of history, so the subtitle says it's under way. Not
    /// for a press that calls a fetch off, which isn't one starting; and "fetching" is taken down
    /// again then, since the fetch called off says nothing more.
    /// </remarks>
    internal async void ToggleCompleted()
    {
        // Held for as long as this fetch is out rather than said like a notice, which the next
        // publish takes down: a sync landing halfway took it down with the tasks still to come.
        // What was said about the last try is over: this is a new one.
        var starting = !_presenter.ShowingCompleted && !_presenter.FetchingCompleted;
        if (starting)
        {
            _fetches++;
            _notice = null;
            RenderStatus();
        }

        try
        {
            // Not for a rate limit, which isn't a lost connection: the status says Todoist asked to
            // wait. Asked of this fetch rather than of the status, which can still be showing a
            // pause from an earlier one when this one finds the network gone.
            if (await _presenter.ShowOrHideCompletedAsync(_cts.Token) == CompletedToggle.Offline)
                Say(Strings.CompletedOffline);
        }
        catch (OperationCanceledException)
        {
            // The window closing, which has nothing left to say it in.
        }
        catch (TodoistAuthException)
        {
            // Said by the banner.
        }
        catch (Exception ex)
        {
            _log.Error("Completed tasks couldn't be fetched.", ex);
            Say(string.Format(CultureInfo.CurrentCulture, Strings.ChangeFailed, ex.Message));
        }
        finally
        {
            if (starting)
            {
                _fetches--;
                RenderStatus();
            }
        }
    }

    /// <summary>
    /// How many fetches of completed tasks are out, which the subtitle says while there are any. A
    /// press that calls one off doesn't add one, and its own ends when the presenter lets it go.
    /// </summary>
    private int _fetches;

    /// <summary>Whether the subtitle says completed tasks are being fetched, for a test.</summary>
    internal bool SayingFetching => _fetches > 0;

    /// <summary>A section in whichever project the sidebar is on, wherever the focus is.</summary>
    [Export(MainMenu.NewSection)]
    private void NewSection(NSObject sender) => _edits.Run(AppCommand.NewSection, _sidebar.SelectedNode);

    /// <summary>
    /// Asks in a sheet before something that can't be taken back, with the button that goes ahead
    /// named for what it does and marked as destructive, and Cancel the one Return presses.
    /// </summary>
    private void Confirm(SidebarCommands.Question question, Action go)
    {
        var alert = new NSAlert
        {
            AlertStyle = NSAlertStyle.Warning,
            MessageText = question.Title,
            InformativeText = question.Detail,
        };

        var goButton = alert.AddButton(question.Go);
        goButton.HasDestructiveAction = true;
        goButton.KeyEquivalent = string.Empty;
        alert.AddButton(Strings.Cancel).KeyEquivalent = "\r";

        alert.BeginSheetForResponse(Window, response =>
        {
            if (response == (nint)(long)NSAlertButtonReturn.First)
                go();
        });
    }

    /// <summary>Says something that needs saying in a sheet, with what more there is to say under it.</summary>
    private void Tell(string message, string detail)
    {
        var alert = new NSAlert { MessageText = message, InformativeText = detail };
        alert.BeginSheetForResponse(Window, _ => { });
    }

    /// <summary>Asks for a file to attach in a sheet, and hands on the one picked.</summary>
    private void PickFile(Action<string> picked)
    {
        var panel = NSOpenPanel.OpenPanel;
        panel.CanChooseFiles = true;
        panel.CanChooseDirectories = false;
        panel.AllowsMultipleSelection = false;
        panel.Message = Strings.AttachPickerMessage;
        panel.Prompt = Strings.AttachPickerGo;

        panel.BeginSheet(Window, response =>
        {
            if (response == (nint)(long)NSModalResponse.OK && panel.Url?.Path is { } path)
                picked(path);
        });
    }

    /// <summary>Asks for a name in a sheet, and hands it on unless it was left blank or cancelled.</summary>
    private void AskName(SidebarCommands.NameRequest request, Action<string> named)
    {
        var field = new NSTextField(new CGRect(0, 0, 260, 24)) { PlaceholderString = string.Empty };
        var alert = new NSAlert
        {
            MessageText = request.Title,
            InformativeText = request.Prompt,
            AccessoryView = field,
        };

        alert.AddButton(request.Go);
        alert.AddButton(Strings.Cancel);
        alert.Window.InitialFirstResponder = field;

        alert.BeginSheetForResponse(Window, response =>
        {
            var name = field.StringValue.Trim();
            if (response == (nint)(long)NSAlertButtonReturn.First && name.Length > 0)
                named(name);
        });
    }

    [Export(ViewMenus.ShowAsList)]
    private void ShowAsList(NSObject sender) => ShowStyle(TaskViewStyle.List);

    [Export(ViewMenus.ShowAsTable)]
    private void ShowAsTable(NSObject sender) => ShowStyle(TaskViewStyle.Table);

    [Export(StyleChosen)]
    private void StyleClicked(NSToolbarItemGroup sender)
        => ShowStyle(sender.SelectedIndex == (int)TaskViewStyle.Table ? TaskViewStyle.Table : TaskViewStyle.List);

    /// <summary>Lays the tasks out as a list or a table, and has the toolbar's control say which.</summary>
    private void ShowStyle(TaskViewStyle style)
    {
        _tasks.SetStyle(style);
        if (_toolbar.StyleItem is { } group)
            group.SelectedIndex = (int)_tasks.Style;
    }

    /// <summary>
    /// Sorts by the column an item in Sort By names, the way the tasks already point — or from the
    /// top, coming from Todoist's order — as Mail keeps its direction when the column changes.
    /// </summary>
    [Export(ViewMenus.SortBy)]
    private void SortByColumn(NSMenuItem sender)
        => _commands.SortBy(new TaskSort(ViewMenus.ColumnOf(sender), !_presenter.Sort.IsDefault && _presenter.Sort.Descending));

    [Export(ViewMenus.SortAscending)]
    private void SortAscending(NSObject sender)
    {
        if (!_presenter.Sort.IsDefault)
            _commands.SortBy(_presenter.Sort with { Descending = false });
    }

    [Export(ViewMenus.SortDescending)]
    private void SortDescending(NSObject sender)
    {
        if (!_presenter.Sort.IsDefault)
            _commands.SortBy(_presenter.Sort with { Descending = true });
    }

    [Export(ViewMenus.ToggleColumn)]
    private void ToggleColumn(NSMenuItem sender) => _tasks.ToggleColumn(ViewMenus.ColumnOf(sender));

    [Export(ViewMenus.ShowAllColumns)]
    private void ShowAllColumns(NSObject sender) => _tasks.ShowAllColumns();

    [Export(ViewMenus.ResetColumns)]
    private void ResetColumns(NSObject sender) => _tasks.ResetColumns();

    /// <summary>Shows or hides the sub-tasks of the tasks in the open view, where it doesn't have them all anyway.</summary>
    [Export(ViewMenus.Subtasks)]
    private void ToggleSubtasks(NSObject sender)
    {
        if (!_presenter.CanShowSubtasks) return;

        if (_presenter.ShowingSubtasks) _tasks.SelectPickedTask();
        _presenter.SetShowSubtasks(!_presenter.ShowingSubtasks);
    }

    /// <summary>Turns grouping by section on or off, where the open view is a project with sections.</summary>
    [Export(ViewMenus.GroupBySection)]
    private void ToggleGroupBySection(NSObject sender)
    {
        if (_presenter.CanGroupBySection) _presenter.SetGroupBySection(!_presenter.GroupBySection);
    }

    /// <summary>Groups the open view by the column an item in Group By names, or stops grouping it.</summary>
    [Export(ViewMenus.GroupBy)]
    private void GroupByColumn(NSMenuItem sender) => _presenter.GroupBy(ViewMenus.ColumnOf(sender));

    [Export(ViewMenus.ExpandAll)]
    private void ExpandAll(NSObject sender) => _tasks.FoldAll(collapsed: false);

    [Export(ViewMenus.CollapseAll)]
    private void CollapseAll(NSObject sender) => _tasks.FoldAll(collapsed: true);

    /// <summary>
    /// Fills in a task item as its menu is about to show — or its key is about to be pressed — and
    /// says whether it can run. Everything else this window answers can always run.
    /// </summary>
    [Export("validateMenuItem:")]
    private bool ValidateMenuItem(NSMenuItem item)
    {
        var sort = _presenter.Sort;
        var table = _tasks.Style == TaskViewStyle.Table;

        switch (item.Action?.Name)
        {
            case MainMenu.Reconnect:
                return _presenter.ReconnectNeeded;

            // Named for what it'll do, as AppKit names Show Sidebar.
            case ToggleInspector:
                item.Title = _inspectorItem.Collapsed ? Strings.MenuShowInspector : Strings.MenuHideInspector;
                return true;

            // Ticked for the half in front while the inspector's open.
            case ShowDescription:
            case ShowComments:
                var front = !_inspectorItem.Collapsed && _detail.ShowingComments == (item.Action.Name == ShowComments);
                item.State = front ? NSCellStateValue.On : NSCellStateValue.Off;
                return true;

            case MainMenu.NewProject:
                return _edits.State(AppCommand.NewProject, null).Enabled;

            // Ticked while they're shown, as Reminders' own is.
            case MainMenu.ShowCompleted:
                var completed = _commands.State(AppCommand.ToggleCompleted, null);
                item.State = completed.Checked ? NSCellStateValue.On : NSCellStateValue.Off;
                return completed.Enabled;

            // Greyed unless the sidebar's on a project, which is where a section goes.
            case MainMenu.NewSection:
                return _edits.State(AppCommand.NewSection, _sidebar.SelectedNode).Enabled;

            case ViewMenus.ShowAsList:
                item.State = table ? NSCellStateValue.Off : NSCellStateValue.On;
                return true;

            case ViewMenus.ShowAsTable:
                item.State = table ? NSCellStateValue.On : NSCellStateValue.Off;
                return true;

            // Sorting works in the list as well, which has no header to click.
            case ViewMenus.SortBy:
                item.State = sort.Column == ViewMenus.ColumnOf(item) ? NSCellStateValue.On : NSCellStateValue.Off;
                return true;

            case ViewMenus.SortAscending:
                item.State = !sort.IsDefault && !sort.Descending ? NSCellStateValue.On : NSCellStateValue.Off;
                return !sort.IsDefault;

            case ViewMenus.SortDescending:
                item.State = !sort.IsDefault && sort.Descending ? NSCellStateValue.On : NSCellStateValue.Off;
                return !sort.IsDefault;

            // The Task column is always there, ticked and greyed, as Finder's Name column is.
            case ViewMenus.ToggleColumn:
                var column = ViewMenus.ColumnOf(item);
                item.State = _tasks.IsShown(column) ? NSCellStateValue.On : NSCellStateValue.Off;
                return table && column != TaskColumn.Content;

            case ViewMenus.ShowAllColumns:
                return table && !_tasks.AllShown;

            case ViewMenus.ResetColumns:
                return table;

            // Ticked for the open view alone, and greyed where it has every sub-task already, as on
            // Windows.
            case ViewMenus.Subtasks:
                var subtasks = _commands.State(AppCommand.ToggleSubtasks, null);
                item.State = subtasks.Checked ? NSCellStateValue.On : NSCellStateValue.Off;
                return subtasks.Enabled;

            // Ticked for the setting, which holds for every project, and greyed where the open view
            // isn't a project with sections, as on Windows.
            case ViewMenus.GroupBySection:
                var grouping = _commands.State(AppCommand.GroupBySection, null);
                item.State = grouping.Checked ? NSCellStateValue.On : NSCellStateValue.Off;
                return grouping.Enabled;

            // Ticked for the open view's column, None when it isn't grouped by one. Greyed where the
            // view can't be grouped by it, Due in Upcoming say, as on Windows.
            case ViewMenus.GroupBy:
                var by = ViewMenus.ColumnOf(item);
                item.State = _presenter.GroupedBy == by ? NSCellStateValue.On : NSCellStateValue.Off;
                return by == TaskColumn.None ? _presenter.GroupableColumns.Count > 0 : _presenter.CanGroupBy(by);

            case ViewMenus.ExpandAll:
                return _commands.State(AppCommand.ExpandAll, null).Enabled;

            case ViewMenus.CollapseAll:
                return _commands.State(AppCommand.CollapseAll, null).Enabled;

            case TaskMenu.Action:
                break;

            default:
                return true;
        }

        var command = TaskMenu.CommandOf(item);
        var id = _tasks.SelectedId;
        var state = _commands.State(TaskCommands.Gate(command), id);

        item.Title = TaskCommands.Label(command, state, _commands.Row(id));
        item.State = state.Checked ? NSCellStateValue.On : NSCellStateValue.Off;

        // The day a Schedule entry lands on, under its name. Subtitles came in macOS 14.4; before
        // that the entry still works, and the day is in its tooltip.
        if (OperatingSystem.IsMacOSVersionAtLeast(14, 4))
            item.Subtitle = state.Hint ?? string.Empty;
        item.ToolTip = state.Hint;
        return state.Enabled;
    }

    /// <summary>The + in the toolbar, enabled as New Task is.</summary>
    [Export("validateToolbarItem:")]
    private bool ValidateToolbarItem(NSToolbarItem item)
        => item.Identifier != NewTaskItemId || _commands.State(TaskCommands.Gate(AppCommand.NewTask), null).Enabled;

    private const string NewTaskAction = "newTask:";

    // Raised on whichever thread published: the main thread for something the user did, the
    // sync loop's for a background sync. AppKit is only to be touched from the main thread, so
    // both go there, as the Windows window sends both through BeginInvoke.
    private void OnRowsChanged() => BeginInvokeOnMainThread(Render);

    private void OnStatusChanged() => BeginInvokeOnMainThread(RenderStatus);

    private void OnSyncFailed(Exception ex)
    {
        // A token Todoist turned away is said by the banner, and isn't a failure worth a line in
        // the log every time the loop comes round. One out of reach never gets here: the presenter
        // waits it out, and says so in the status.
        if (ex is TodoistAuthException && _presenter.ReconnectNeeded) return;

        _log.Error("A sync failed.", ex);
        BeginInvokeOnMainThread(() => Say(string.Format(CultureInfo.CurrentCulture, Strings.SyncFailed, ex.Message)));
    }

    private void RetryForToken()
    {
        if (_presenter.SyncStatus.State == SyncState.WaitingForToken) _scheduler.RequestNow();
    }

    /// <summary>
    /// Says something in the subtitle until the next publish replaces it — the window's equivalent
    /// of the line the Windows status bar writes over.
    /// </summary>
    private void Say(string notice)
    {
        _notice = notice;
        _noticeRows = _presenter.Rows;
        RenderStatus();
    }

    private void Render()
    {
        _sidebar.Render(_presenter.Sidebar, _presenter.SelectedKey);
        _search.Render();
        _tasks.Render(_presenter.Rows, _presenter.LabelColours, _presenter.UnsupportedFilter, _presenter.Today, _presenter.Sort);

        // After the list, whose selection it reads.
        FollowSelection();

        // A fresh publish is the model moving on, so whatever was said about the last one has passed.
        // Not the render of the publish it was said about, which is often still on its way: "Moved
        // to Work, which this view doesn't show" is said about the very rows this is about to show.
        if (!ReferenceEquals(_presenter.Rows, _noticeRows))
            _notice = null;
        RenderStatus();
        Linger();
    }

    /// <summary>
    /// Puts the inspector on the task the list is on, or the project the sidebar is on when it's on
    /// no task, as the Windows panel reads it.
    /// </summary>
    private void FollowSelection()
    {
        var id = _tasks.SelectedId;
        _detail.Show(PanelSubject.Of(_commands.Row(id), _sidebar.SelectedNode, id is null ? 0 : 1));
    }

    /// <summary>Whether the inspector is open, for the settings to remember.</summary>
    public bool DescriptionShown => !_inspectorItem.Collapsed;

    /// <summary>The description pane, for a test.</summary>
    internal DescriptionPane DescriptionPane => _detail.DescriptionPane;

    /// <summary>The comments pane, for a test.</summary>
    internal CommentsPane CommentsPane => _detail.CommentsPane;

    /// <summary>The inspector, for a test.</summary>
    internal DetailPane Inspector => _detail;

    /// <summary>Shows or hides the inspector, as the View menu and the toolbar ask.</summary>
    [Export(ToggleInspector)]
    private void ToggleInspectorClicked(NSObject sender)
    {
        if (!_inspectorItem.Collapsed)
            PutInspectorAway();

        ((NSSplitViewItem)_inspectorItem.Animator).Collapsed = !_inspectorItem.Collapsed;
    }

    /// <summary>
    /// Gets the inspector ready to be put away: what's being written is saved rather than left to
    /// the timer, and the keyboard goes back to the list, rather than wherever AppKit's next key
    /// view happens to be.
    /// </summary>
    private void PutInspectorAway()
    {
        if (Window.FirstResponder is NSView focused && focused.IsDescendantOf(_detail.View))
            Window.MakeFirstResponder(_tasks.FocusView);

        // Back to the rendering whether or not it had the keyboard, so it's what's shown when the
        // inspector comes back.
        _detail.DescriptionPane.StopWriting();
    }

    /// <summary>
    /// The inspector shut or opened, however it was: the menu, the toolbar, or its divider dragged
    /// shut. Shut, it's put away as the menu puts it away, so the keyboard isn't left in a view
    /// that's gone and what was being written is saved.
    /// </summary>
    private void InspectorCollapsedChanged()
    {
        if (_inspectorItem.Collapsed)
        {
            // Hidden before this hears of it, AppKit has already taken the keyboard out of the
            // inspector and given it to the window, where it types into nothing.
            var fellOff = Window.FirstResponder == Window;

            PutInspectorAway();

            if (fellOff)
                Window.MakeFirstResponder(_tasks.FocusView);
        }

        _detail.Open = !_inspectorItem.Collapsed;
    }

    /// <summary>Shuts the inspector as dragging its divider does, with nothing put away first, for a test.</summary>
    internal void DragInspectorShutForTest() => _inspectorItem.Collapsed = true;

    /// <summary>
    /// Waits for a file the comments pane was moving to have stopped, once <see cref="Stop"/> has
    /// stopped it.
    /// </summary>
    /// <returns>False when one was still going at the end of it</returns>
    public bool WaitForTransfers(TimeSpan timeout) => _detail.CommentsPane.WaitForTransfers(timeout);

    [Export(ShowDescription)]
    private void ShowDescriptionClicked(NSObject sender) => ViewHalf(comments: false);

    [Export(ShowComments)]
    private void ShowCommentsClicked(NSObject sender) => ViewHalf(comments: true);

    /// <summary>
    /// View → Description or View → Comments, or the switch at the top of the inspector: opens the
    /// inspector if it's shut and puts that half in front.
    /// </summary>
    /// <remarks>
    /// From the menu the keyboard stays where it is, which is nearly always the list, so moving
    /// between tasks carries on with the inspector following, as F6 and F7 leave it on Windows. The
    /// exception is the keyboard being in the half going behind: left there, it'd be in something no
    /// longer showing, so it goes to the half coming forward. Clicking the switch to the comments
    /// takes the keyboard to them, ready to write one, as clicking the Windows tab does.
    /// </remarks>
    /// <param name="comments">True for the comments, false for the description</param>
    /// <param name="clicked">True when it was the switch, rather than the menu</param>
    /// <param name="animate">False to open the inspector at once, for a test</param>
    internal void ViewHalf(bool comments, bool clicked = false, bool animate = true)
    {
        var leaving = Window.FirstResponder is NSView focused
            && focused.IsDescendantOf(_detail.View)
            && _detail.ShowingComments != comments;

        if (_inspectorItem.Collapsed)
        {
            if (animate)
                ((NSSplitViewItem)_inspectorItem.Animator).Collapsed = false;
            else
                _inspectorItem.Collapsed = false;
        }

        _detail.ShowHalf(comments);

        if (leaving || (clicked && comments))
            Window.MakeFirstResponder(comments ? _detail.CommentsPane.FocusView : _detail.DescriptionPane.FocusView);
    }

    /// <summary>The view that has the keyboard when the list does, for a test.</summary>
    internal NSView ListFocusForTest => _tasks.FocusView;

    /// <summary>The task the list is on, for a test.</summary>
    internal string? SelectedTaskForTest => _tasks.SelectedId;

    /// <summary>Validates a menu item as AppKit would before showing it, for a test.</summary>
    internal bool ValidateForTest(NSMenuItem item) => ValidateMenuItem(item);

    /// <summary>Shows or hides the inspector at once, without the animation, for a test.</summary>
    internal void ToggleInspectorForTest()
    {
        if (!_inspectorItem.Collapsed)
            PutInspectorAway();

        _inspectorItem.Collapsed = !_inspectorItem.Collapsed;
    }

    /// <summary>The toolbar's search, for a test.</summary>
    internal SearchSync Search => _search;

    /// <summary>Puts up the presenter's rows and status, for a test that doesn't start the sync loop.</summary>
    internal void RenderForTest() => Render();

    private void RenderStatus()
    {
        var crumbs = _presenter.Breadcrumbs;
        Window.Title = crumbs.Count > 0 ? crumbs[^1].Label : "Termyn";
        // The fetch first, for as long as it's out: a notice from before it would make it look idle.
        Window.Subtitle = _fetches > 0 ? Strings.CompletedFetching : _notice ?? _presenter.Status;
        RenderBanner();
    }

    /// <summary>
    /// The strip over the list: a token Todoist has turned away comes first, since nothing can be
    /// changed until it's settled; changes Todoist refused come next, with the way to review them.
    /// </summary>
    private void RenderBanner()
    {
        if (_presenter.ReconnectNeeded)
        {
            _tasks.ShowBanner(Strings.ReconnectNeeded, Strings.ReconnectButton, Reconnect);
            return;
        }

        var failed = _presenter.SyncStatus.Failed;
        if (failed > 0)
        {
            var text = failed == 1
                ? Strings.FailedOne
                : string.Format(CultureInfo.CurrentCulture, Strings.FailedMany, failed);
            _tasks.ShowBanner(text, Strings.FailedReview, ReviewFailures);
            return;
        }

        _tasks.ShowBanner(null);
    }

    /// <summary>
    /// Ticks once a second while something just ticked off is still on the list, so it goes when
    /// its moment is up — and not at all otherwise, so an idle window isn't woken for nothing.
    /// </summary>
    private void Linger()
    {
        if (_presenter.Lingering && _lingering is null)
        {
            _lingering = NSTimer.CreateRepeatingScheduledTimer(1, _ => _commands.Guarded(() => _presenter.DropTicked()));
        }
        else if (!_presenter.Lingering && _lingering is not null)
        {
            _lingering.Invalidate();
            _lingering = null;
        }
    }

    /// <summary>
    /// Asks for a new token once Todoist has turned the last one away, as a sheet over the window.
    /// </summary>
    /// <remarks>
    /// The same account's token is taken in place, and what was held is sent straight away. Another
    /// account's is a sign-out followed by a sign-in, so it's asked about first, in the presenter's
    /// own words, which say what would be lost.
    /// </remarks>
    [Export(MainMenu.Reconnect)]
    private void Reconnect(NSObject sender) => Reconnect();

    private void Reconnect()
    {
        if (!_presenter.ReconnectNeeded || ContentViewController is not { } content)
            return;

        var asking = new TokenController(_auth, _log, reconnecting: true);
        asking.Cancelled += () => content.DismissViewController(asking);
        asking.Accepted += check =>
        {
            content.DismissViewController(asking);
            TakeToken(check);
        };
        content.PresentViewControllerAsSheet(asking);
    }

    private void TakeToken(TokenCheck check)
    {
        if (_presenter.IsSameAccount(check.UserId))
        {
            if (_commands.Guarded(() => _presenter.Reconnect(check.Token, check.UserId)))
                _scheduler.RequestNow();
            return;
        }

        var question = new NSAlert
        {
            AlertStyle = NSAlertStyle.Warning,
            MessageText = Strings.SwitchAccountTitle,
            InformativeText = _presenter.SwitchAccountQuestion(check.UserId),
        };
        question.AddButton(Strings.SwitchAccount).HasDestructiveAction = true;
        question.AddButton(Strings.Cancel);
        question.BeginSheetForResponse(Window, response =>
        {
            if (response == (nint)(long)NSAlertButtonReturn.First)
                _switchAccount(check);
        });
    }

    private void ReviewFailures()
        => ContentViewController?.PresentViewControllerAsSheet(new FailedChangesController(_presenter, _commands));

    /// <summary>Opens the new-task popover from the toolbar's +, or over the list if the toolbar's hidden.</summary>
    private void OpenNewTask()
    {
        var content = new NewTaskController(_presenter, _log, ClosePopover);
        content.Prepare();
        var popover = Popover(content);

        if (Window.Toolbar is { Visible: true } && _toolbar.NewTaskItem is { } item)
            popover.ShowRelative(item);
        else
            popover.Show(_tasks.View.Bounds, _tasks.View, NSRectEdge.MaxYEdge);
    }

    /// <summary>Opens the due-date popover beside the task's row.</summary>
    private void OpenDue(string id) => ShowBeside(id, new DueController(_presenter, _commands, id, ClosePopover));

    /// <summary>Opens the deadline popover beside the task's row.</summary>
    private void OpenDeadline(string id) => ShowBeside(id, new DeadlineController(_presenter, _commands, id, ClosePopover));

    /// <summary>Opens the reminders popover beside the task's row.</summary>
    private void OpenReminders(string id) => ShowBeside(id, new RemindersController(_presenter, _commands, id, ClosePopover));

    /// <summary>Opens the labels popover beside the task's row.</summary>
    private void OpenLabels(string id) => ShowBeside(id, new LabelsController(_presenter, _commands, id, ClosePopover));

    /// <summary>Opens the move popover beside the task's row.</summary>
    private void OpenMoveTo(string id) => ShowBeside(id, new MoveToController(_presenter, _commands, id, ClosePopover));

    /// <summary>Opens the new-task popover beside a task's row, to add a sub-task to it.</summary>
    private void OpenNewSubtask(string id)
    {
        var content = new NewTaskController(_presenter, _log, ClosePopover, id, _commands.Added);
        content.Prepare();
        ShowBeside(id, content);
    }

    /// <summary>Runs a command on a task, for a test with no menu or key to reach it by.</summary>
    internal void RunOnTask(AppCommand command, string id) => _commands.Run(command, id);

    /// <summary>The popover opened last, for a test to look at. It may have closed since.</summary>
    internal NSPopover? LastPopover => _popover;

    private void ShowBeside(string id, NSViewController content)
    {
        if (_tasks.AnchorFor(id) is { } anchor)
            Popover(content).Show(anchor.Rect, anchor.View, NSRectEdge.MaxYEdge);
    }

    /// <summary>
    /// A popover that closes when the user clicks elsewhere, as every popover on a Mac does, and
    /// hands the keyboard back to the list when it goes.
    /// </summary>
    private NSPopover Popover(NSViewController content)
    {
        _popover?.Close();

        var popover = new NSPopover
        {
            ContentViewController = content,
            Behavior = NSPopoverBehavior.Transient,
            Animates = true,
        };

        popover.Delegate = new Closing(() => HandBackKeyboard(popover));

        _popover = popover;
        return popover;
    }

    /// <summary>Gives the list the keyboard once a popover has gone, if nothing else has taken it.</summary>
    /// <remarks>
    /// A popover says it's closed only once it's finished animating, and a lot can happen by then.
    /// The next popover may have opened, or the click that closed this one may have landed in the
    /// sidebar, and taking the keyboard from either would leave what's typed going somewhere else.
    /// </remarks>
    /// <param name="closed">The popover that closed</param>
    private void HandBackKeyboard(NSPopover closed)
    {
        var newerPopover = _popover is not null && !ReferenceEquals(_popover, closed);
        var movedOn = Window.FirstResponder is NSView view && view.Window == Window;

        if (!newerPopover && !movedOn)
            Window.MakeFirstResponder(_tasks.FocusView);
    }

    private void ClosePopover()
    {
        _popover?.Close();
        _popover = null;
    }

    /// <summary>Says when a popover has closed, however it was closed.</summary>
    private sealed class Closing(Action closed) : NSPopoverDelegate
    {
        public override void DidClose(NSNotification notification) => closed();
    }

    /// <summary>
    /// The toolbar: the sidebar's own toggle over the sidebar; over the list, + to add a task, as
    /// Reminders has it, and Sync, either side of the separator that tracks the sidebar's edge.
    /// </summary>
    private sealed class Toolbar(Func<TaskViewStyle> style, NSSearchField search) : NSToolbarDelegate
    {
        private static readonly string[] Items =
        [
            NSToolbar.NSToolbarToggleSidebarItemIdentifier,
            NSToolbar.NSToolbarSidebarTrackingSeparatorItemIdentifier,
            NSToolbar.NSToolbarFlexibleSpaceItemIdentifier,
            StyleItemId,
            SortItemId,
            SyncItemId,
            NewTaskItemId,
            SearchItemId,
            InspectorItemId,
        ];

        /// <summary>The + item, once the toolbar has made it, for the new-task popover to point from.</summary>
        public NSToolbarItem? NewTaskItem { get; private set; }

        /// <summary>The list-or-table control, for the window to keep in step with the View menu.</summary>
        public NSToolbarItemGroup? StyleItem { get; private set; }

        /// <summary>The search field, once the toolbar has made it, for ⌘F to put the cursor in.</summary>
        public NSSearchToolbarItem? SearchItem { get; private set; }

        public override string[] AllowedItemIdentifiers(NSToolbar toolbar) => Items;

        public override string[] DefaultItemIdentifiers(NSToolbar toolbar) => Items;

        public override NSToolbarItem WillInsertItem(NSToolbar toolbar, string itemIdentifier, bool willBeInserted)
        {
            switch (itemIdentifier)
            {
                case SyncItemId:
                    return Item(SyncItemId, "arrow.clockwise", Strings.ToolbarSync, Strings.ToolbarSyncTip, MainMenu.SyncNow);

                case NewTaskItemId:
                    NewTaskItem = Item(NewTaskItemId, "plus", Strings.MenuNewTask, Strings.NewTaskTip, NewTaskAction);
                    return NewTaskItem;

                // At the far end, where Mail and Finder keep theirs. It collapses to a button when
                // the window's narrow, as theirs do.
                case SearchItemId:
                    SearchItem = new NSSearchToolbarItem(SearchItemId)
                    {
                        Label = Strings.SearchPlaceholder,
                        ToolTip = Strings.SearchTip,
                        SearchField = search,
                    };
                    return SearchItem;

                // At the very end, over the pane it opens, as Mail's and Notes' are.
                case InspectorItemId:
                    return Item(InspectorItemId, "sidebar.right", Strings.ToolbarInspector, Strings.ToolbarInspectorTip, ToggleInspector);

                // A pair to choose between, in the order of the View menu's, as Finder's view
                // control is.
                case StyleItemId:
                    StyleItem = NSToolbarItemGroup.Create(
                        StyleItemId,
                        [NSImage.GetSystemSymbol("list.bullet", Strings.MenuAsList)!, NSImage.GetSystemSymbol("tablecells", Strings.MenuAsTable)!],
                        NSToolbarItemGroupSelectionMode.SelectOne,
                        [Strings.MenuAsList, Strings.MenuAsTable],
                        null,
                        new ObjCRuntime.Selector(StyleChosen));
                    StyleItem.Label = Strings.ToolbarView;
                    StyleItem.ToolTip = Strings.ToolbarViewTip;
                    StyleItem.SelectedIndex = (int)style();
                    return StyleItem;

                // The same Sort By the View menu has, so the list can be sorted from where the
                // pointer is, and when there's no header to click.
                case SortItemId:
                    return new NSMenuToolbarItem(SortItemId)
                    {
                        Image = NSImage.GetSystemSymbol("arrow.up.arrow.down", Strings.ToolbarSort),
                        Label = Strings.ToolbarSort,
                        ToolTip = Strings.ToolbarSortTip,
                        Menu = ViewMenus.SortByMenu(Strings.MenuSortBy),
                        ShowsIndicator = true,
                    };

                default:
                    return new NSToolbarItem(itemIdentifier);
            }
        }

        private static NSToolbarItem Item(string id, string symbol, string label, string tip, string action) => new(id)
        {
            Image = NSImage.GetSystemSymbol(symbol, label),
            Label = label,
            ToolTip = tip,
            Action = new ObjCRuntime.Selector(action),
            Bordered = true,
        };
    }
}
