using System.Reflection;
using Termyn.Core.Api;
using Termyn.Core.Attachments;
using Termyn.Core.Capture;
using Termyn.Core.History;
using Termyn.Core.Logging;
using Termyn.Core.Platform;
using Termyn.Core.Settings;
using Termyn.Core.Sync;
using Termyn.Core.Update;
using Termyn.Platform.Mac;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The composition root: puts together what a session needs, asks for a token if there isn't one,
/// and opens the window.
/// </summary>
/// <remarks>
/// The same sequence as <c>RunSession</c> in the Windows app's <c>Program</c>, less what the Mac app
/// doesn't do yet: no tray, hotkey or auto-start. macOS keeps one copy of an app running by itself,
/// so there's no single-instance lock either.
///
/// It also answers what's the app's rather than a window's — Settings, Check for Updates, Sign Out
/// and History — at the end of the responder chain, where they're reached with any window in front.
/// </remarks>
[Register("AppDelegate")]
public sealed class AppDelegate : NSApplicationDelegate
{
    // Built the way the Windows app builds it, so both get the same bounds: none on the client,
    // whose overall timeout would cut off a large transfer, and the API client's own on each call.
    private readonly HttpClient _http = TodoistHttp.CreateClient();

    private SettingsStore? _settingsStore;
    private AppSettings _settings = new();
    private ILog _log = null!;
    private SqliteSnapshotStore? _store;
    private SyncEngine? _engine;
    private MainPresenter? _presenter;
    private SyncScheduler? _scheduler;
    private AuthPresenter? _auth;
    private NSWindow? _tokenWindow;
    private MainWindowController? _mainWindow;
    private SqliteHistoryStore? _history;
    private SettingsController? _settingsWindow;
    private HistoryController? _historyWindow;
    private GitHubReleaseCheck? _updates;
    private AttachmentCache? _attachments;
    private AttachmentFetcher? _fetcher;
    private IAppPaths? _paths;

    /// <summary>Set while an update check is on its way, so a second isn't started over it.</summary>
    private bool _checking;

    public override void DidFinishLaunching(NSNotification notification)
    {
        NSApplication.SharedApplication.MainMenu = MainMenu.Build();

        IAppPaths paths = new MacAppPaths();
        _paths = paths;
        _settingsStore = new SettingsStore(paths);
        _settings = _settingsStore.Load();

        // Early, so anything that goes wrong from here on has somewhere to go.
        _log = new FileLog(paths);
        _log.Info($"Termyn {Version} starting on macOS {NSProcessInfo.ProcessInfo.OperatingSystemVersionString}, .NET {Environment.Version}.");

        ITodoistApi api = new TodoistApiClient(_http);
        ISecretStore secrets = new KeychainSecretStore();

        _store = new SqliteSnapshotStore(Path.Combine(paths.CacheDirectory, "cache.db"));

        // Its own file beside the cache rather than a table in it, as on Windows: the cache is
        // thrown away whenever it can't be read, and what the user did has no business going with
        // it. It does go with the account, which the presenter sees to.
        _history = new SqliteHistoryStore(Path.Combine(paths.CacheDirectory, "history.db"));

        // The same client as the API's. The token rides on each Todoist request rather than on the
        // client, so nothing of the account's goes to GitHub with this.
        _updates = new GitHubReleaseCheck(_http);

        _engine = new SyncEngine(api, _store, secrets, log: _log);
        _engine.Load();

        // Swept on the way up rather than only after a download, as on Windows: an app left closed
        // for a month shouldn't open holding a month-old cache it never got the chance to tidy.
        _attachments = new AttachmentCache(paths.AttachmentDirectory, _settings.AttachmentCache);
        _attachments.Sweep();
        _fetcher = new AttachmentFetcher(api, secrets, _attachments, new QuarantineMarker(_log));

        // Signing out, or a different account's token, wipes the account's tasks; its downloaded
        // files go the same way, so a Mac that has switched accounts isn't still holding the last
        // one's documents.
        var attachments = _attachments;
        _engine.Purged += () => attachments.Clear();

        // After the load rather than before it: a damaged page is often only found by reading it,
        // and the store rebuilds itself there too.
        if (_store.Rebuilt)
            _log.Warn("The cache couldn't be read and was started again from nothing. Anything queued went with it.");

        // As on Windows, the cache decides what having no token means: with nothing held it's a
        // first start; over an account it's a token Todoist turned away, and the window opens on
        // that account read-only. A token the Keychain holds but won't hand over yet counts as
        // a token: the window opens as usual and syncs once it can.
        _auth = new AuthPresenter(api, secrets);
        if (!_auth.HasStoredToken && !_engine.AwaitingToken)
        {
            // A first run should find the history and the downloads empty. They aren't if a rejected
            // token kept them for an account whose cache has since gone, and the token about to be
            // given could be anybody's.
            ForgetHistory();
            _attachments.Clear();
            AskForToken();
        }
        else
        {
            OpenMainWindow();
        }
    }

    /// <summary>Closing the last window quits, as it does in a single-window app.</summary>
    public override bool ApplicationShouldTerminateAfterLastWindowClosed(NSApplication sender) => true;

    public override void WillTerminate(NSNotification notification)
    {
        _mainWindow?.Stop();

        // The last view and the folds are remembered here rather than by AppKit's window
        // restoration, because they're the presenter's, and the Windows app keeps them in the same
        // place.
        if (_presenter is not null && _settingsStore is not null)
        {
            _settingsStore.Save(_settings with
            {
                View = _settings.View with
                {
                    SelectedKey = _presenter.SelectedKey,
                    CollapsedTasks = _presenter.CollapsedTasks,
                    GroupBySection = _presenter.GroupBySection,
                    GroupedViews = _presenter.GroupedViews,
                    SubtaskViews = _presenter.SubtaskViews,
                    ShowDescription = _mainWindow?.DescriptionShown ?? _settings.View.ShowDescription,
                },
            });
        }

        // The loop waits for a sync in flight, but only so long: quitting shouldn't hang on a slow
        // network.
        _scheduler?.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // The loop's wait says nothing about the first sync, which the window started. One still
        // writing to the cache keeps it open: the process closes it on the way out, which is safer
        // than closing it under the write. The history goes the same way.
        if (_presenter is null || AccountChange.WaitForSyncs(_presenter, TimeSpan.FromSeconds(5)))
        {
            // The run still being added to is only in memory until now, so this is what stops the
            // last thing done going unrecorded.
            _presenter?.History.Dispose();
            _history?.Dispose();
            _store?.Dispose();
        }
        else
        {
            _log.Warn("A sync was still running at quit. The cache and history were left for the process to close.");
        }

        _http.Dispose();
    }

    /// <summary>Opens the window on the account, from the cache first and then whatever a sync brings.</summary>
    private void OpenMainWindow()
    {
        var engine = _engine!;

        // The status line names the undo key, so it's told how a Mac writes one.
        _presenter = new MainPresenter(engine, new QuickAddParser(new SystemClock()), fetcher: _fetcher, history: _history, log: _log, shortcutText: MacShortcuts.Text);
        _presenter.RestoreCollapsed(_settings.View.CollapsedTasks);
        _presenter.SetGroupBySection(_settings.View.GroupBySection);
        _presenter.RestoreGroupedViews(_settings.View.GroupedViews);
        _presenter.RestoreSubtaskViews(_settings.View.SubtaskViews);

        _scheduler = new SyncScheduler(_presenter.SyncAsync, _settings.Cadence);

        // Every change queued is a reason to sync soon, as on Windows.
        engine.Queued += _scheduler.NotifyWrite;

        var paths = _paths!;
        _mainWindow = new MainWindowController(
            _presenter,
            _scheduler,
            _auth!,
            _log,
            SwitchAccount,
            downloads: () => paths.DownloadsDirectory,
            showAfterDownloading: () => _settings.ShowAfterDownloading);
        _mainWindow.ShowWindow(this);
        _mainWindow.Start(_settings.View.SelectedKey, _settings.View.ShowDescription);
        _tokenWindow?.Close();
        _tokenWindow = null;
    }

    /// <summary>
    /// Forgets this account and goes on with another's token, once the user has agreed to.
    /// </summary>
    /// <remarks>
    /// A sign-out followed by a sign-in, as on Windows: the sync loop is stopped first, so nothing
    /// can sync on the token while it's swapped, and the window starts over on the new account,
    /// in its default view. The old window goes only once the new one is up, since closing the last
    /// window quits.
    /// </remarks>
    /// <param name="next">The other account's token, already accepted by Todoist</param>
    private void SwitchAccount(TokenCheck next)
    {
        var leaving = _mainWindow!;

        // A sync that won't finish leaves everything as it is, and the app goes, as Windows does:
        // carrying on would put a second sync on the account beside it.
        if (!AccountChange.Stop(leaving, _engine!, _scheduler!, _presenter!, TimeSpan.FromSeconds(15)))
        {
            _log.Error("Switching account couldn't finish: a sync was still running, so the last account is still held.");
            new NSAlert
            {
                AlertStyle = NSAlertStyle.Warning,
                MessageText = Strings.SwitchAccountFailed,
                InformativeText = Strings.SyncStillRunning,
            }.RunModal();

            NSApplication.SharedApplication.Terminate(this);
            return;
        }

        try
        {
            _presenter!.Reconnect(next.Token, next.UserId);
            _log.Info("Switched to another account. The last one's cache and queue are gone.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The new token is stored only once the cache is empty, so this leaves the last account
            // held, still waiting for a token of its own — which the window opens on.
            _log.Error("Switching account couldn't finish, so the last account is still held.", ex);
            new NSAlert
            {
                AlertStyle = NSAlertStyle.Warning,
                MessageText = Strings.SwitchAccountFailed,
                InformativeText = ex.Message,
            }.RunModal();
        }

        // The last account's view, folds and labels mean nothing to the next one.
        ForgetAccountView();
        LetGoOfSession();

        OpenMainWindow();
        leaving.Close();
    }

    // ---- What's the app's rather than a window's ---------------------------------------------------

    [Export(MainMenu.ShowSettings)]
    private void ShowSettings(NSObject sender)
    {
        // Kept, as a Mac's settings window is: shown again where it was, on the pane it was on.
        _settingsWindow ??= new SettingsController(() => _settings, KeepSettings);
        _settingsWindow.ShowWindow(this);
        _settingsWindow.Window.MakeKeyAndOrderFront(this);
    }

    /// <summary>Writes settings the Settings window has changed, and holds them only if they were.</summary>
    /// <returns>False when the file couldn't be written, so the window can say so</returns>
    private bool KeepSettings(AppSettings changed)
    {
        if (_settingsStore?.Save(changed) != true)
        {
            _log.Warn("The settings couldn't be saved.");
            return false;
        }

        _settings = changed;
        return true;
    }

    [Export(MainMenu.ShowHistory)]
    private void ShowHistory(NSObject sender)
    {
        if (_presenter is null)
            return;

        _historyWindow ??= new HistoryController(_presenter.History);
        _historyWindow.ShowWindow(this);
        _historyWindow.Window.MakeKeyAndOrderFront(this);
    }

    /// <summary>
    /// Asks GitHub whether a newer Termyn has been released, and offers its page if one has.
    /// </summary>
    /// <remarks>
    /// Asked for, never on its own, and it sends nothing about the account: a plain request for a
    /// version number, as on Windows. Not knowing is an answer like any other, and is said as one.
    /// </remarks>
    [Export(MainMenu.CheckForUpdates)]
    private async void CheckForUpdates(NSObject sender)
    {
        if (_checking || _updates is null)
            return;

        _checking = true;
        try
        {
            var running = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            var advice = (await _updates.LatestAsync()).Advise(running);

            var opened = AccountChange.UpdateAlert(advice).RunModal() == (nint)(long)NSAlertButtonReturn.First;

            if (opened && advice.OpenUrl is { } url && !NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl(url)))
                new NSAlert { MessageText = Strings.UpdatesOpenFailed }.RunModal();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Warn("The update check couldn't be made.", ex);
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>
    /// Asks, over the window, whether to sign out, in the presenter's words, which say what goes
    /// and what hasn't reached Todoist yet.
    /// </summary>
    [Export(MainMenu.SignOut)]
    private void SignOutClicked(NSObject sender)
    {
        if (_presenter is not { } presenter || _mainWindow is not { } window)
            return;

        var (title, detail) = SplitQuestion(presenter.SignOutQuestion());
        var alert = new NSAlert
        {
            AlertStyle = NSAlertStyle.Warning,
            MessageText = title,
            InformativeText = detail,
        };

        // Cancel is the one Return presses: this forgets the account on this Mac.
        var go = alert.AddButton(Strings.SignOutConfirm);
        go.HasDestructiveAction = true;
        go.KeyEquivalent = string.Empty;
        alert.AddButton(Strings.Cancel).KeyEquivalent = "\r";

        alert.BeginSheetForResponse(window.Window, response =>
        {
            if (response == (nint)(long)NSAlertButtonReturn.First)
                SignOut();
        });
    }

    /// <summary>
    /// The sign-out question as an alert lays it out: its first line as the question, and the rest
    /// under it.
    /// </summary>
    /// <param name="question">The presenter's question, its parts a blank line apart</param>
    public static (string Title, string Detail) SplitQuestion(string question)
    {
        var at = question.IndexOf("\n\n", StringComparison.Ordinal);
        return at < 0 ? (question, string.Empty) : (question[..at], question[(at + 2)..]);
    }

    /// <summary>
    /// Forgets the account on this Mac and goes back to asking for a token, as a first start does.
    /// </summary>
    /// <remarks>
    /// The account switch's sequence without the next account: the sync loop stopped first, so
    /// nothing syncs on the token while it goes, and a sync that won't finish leaves everything as it
    /// is and closes the app rather than wipe the cache under it. The window goes once the token
    /// window is up, since closing the last window quits.
    /// </remarks>
    private void SignOut()
    {
        var leaving = _mainWindow!;

        if (!AccountChange.Stop(leaving, _engine!, _scheduler!, _presenter!, TimeSpan.FromSeconds(15)))
        {
            _log.Error("Signing out couldn't finish: a sync was still running, so the account is still signed in.");
            new NSAlert
            {
                AlertStyle = NSAlertStyle.Warning,
                MessageText = Strings.SignOutFailed,
                InformativeText = Strings.SyncStillRunning,
            }.RunModal();

            NSApplication.SharedApplication.Terminate(this);
            return;
        }

        try
        {
            _presenter!.SignOut();
            _log.Info("Signed out. The token, the cache, the queue and the history are gone.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The engine lets go of the token only once the cache is empty, so this leaves the
            // account signed in over what it held, and the window opens on it again.
            _log.Error("Signing out couldn't finish, so the account is still signed in.", ex);
            new NSAlert
            {
                AlertStyle = NSAlertStyle.Warning,
                MessageText = Strings.SignOutFailed,
                InformativeText = ex.Message,
            }.RunModal();

            // A presenter of its own, so the old one's history lets go of the file and the window
            // showing it goes with it, rather than staying on a session that's ended.
            LetGoOfSession();
            OpenMainWindow();
            leaving.Close();
            return;
        }

        ForgetAccountView();
        LetGoOfSession();
        _presenter = null;
        _scheduler = null;
        _mainWindow = null;

        AskForToken();
        leaving.Close();
    }

    [Export("validateMenuItem:")]
    private bool ValidateMenuItem(NSMenuItem item) => item.Action?.Name switch
    {
        MainMenu.CheckForUpdates => !_checking,
        MainMenu.SignOut or MainMenu.ShowHistory => _presenter is not null && _mainWindow is not null,
        _ => true,
    };

    /// <summary>Opens the window that asks for a token, which opens the main window once it has one.</summary>
    private void AskForToken()
    {
        var asking = new TokenController(_auth!, _log, reconnecting: false);
        asking.Connected += OpenMainWindow;
        _tokenWindow = asking.InWindow();
        _tokenWindow.MakeKeyAndOrderFront(this);
    }

    /// <summary>Lets go of the last account's view, folds and labels in the settings.</summary>
    private void ForgetAccountView()
    {
        _settings = _settings with { View = _settings.View.WithoutAccount() };
        _settingsStore?.Save(_settings);
    }

    /// <summary>
    /// Lets go of the presenter that's ending: its history writes what it holds, and the History
    /// window, which was showing it, closes.
    /// </summary>
    /// <remarks>
    /// Before a new presenter's made, whether the account went or not. One that failed to sign out
    /// opens a window of its own over the same account, and a History window left on the old
    /// presenter would never show anything done after.
    /// </remarks>
    private void LetGoOfSession()
    {
        _presenter?.History.Dispose();

        _historyWindow?.Close();
        _historyWindow?.Dispose();
        _historyWindow = null;
    }

    /// <summary>Empties the history file, which isn't a reason to stop starting if it can't be.</summary>
    private void ForgetHistory()
    {
        try
        {
            _history?.Clear();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Warn("The history left from before couldn't be cleared.", ex);
        }
    }

    /// <summary>The running version, as a release tag is written.</summary>
    private static string Version
        => UpdateResult.Tag(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0));
}
