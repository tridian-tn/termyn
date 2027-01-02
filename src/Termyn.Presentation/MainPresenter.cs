using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Termyn.Core;
using Termyn.Core.Api;
using Termyn.Core.Attachments;
using Termyn.Core.Capture;
using Termyn.Core.Filters;
using Termyn.Core.History;
using Termyn.Core.Logging;
using Termyn.Core.Model;
using Termyn.Core.Platform;
using Termyn.Core.Settings;
using Termyn.Core.Sync;

namespace Termyn.Presentation;

/// <summary>A single row rendered in the outline. <paramref name="Depth"/> is its indent level.</summary>
/// <param name="Due">The due date as the row shows it, which for a repeat is the words it was set with.</param>
/// <param name="DueOn">
/// The day it actually falls on, for ordering by it. The shown text can't be sorted: a repeat reads
/// "every Monday", and that lands nowhere near Monday among a column of dates.
/// </param>
/// <param name="HasChildren">
/// Whether anything is filed under it, which is what decides that a row is offered an expander at
/// all. Answered from the outline being built rather than from the task, so a sub-task filtered out
/// of the view it is being shown in doesn't leave its parent claiming children nobody can see. In a
/// view showing sub-tasks only the ones brought in count, since they're all a fold hides there.
/// </param>
/// <param name="Collapsed">Whether what is filed under it is currently being kept out of sight.</param>
/// <param name="Advancing">
/// Whether this is a recurring task that's been ticked off and is waiting for the server to say when
/// it's next due. Nothing else on the row changes until the answer comes back, which offline can be
/// a long while, so without this the press looks like it did nothing
/// </param>
public sealed record TaskRow(
    string Id,
    string Content,
    Priority Priority,
    string Project,
    string Due,
    IReadOnlyList<string> Labels,
    int Depth = 0,
    bool IsRecurring = false,
    int ReminderCount = 0,
    bool Completed = false,
    DateOnly? DueOn = null,
    int CommentCount = 0,
    bool HasChildren = false,
    bool Collapsed = false,

    /// <summary>The colour Todoist gives the task's project, or null when it has none.</summary>
    Rgb? ProjectColour = null,

    /// <summary>
    /// The date the task has to be finished by, as its column shows it, or empty when it has none.
    /// </summary>
    /// <remarks>
    /// A column of its own rather than a mark beside the due date: the two answer different
    /// questions — when to pick the work up, and when it stops being any use — and a task can
    /// easily have one without the other.
    /// </remarks>
    string Deadline = "",

    /// <summary>The day that deadline falls on, for ordering by it.</summary>
    DateOnly? DeadlineOn = null,

    /// <summary>
    /// Whether this row is a heading rather than a task: a day's in Upcoming, a section's in a
    /// project grouped by section, or one value's in a view grouped by a column.
    /// </summary>
    /// <remarks>
    /// A virtualised list can't use the control's own grouping, so a heading is a row like any
    /// other, and everything that acts on a task has to know the difference. It carries the day's
    /// or the section's name in <c>Content</c>, and a section's id in <c>SectionId</c>.
    /// </remarks>
    bool IsHeading = false,
    bool Advancing = false,

    /// <summary>
    /// The section the task is in, or the one a section's heading heads, or null for neither.
    /// </summary>
    string? SectionId = null,

    /// <summary>
    /// The id of the project named in <c>Project</c>, or null when the task's project isn't held.
    /// </summary>
    /// <remarks>
    /// For grouping by project. Two projects can have the same name, and they're two groups.
    /// </remarks>
    string? ProjectId = null,

    /// <summary>The name of the section the task's in, or empty when it's in none.</summary>
    string Section = "",

    /// <summary>The day the task was added, as its column shows it, or empty when the server hasn't said.</summary>
    string CreatedDate = "",

    /// <summary>When the task was added, for ordering by it.</summary>
    DateTimeOffset? CreatedAt = null,

    /// <summary>
    /// The day the task was ticked off, as its column shows it, or empty for one still open or one
    /// ticked off here that the server hasn't acknowledged yet.
    /// </summary>
    string CompletedDate = "",

    /// <summary>When the task was ticked off, for ordering by it.</summary>
    DateTimeOffset? CompletedAt = null,

    /// <summary>
    /// Whether the task isn't one the view picks, and is only there because a task above it is.
    /// </summary>
    /// <remarks>
    /// For grouping. One of these goes wherever its parent goes, since the day or the value it'd go
    /// under on its own isn't why it's in the view.
    /// </remarks>
    bool BroughtIn = false);

/// <summary>
/// One comment, as the pane draws it.
/// </summary>
/// <param name="Id">The comment's own id, which is what an edit or a delete names</param>
/// <param name="Content">What it says, as the markdown the account stores</param>
/// <param name="Posted">When it was posted, in the account's timezone, or empty when it hasn't reached the server</param>
/// <param name="Attachment">The file hanging off it, or null when there is none</param>
/// <param name="ChangeRefusal">Why it can't be changed or deleted, when somebody else posted it, or null when it can</param>
public sealed record CommentRow(
    string Id,
    string Content,
    string Posted,
    FileAttachment? Attachment,
    string? ChangeRefusal = null)
{
    /// <summary>What the file is called, or null when there isn't one.</summary>
    public string? AttachmentName => Attachment?.FileName;

    /// <summary>
    /// The file as the pane names it: what it's called, how big it is, and whether it's ready.
    /// </summary>
    /// <returns>The line to draw, or null when the comment carries no file</returns>
    public string? AttachmentLabel => Attachment is not { } file
        ? null
        : file.Pending
            ? string.Format(CultureInfo.CurrentCulture, Strings.CommentFileProcessing, file.FileName)
            : file.FileSize > 0
                ? $"{file.FileName} ({Size(file.FileSize)})"
                : file.FileName;

    /// <summary>
    /// The line above a comment: when it was posted, and the file on it if it has one.
    /// </summary>
    /// <remarks>
    /// One with no posted time is one this client has only just queued. Saying so is the honest
    /// answer offline, where it may sit unsent for a while.
    /// </remarks>
    public string Meta
    {
        get
        {
            var when = Posted.Length == 0 ? Strings.CommentNotSentYet : Posted;
            return AttachmentLabel is { } file ? $"{when}   📎 {file}" : when;
        }
    }

    /// <summary>
    /// What a comment says, or a stand-in when it says nothing.
    /// </summary>
    /// <remarks>
    /// A comment can carry a file and no words at all. Drawn from its content alone that's a blank
    /// row, which reads as a comment that failed to load rather than one that's a file.
    /// </remarks>
    public string Body
        => Content.Length > 0 ? Content : AttachmentName is not null ? Strings.CommentNoMessage : Strings.CommentEmpty;

    /// <summary>A byte count as somebody would say it out loud.</summary>
    /// <remarks>
    /// Bytes are a count, so they take the count's form. The larger units are a size to a decimal
    /// place, which isn't a count of anything.
    /// </remarks>
    private static string Size(long bytes) => bytes switch
    {
        < 1024 => Plurals.Format(Strings.ResourceManager, nameof(Strings.FileSizeBytes_Other), (int)bytes),
        < 1024 * 1024 => InUnits(Strings.FileSizeKilobytes, bytes / 1024.0),
        < 1024L * 1024 * 1024 => InUnits(Strings.FileSizeMegabytes, bytes / (1024.0 * 1024)),
        _ => InUnits(Strings.FileSizeGigabytes, bytes / (1024.0 * 1024 * 1024)),
    };

    /// <summary>A size in a unit bigger than a byte, to one decimal place at most.</summary>
    private static string InUnits(string unit, double size)
        => string.Format(CultureInfo.CurrentCulture, unit, size.ToString("0.#", CultureInfo.CurrentCulture));
}

/// <summary>
/// What the local parser made of some capture text, and how its names resolved.
/// <paramref name="Parse"/> already carries the text the task would be created with.
/// </summary>
/// <param name="Parse">What the local parser read the text as</param>
/// <param name="ProjectResolved">Whether a named project was found, or none was named</param>
/// <param name="SectionResolved">Whether a named section was found, or none was named</param>
/// <param name="RemindersAvailable">Whether the plan takes the reminders the text named, so the preview can say it will set them rather than that it can't</param>
public sealed record CapturePreview(QuickAddParse Parse, bool ProjectResolved, bool SectionResolved, bool RemindersAvailable);

/// <summary>
/// Drives the sidebar and the outline: exposes the engine's model as rows and turns user intents
/// into engine operations. UI-framework agnostic, so another platform's view can bind to the same
/// presenter.
/// </summary>
public sealed class MainPresenter
{
    private readonly SyncEngine _engine;
    private readonly QuickAddParser _parser;
    private readonly IClock _clock;

    /// <summary>
    /// Serialises publishing, and guards the view state a publish reads and writes.
    /// </summary>
    /// <remarks>
    /// Intents run on the UI thread while the background sync publishes from its worker. Without
    /// this an older snapshot can be assigned after a newer one and put a completed task back on
    /// screen — and a publish walks the folded and ticked-off tasks and moves the selection while
    /// the UI thread changes them, which throws, or loses whichever write came first.
    ///
    /// So every read and write of that state is made holding it, whichever thread it's on: the
    /// presenter is driven by more than one UI, and none of them should have to marshal for it.
    /// Nothing is raised while it's held, so a handler can't come back in on another thread and
    /// wait on it. Taken before the engine's own lock, never after.
    /// </remarks>
    private readonly Lock _publishing = new();

    private IReadOnlyList<TaskRow> _allRows = [];

    /// <summary>
    /// The outline as it's laid out with nothing folded, which is what folding everything goes by.
    /// </summary>
    /// <remarks>
    /// Not always the nesting in <see cref="_allRows"/>: under headings a sub-task can be away from
    /// its parent, and the parent may then have nothing under it to fold.
    /// </remarks>
    private IReadOnlyList<TaskRow> _unfolded = [];

    /// <summary>
    /// Every task in the account as rows, for search. Built on the first keystroke rather than on
    /// every publish: it is a second full projection of the account, and most publishes happen with
    /// the search box empty.
    /// </summary>
    private IReadOnlyList<TaskRow>? _searchableRows;

    /// <summary>The snapshot the current rows came from, so the search rows can be built from it later.</summary>
    private ModelSnapshot? _projectedFrom;

    /// <summary>When the last sync succeeded, for "Synced 12s ago". Null until one has.</summary>
    private DateTimeOffset? _lastSyncedAt;

    /// <summary>When a rate-limited loop may try again, so the status bar can count it down.</summary>
    private DateTimeOffset? _pausedUntil;

    /// <summary>Consecutive rate-limit refusals, which is what the backoff grows on.</summary>
    private int _rateLimitStreak;

    private bool _syncing;

    /// <summary>Whether the last sync found the token stored but out of reach, so it couldn't go.</summary>
    private bool _waitingForToken;

    /// <summary>
    /// How soon a sync that couldn't read the token is tried again, whatever the cadence.
    /// </summary>
    /// <remarks>
    /// Sooner than the loop's own interval, since a scanner or a backup lets go of a file in seconds,
    /// and in manual mode as well, which otherwise wouldn't come round until F5. It isn't polling
    /// Todoist: until the token can be read, nothing is sent, and once it can, the retry is the sync
    /// that was asked for going through.
    /// </remarks>
    internal static readonly TimeSpan TokenRetry = TimeSpan.FromSeconds(10);

    /// <param name="fetcher">
    /// Fetches comment attachments on request. Optional: everything except opening and attaching a
    /// file works without one, which is what lets the presenter be tested without a download folder.
    /// </param>
    /// <param name="log">Where sync trouble is written down, or null to write none of it down.</param>
    /// <param name="shortcutText">
    /// How the window writes a command's shortcut, for the status line that names one. Optional:
    /// without it, the shortcut table's own wording, which is a Windows keyboard's. A Mac window
    /// passes its own, so the line reads ⌘Z rather than Ctrl+Z.
    /// </param>
    public MainPresenter(
        SyncEngine engine,
        QuickAddParser parser,
        IClock? clock = null,
        AttachmentFetcher? fetcher = null,
        IHistoryStore? history = null,
        ILog? log = null,
        Func<AppCommand, string>? shortcutText = null)
    {
        _engine = engine;
        _parser = parser;
        _clock = clock ?? new SystemClock();
        _fetcher = fetcher;
        _log = log;
        _shortcutText = shortcutText ?? Shortcuts.ShortcutFor;
        History = new ActionHistory(history, _clock);

        // The history quotes the account's tasks by name, so it goes whenever the account's cache
        // does: on signing out, and when a different account's token takes this one's place.
        engine.Purged += ForgetHistory;

        Publish(); // reflect whatever the engine already has loaded
    }

    private readonly AttachmentFetcher? _fetcher;

    private readonly ILog? _log;

    private readonly Func<AppCommand, string> _shortcutText;

    /// <summary>Raised whenever the sidebar, rows or status have been refreshed.</summary>
    public event Action? RowsChanged;

    /// <summary>
    /// Raised when only <see cref="Status"/> has moved. Kept apart from <see cref="RowsChanged"/> so
    /// a sync starting and finishing doesn't repaint a five-thousand-row outline to change one word.
    /// </summary>
    public event Action? StatusChanged;

    public IReadOnlyList<TaskRow> Rows { get; private set; } = [];

    public IReadOnlyList<SidebarNode> Sidebar { get; private set; } = [];

    /// <summary>The path to the current view, the list you are on last. See <see cref="ViewPath"/>.</summary>
    /// <remarks>
    /// Search results while a search is on, whatever is selected. Worked out on each read rather
    /// than stored, so a search — which republishes the rows without rebuilding the view — can't
    /// leave a stale path behind.
    /// </remarks>
    public IReadOnlyList<Crumb> Breadcrumbs => Searching ? ViewPath.SearchResults : _viewPath;

    /// <summary>The path to <see cref="Selection"/>, kept whether or not a search is standing in for it.</summary>
    private IReadOnlyList<Crumb> _viewPath = [];

    /// <summary>Active tasks due today or overdue — what the tray icon badges.</summary>
    public int DueToday { get; private set; }

    public ViewSelection Selection { get; private set; } = ViewSelection.Default;

    public string Status { get; private set; } = string.Empty;

    /// <summary>Where the sync loop stands, for a status bar that wants to style it rather than print it.</summary>
    public SyncStatus SyncStatus { get; private set; } = new(SyncState.Never);

    public bool IsOffline { get; private set; }

    /// <summary>
    /// Whether the last failure was Todoist answering with a 403 that wasn't about the token, rather
    /// than not answering. Only read while <see cref="IsOffline"/>.
    /// </summary>
    private bool _refused;

    /// <summary>Whether the outline is also showing completed tasks.</summary>
    public bool ShowingCompleted { get; private set; }

    /// <summary>
    /// True when the account has more completed history than the fetch was willing to page through,
    /// so the view can say the list is the most recent rather than all of it.
    /// </summary>
    public bool CompletedTruncated { get; private set; }

    public bool CanUndo => _engine.CanUndo;

    /// <summary>Whether there's an undo to do again, until the next change is made.</summary>
    public bool CanRedo => _engine.CanRedo;

    /// <summary>
    /// True while Todoist has turned the token away and the account is held, read-only, for the
    /// next one.
    /// </summary>
    public bool ReconnectNeeded => _engine.AwaitingToken;

    /// <summary>
    /// The writes the server has finished refusing, in the words of whoever made them.
    /// </summary>
    /// <remarks>
    /// Empty until something fails, which is nearly always. Read on demand rather than kept: it is
    /// only ever wanted when the user goes looking at a count that isn't nought.
    /// </remarks>
    public IReadOnlyList<FailedChange> FailedChanges
        => _projectedFrom is { } snapshot ? Failures.From(_engine.Outbox, snapshot) : [];

    /// <summary>
    /// Lets a refused write go, and puts the count right.
    /// </summary>
    /// <remarks>
    /// The engine's own reversal, which for a change to something that already exists is a second
    /// helping of a rollback that happened when the command failed, and for a refused creation is
    /// what finally takes the local copy away. Either way the command leaves the outbox, which is
    /// the count the user is trying to be rid of.
    /// </remarks>
    /// <param name="uuid">Which failure to let go, from <see cref="FailedChanges"/></param>
    public void DismissFailure(string uuid)
    {
        _engine.Revert(uuid);

        // The model and not only the count: letting a refused creation go takes the task out of it,
        // and re-filtering the rows already built would leave that task on screen until the next
        // sync happened to rebuild them.
        Publish();
    }

    /// <summary>
    /// Free-text filter applied to the rendered rows.
    /// </summary>
    /// <remarks>
    /// Dropped by opening a view, because a search is a question about the whole account and
    /// opening a view is a different question. Left on, the rows stayed the search's and the click
    /// did nothing anyone could see — the view was open underneath and had nothing to show for it.
    /// Whatever holds the words the user typed has to follow this rather than lead it.
    /// </remarks>
    public string SearchQuery { get; private set; } = string.Empty;

    /// <summary>
    /// Whether a search is on. Whitespace alone isn't one: the outline shows the view then, and
    /// everything that says "searching" has to agree with the rows.
    /// </summary>
    private bool Searching => !string.IsNullOrWhiteSpace(SearchQuery);

    /// <summary>
    /// The selected saved filter when Termyn can't evaluate it, so the view can say so and offer
    /// the way to it. Null whenever the current view is showing a real answer — which a search is,
    /// whatever list it was typed over: the results come from the whole account, not the filter.
    /// </summary>
    public UnreadableFilter? UnsupportedFilter => Searching ? null : _unsupportedFilter;

    /// <summary>The unreadable filter as the view found it, kept while a search is hiding it.</summary>
    private UnreadableFilter? _unsupportedFilter;

    /// <summary>
    /// Every label in the account, in sidebar order. Duplicates by name are kept, unlike the
    /// sidebar's own list — the picker needs to show what is actually there.
    /// </summary>
    public IReadOnlyList<Label> Labels { get; private set; } = [];

    /// <summary>
    /// What each label is coloured with, by name, for drawing the labels on a task.
    /// </summary>
    /// <remarks>
    /// One colour a name, since a task refers to a label by name, and looked up however the name's
    /// cased, as labels are everywhere else. Two labels can share a name — renaming one onto
    /// another is enough — and they take the colour of the one the sidebar lists for it: the
    /// first in sidebar order. Built here rather than by whatever draws the rows, which used to
    /// key it by name and threw on the second one.
    /// </remarks>
    public IReadOnlyDictionary<string, Rgb> LabelColours { get; private set; }
        = new Dictionary<string, Rgb>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Publishes the cached model immediately, then reconciles with the server and publishes again.
    /// Losing the network leaves the cached rows on screen; only a rejected token propagates.
    /// </summary>
    /// <returns>What the sync loop should do next, for <see cref="SyncScheduler.Start"/> to begin from</returns>
    public async Task<SyncOutcome> LoadAsync(CancellationToken ct = default)
    {
        ShowCached();
        return await SyncAsync(ct);
    }

    /// <summary>
    /// Publishes the cached model, for a window to show before its first sync.
    /// </summary>
    /// <remarks>
    /// Raised again rather than worked out again. The constructor projected the model, and
    /// everything that changes it since publishes as it does, so what's there is current, and
    /// building five thousand rows a second time was a cost on every start for nothing. The window
    /// only needs telling, since it wasn't listening the first time.
    /// </remarks>
    public void ShowCached()
    {
        // Set rather than noted (see NoteReachable): nothing has been tried yet, so this is where
        // the session starts from and not something learnt about the network.
        lock (_publishing)
            IsOffline = false;

        Republish();
    }

    /// <summary>Reconciles with the server and republishes, keeping the current view if offline.</summary>
    /// <returns>What the sync loop should do next: come straight back, hold off, or try again soon</returns>
    public async Task<SyncOutcome> SyncAsync(CancellationToken ct = default)
    {
        lock (_publishing)
        {
            if (_syncsRunning++ == 0)
                _syncsIdle.Reset();
        }

        try
        {
            return await SyncOnceAsync(ct);
        }
        finally
        {
            lock (_publishing)
            {
                if (--_syncsRunning == 0)
                    _syncsIdle.Set();
            }
        }
    }

    private int _syncsRunning;

    private readonly ManualResetEventSlim _syncsIdle = new(initialState: true);

    /// <summary>
    /// Waits for every sync under way to finish, however it was started: the scheduler's loop,
    /// the first one <see cref="LoadAsync"/> makes, or a caller's own.
    /// </summary>
    /// <remarks>
    /// For shutting down. Whatever owns the cache can't close it, or wipe it on signing out, while
    /// a sync could still write to it, and the scheduler stopping says nothing about the one the
    /// window started before the loop ran.
    /// </remarks>
    /// <param name="timeout">How long to wait at most</param>
    /// <returns>False when one was still running at the end of it</returns>
    public bool WaitForSyncs(TimeSpan timeout) => _syncsIdle.Wait(timeout);

    private async Task<SyncOutcome> SyncOnceAsync(CancellationToken ct)
    {
        TimeSpan? pause = null;

        lock (_publishing)
            _syncing = true;

        PublishStatus();

        // The history rides the same cadence rather than keeping a timer of its own: there is
        // already something coming round every three quarters of a minute, and a second thread to
        // write a handful of rows would be one for nothing. Before the round trip, so a sync that
        // never comes back has still written what was waiting.
        History.Flush();

        var outOfReach = false;
        try
        {
            await _engine.SyncAsync(ct);

            lock (_publishing)
            {
                NoteReachable(true);
                _lastSyncedAt = _clock.UtcNow;
                _pausedUntil = null;
                _rateLimitStreak = 0;
            }
        }
        catch (TodoistAuthException ex) when (ex.Unreachable)
        {
            // Stored, but not to be had just now: another program has the file, or the Keychain is
            // locked. Nothing's wrong with the account, so it's waited for rather than reported,
            // and tried again soon. Nothing went out, so this says nothing about the network.
            outOfReach = true;
        }
        catch (TodoistRateLimitException ex)
        {
            // Being refused is not being offline: the cached view is current, and the only thing to
            // do is wait. Honour what the server asked for, and grow our own wait when it didn't say.
            pause = Pause(ex);
            _log?.Warn($"Todoist is rate-limiting us; waiting {pause.Value.TotalSeconds:N0}s before trying again.");
        }
        catch (TodoistNetworkException ex)
        {
            lock (_publishing)
                NoteReachable(false, ex);
        }
        finally
        {
            lock (_publishing)
            {
                _syncing = false;

                // Any other way out had the token to send, a rejection included, so the wait's over.
                NoteTokenReach(outOfReach);
            }

            // A rejected token propagates, so this has to publish on the way out too: otherwise the
            // status goes on saying it's syncing rather than asking for a token.
            Publish();
        }

        // Only ask for another round while the network is answering, or the loop would spin.
        return new SyncOutcome(
            !IsOffline && pause is null && !outOfReach && _engine.WritesDue,
            pause,
            outOfReach ? TokenRetry : null);
    }

    /// <summary>
    /// Notes whether the last sync could read the token, and writes down the change.
    /// </summary>
    /// <remarks>
    /// Only the change, as <see cref="NoteReachable"/> does, so a file held for a minute is a line
    /// when the wait starts and one when it ends rather than one every time the loop comes round.
    /// Called holding <see cref="_publishing"/>.
    /// </remarks>
    /// <param name="outOfReach">Whether the sync stopped because the token couldn't be read</param>
    private void NoteTokenReach(bool outOfReach)
    {
        if (_waitingForToken == outOfReach) return;

        _waitingForToken = outOfReach;
        _log?.Info(outOfReach
            ? "The token is stored but can't be read yet, so syncing waits for it."
            : "Syncing has stopped waiting for the token.");
    }

    /// <summary>
    /// Notes whether Todoist can be reached, and writes down the change.
    /// </summary>
    /// <remarks>
    /// Every path that learns this goes through here — a sync, a capture, a completed fetch — so a
    /// line saying Todoist is back can never appear without the one saying when it went. Only the
    /// change is written down: a window left open offline overnight would otherwise say the same
    /// thing nine hundred times, and the line that mattered would be lost among them.
    ///
    /// Called holding <see cref="_publishing"/>, which the status read from this is composed under.
    /// </remarks>
    /// <param name="reachable">Whether the request that just finished got through</param>
    /// <param name="error">What stopped it, when something did</param>
    private void NoteReachable(bool reachable, Exception? error = null)
    {
        // Kept up to date whether or not the state changes: a refusal after an outage is still one.
        var refused = !reachable && error is TodoistNetworkException { Status: 403 };
        var wasRefused = _refused;
        _refused = refused;

        if (IsOffline != reachable && refused == wasRefused)
            return; // already saying this

        if (reachable)
            _log?.Info("Todoist can be reached again.");
        else if (refused)
            _log?.Warn("Todoist refused the request with a 403 that isn't about the token. Working from the cache and queuing writes.", error);
        else
            _log?.Warn("Todoist couldn't be reached. Working from the cache and queuing writes.", error);

        IsOffline = !reachable;
    }

    /// <summary>
    /// Forgets the account on this machine, and everything Termyn kept about it.
    /// </summary>
    /// <remarks>
    /// Stop the sync loop first. A sync that starts afterwards finds no token, and one already on
    /// its way back is dropped by the engine rather than applied — its rejection too, if that's what
    /// it brings, so it can't clear the token of whoever signs in next.
    /// </remarks>
    public void SignOut()
    {
        _engine.SignOut();
        Publish();
    }

    /// <summary>Whether a new token carries on with the account held here, or replaces it.</summary>
    /// <param name="userId">The account the token belongs to, from the probe</param>
    public bool IsSameAccount(string? userId) => _engine.IsHeldFor(userId);

    /// <summary>
    /// Takes a new token Todoist has accepted. The same account's goes on with the cache and sends
    /// what's been held; another account's wipes it first.
    /// </summary>
    /// <remarks>
    /// The same account's can be taken with the window open: nothing changes but the token. Ask
    /// before handing it another account's (<see cref="SwitchAccountQuestion"/>), and stop the
    /// sync loop first, since that's a sign-out followed by a sign-in.
    /// </remarks>
    /// <param name="token">The token, already accepted by the probe</param>
    /// <param name="userId">The account the probe said it belongs to</param>
    public void Reconnect(string token, string? userId)
    {
        _engine.AcceptToken(token, userId);
        Publish();
    }

    /// <summary>What to ask before a token for a different account replaces this one's.</summary>
    /// <param name="userId">
    /// The account the token belongs to, or null when Todoist didn't say, which is asked about
    /// differently: it may well be this account's
    /// </param>
    /// <returns>The question, with a warning added when there are changes still to send</returns>
    public string SwitchAccountQuestion(string? userId)
    {
        var question =
            (userId is null ? Strings.SwitchAccountLeadUnknown : Strings.SwitchAccountLeadOther)
            + "\n\n" + Strings.SwitchAccountBody;

        return _engine.PendingCount switch
        {
            0 => question,
            var n => question + "\n\n" + Plurals.Format(Strings.ResourceManager, nameof(Strings.SwitchAccountPending_Other), n),
        };
    }

    /// <summary>Empties the history when the engine wipes the account.</summary>
    /// <remarks>
    /// Raised from inside the engine's purge, which on a switch of account is on its way to storing
    /// the new token. A history file that can't be emptied mustn't stop that with a failure of its
    /// own: the cache would be gone with no token stored, and the window left asking for the one it
    /// had just been given. What's held in memory has gone either way, and a history that can't be
    /// written to has never been a reason to stop working.
    /// </remarks>
    private void ForgetHistory()
    {
        try
        {
            History.Clear();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Left for the user to clear by hand, which reports its own failure.
        }
    }

    /// <summary>What to ask before signing out, including what it would lose.</summary>
    /// <returns>The question, with a warning added when there are changes still to send</returns>
    public string SignOutQuestion()
    {
        var question = Strings.SignOutQuestionHead + "\n\n" + Strings.SignOutBody;

        return _engine.PendingCount switch
        {
            0 => question,
            var unsent => question + "\n\n" + Plurals.Format(Strings.ResourceManager, nameof(Strings.SignOutPending_Other), unsent),
        };
    }

    /// <summary>Where the backoff stops growing: a shade over four minutes, inside the spec's cadence.</summary>
    private const int MaxBackoffSteps = 8;

    /// <summary>The longest Termyn will hold off for, however long the server asks.</summary>
    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Notes a rate limit and works out how long to wait for.
    /// </summary>
    /// <remarks>
    /// Capped, including when the server names the figure. Nothing wakes the loop out of a pause —
    /// that is the point of it — so an unbounded <c>Retry-After</c> from a misbehaving proxy would
    /// park background sync, F5 and the tray's "Sync now" for the rest of the session, with queued
    /// writes and no way to flush them short of restarting.
    /// </remarks>
    private TimeSpan Pause(TodoistRateLimitException ex)
    {
        lock (_publishing)
        {
            _rateLimitStreak = Math.Min(_rateLimitStreak + 1, MaxBackoffSteps);

            var asked = ex.RetryAfter ?? Backoff(_rateLimitStreak);
            var pause = asked > MaxPause ? MaxPause : asked;

            _pausedUntil = _clock.UtcNow + pause;
            NoteReachable(true);
            return pause;
        }
    }

    /// <summary>
    /// How long to wait after a rate limit the server gave no advice about. Doubles per consecutive
    /// refusal, with jitter so several clients that started together don't come back together.
    /// </summary>
    private static TimeSpan Backoff(int step)
    {
        var seconds = Math.Min(Math.Pow(2, step), 300);
        var jitter = Random.Shared.NextDouble() * 0.25 * seconds;
        return TimeSpan.FromSeconds(seconds + jitter);
    }

    /// <summary>
    /// Captures a task from quick-add text, parsing it here with the same grammar that drives the
    /// box's preview, so the task that's created is the one the preview showed, online or off.
    /// </summary>
    public Task CaptureAsync(string text, CancellationToken ct = default) => CaptureAsync(text, null, ct);

    /// <summary>
    /// Captures a task from quick-add text that New task started off.
    /// </summary>
    /// <remarks>
    /// Parsed here rather than handed to the server's quick-add, which the apps don't use either:
    /// that endpoint reads an inline date out of a title whatever the account's smart date
    /// recognition setting, so delegating to it ignored a setting the local grammar honours. Parsing
    /// here keeps the preview, an online capture and an offline one the one behaviour, and queues an
    /// <c>item_add</c> that syncs when there's a connection.
    /// </remarks>
    /// <param name="text">Everything in the box</param>
    /// <param name="start">What New task put in the box, or null when it put nothing there</param>
    /// <param name="ct">Unused: a capture no longer reaches the server to be cancelled</param>
    public Task CaptureAsync(string text, string? start, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Task.CompletedTask;

        var (parse, projectId, sectionId) = Resolve(text);

        Refuse(parse);
        parse = Dated(parse, start);

        // With no place named, or none found for what was named — the words stayed in the title —
        // a capture belongs wherever the user is looking. Applied together: a section from one
        // view with a project named in the text is not a real place.
        if (projectId is null && sectionId is null)
        {
            // Read once: a publish on the sync's thread can move the selection between two reads.
            var view = Selection;
            projectId = view.ProjectId ?? SectionProjectId(view);
            sectionId = view.SectionId;
        }

        AddOrRefuse(parse, projectId, sectionId);

        // Said from the text rather than from the model: the words the user typed are the ones that
        // go in, and a new id each time so two captures are never folded into one.
        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryAdded, text.Trim()), $"capture:{Guid.NewGuid():N}");

        Publish();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Turns away a capture the grammar reads but can't honour, with the reason to show.
    /// </summary>
    /// <remarks>
    /// A repeat is Todoist's to read, and the grammar here can't tell where "every monday" ends and
    /// the task's own words resume. Rather than file a one-off with the repeat left in the title,
    /// the capture is refused and the words are handed back for the user to sort out.
    /// </remarks>
    /// <param name="parse">What the grammar made of the text</param>
    private static void Refuse(QuickAddParse parse)
    {
        if (parse.IsRecurrence)
            throw new CaptureRefusedException(Strings.CaptureNoRepeat);
    }

    /// <summary>
    /// Queues a task as <see cref="Add"/> does, turning away one the account can't add there the way
    /// a repeat is: with the reason, and the words handed back.
    /// </summary>
    /// <remarks>
    /// The task and its reminders go in together or not at all. A sync between them could bring word
    /// that the project's frozen, and handing the words back for a refused reminder with the task
    /// already queued would have them add it a second time.
    /// </remarks>
    /// <inheritdoc cref="Add"/>
    /// <exception cref="CaptureRefusedException">The project it'd go in doesn't let the account add to it</exception>
    private string AddOrRefuse(QuickAddParse parse, string? projectId, string? sectionId, string? parentId = null)
    {
        try
        {
            var id = string.Empty;
            _engine.Together(() => id = Add(parse, projectId, sectionId, parentId));
            return id;
        }
        catch (NotPermittedException refused)
        {
            throw new CaptureRefusedException(refused.Message);
        }
    }

    /// <summary>
    /// Queues a task read from capture text, and the reminders its "!" named.
    /// </summary>
    /// <remarks>
    /// Each reminder is set onto the new task's id, queued after its item_add so the server has the
    /// task before the reminder points at it. The plan is re-checked before each — a capture can
    /// name several and the cap counts them one by one, so checking once would queue ones over it —
    /// and sending one the plan refuses is the thing the reminder UI is built never to do. Each add
    /// is held in the model, so the next check sees it.
    /// </remarks>
    /// <param name="parse">What the grammar made of the text, already refused or let through</param>
    /// <param name="projectId">The project it goes in, or null for the Inbox</param>
    /// <param name="sectionId">The section it goes in, or null for none</param>
    /// <param name="parentId">The task it goes under, or null for none</param>
    /// <returns>The new task's id</returns>
    private string Add(QuickAddParse parse, string? projectId, string? sectionId, string? parentId = null)
    {
        var id = _engine.AddItem(ItemFields.ForAdd(parse, projectId, sectionId, parentId));

        foreach (var reminder in parse.Reminders)
        {
            if (!CanAddReminder())
                break;

            switch (reminder)
            {
                case AbsoluteReminder absolute:
                    _engine.AddAbsoluteReminder(id, absolute.Date, absolute.Time);
                    break;
                case RelativeReminder relative:
                    _engine.AddRelativeReminder(id, relative.MinutesBefore);
                    break;
                case RecurringReminder recurring:
                    _engine.AddRecurringReminder(id, recurring.Schedule);
                    break;
            }
        }

        return id;
    }

    /// <summary>
    /// Gives an offline capture the day New task put in its box, where the grammar didn't read one.
    /// </summary>
    /// <remarks>
    /// Over Today, an account reading another language is given the day in figures, which the
    /// server reads and a capture here doesn't: for one of those accounts a capture reads no day at
    /// all, since the words around figures can change what they mean. These figures are Termyn's
    /// own, though, so offline they're read as the day they name rather than left in the title.
    /// Only while they're still there whole. Taken out, or typed by the user, they're left alone.
    /// </remarks>
    /// <param name="parse">What the grammar made of the box</param>
    /// <param name="start">What New task put in the box, or null when it put nothing there</param>
    /// <returns>The parse, with the day the start names and without its words, where it names one</returns>
    private QuickAddParse Dated(QuickAddParse parse, string? start)
    {
        if (parse.DueDate is not null || string.IsNullOrWhiteSpace(start))
            return parse;

        if (_parser.ReadDay(start, _engine.DateSettings) is not { Kind: DayReadingKind.Day, Day: { } day } reading)
            return parse;

        var words = parse.Content.Split(' ').ToList();
        var at = words.LastIndexOf(start.Trim());
        if (at < 0)
            return parse;

        words.RemoveAt(at);
        return parse with { Content = string.Join(' ', words), DueDate = day, DueTime = reading.Time };
    }

    /// <summary>
    /// Adds a task under another one.
    /// </summary>
    /// <remarks>
    /// Read here rather than by the server, which is the one difference from an ordinary capture:
    /// the online quick-add takes a line of text and nothing else, so there is no way to tell it
    /// which task the new one belongs under. The local grammar covers what is worth typing into a
    /// prompt this size — a priority, a day, a label — and the rest can be set afterwards.
    ///
    /// Where it goes is the parent's business: a sub-task lives in its parent's project and section
    /// whatever the text says, so a "#project" in it would be a place it cannot be put. Anything
    /// naming one is left in the words rather than acted on.
    ///
    /// A folded parent is opened, since a sub-task added into one would otherwise be created out of
    /// sight — the one way this can appear to have done nothing at all.
    ///
    /// Otherwise it's a capture, and goes by a capture's rules: a repeat is refused, the "!"
    /// reminders are set, and text that was nothing but tokens is kept whole rather than sent blank.
    /// </remarks>
    /// <param name="parentId">The task the new one goes under</param>
    /// <param name="text">What was typed, in the quick-add grammar</param>
    /// <returns>
    /// The new task's id, or null when there was nothing to add, nowhere to put it, or the parent
    /// can't take one: it's finished, or already as deep as Todoist goes
    /// </returns>
    /// <exception cref="CaptureRefusedException">
    /// The text names a repeat, which only the server reads, or the project doesn't let the account add to it
    /// </exception>
    public string? AddSubtask(string parentId, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        // By its name now. A parent added a moment ago can be renamed by a sync while the sub-task
        // is being typed, and under the old name nothing finds it to file the new one beneath.
        parentId = _engine.Resolve(parentId);

        var snapshot = _engine.Snapshot();
        if (snapshot.Items.FirstOrDefault(i => i.Id == parentId) is not { } parent || !_engine.CanNestUnder(parentId))
            return null;

        var parse = Unblank(Placed(_parser.Parse(text, _engine.DateSettings)), text);
        Refuse(parse);

        var under = Named(parentId);
        var id = AddOrRefuse(parse, parent.ProjectId, parent.SectionId, parentId);

        Unfold(parentId);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryAddedUnder, parse.Content, under), $"subtask:{id}");

        Publish();
        return id;
    }

    /// <summary>
    /// Gives back the words a place name was lifted out of, for a task whose place is already
    /// decided.
    /// </summary>
    /// <remarks>
    /// The parser reads "#Home" as a project and takes it out of the content. A sub-task lives
    /// where its parent lives, so there is nothing to act on — and dropping the token would delete
    /// something the user typed, which is no better here than it was in the capture box. It goes
    /// back where it was typed.
    /// </remarks>
    /// <param name="parse">What the quick-add grammar made of the text</param>
    /// <returns>The same parse, with any place it named written back into the words</returns>
    private static QuickAddParse Placed(QuickAddParse parse)
        => parse.ProjectName is null && parse.SectionName is null
            ? parse
            : parse with { Content = parse.TitleKeeping(project: true, section: true), ProjectName = null, SectionName = null };

    /// <summary>
    /// The preview line for some capture text, empty when there is nothing typed. Both capture boxes
    /// show the same thing, so neither of them owns the wording or the blank rule.
    /// </summary>
    public string PreviewText(string? text)
        => string.IsNullOrWhiteSpace(text) ? string.Empty : CapturePreviewText.For(Preview(text));

    /// <summary>Shows what the local parser understood, for the capture preview.</summary>
    public CapturePreview Preview(string text)
    {
        var (parse, projectId, sectionId) = Resolve(text);
        return new CapturePreview(
            parse,
            parse.ProjectName is null || projectId is not null,
            parse.SectionName is null || sectionId is not null,
            // Only worth the snapshot a plan check costs when there's a reminder to say it about,
            // and the preview reads this field only then. The box runs this on every keystroke.
            parse.Reminders.Count > 0 && CanAddReminder());
    }

    /// <summary>
    /// What a task started from a view begins with: the place the view is, or the day it's for.
    /// </summary>
    /// <remarks>
    /// Written in the capture grammar and put in the box, rather than held to one side, so it can
    /// be seen and taken back out, and so it reaches the server the way typing it would. A section
    /// names its project as well, since a section's name is only unique inside one.
    ///
    /// Today gives its day: the word where the account reads English, and figures where it reads
    /// another language. Nothing where smart date recognition is off, since Todoist would leave the
    /// date in the title and the task wouldn't be today's.
    ///
    /// Nothing for a view that's neither a place nor a day. Upcoming covers a week, All covers
    /// everything, and a saved filter is a question rather than somewhere a task can be put.
    /// </remarks>
    /// <param name="view">The view the task is started from</param>
    /// <returns>The words, or null when the view has nothing to begin a task with</returns>
    public string? NewTaskText(ViewSelection view)
    {
        var snapshot = _projectedFrom;

        return view switch
        {
            { View: SmartView.Today } => _engine.DateSettings switch
            {
                { InlineDatesOff: true } => null,
                { ReadsEnglish: true } => "today",
                _ => QuickAddParser.Written(_engine.Today, null, english: false),
            },

            // Before the first sync there's no Inbox to name, and a task naming no project goes to
            // it anyway.
            { View: SmartView.Inbox }
                => snapshot?.Projects.FirstOrDefault(p => p.IsInboxProject) is { } inbox ? ProjectWords(inbox) : string.Empty,

            { ProjectId: { } id }
                => snapshot?.Projects.FirstOrDefault(p => p.Id == id) is { } project ? ProjectWords(project) : null,

            { SectionId: { } id }
                => snapshot?.Sections.FirstOrDefault(s => s.Id == id) is { } section
                   && snapshot.Projects.FirstOrDefault(p => p.Id == section.ProjectId) is { } owner
                    ? $"{ProjectWords(owner)} /{QuickAddParser.Escaped(section.Name)}"
                    : null,

            { LabelName: { } label } => "@" + QuickAddParser.Escaped(label),

            _ => null,
        };

        static string ProjectWords(Project project) => "#" + QuickAddParser.Escaped(project.Name);
    }

    // ---- Completed tasks -------------------------------------------------------------------------

    /// <summary>
    /// Shows or hides completed tasks. Turning it on fetches them — incremental sync never carries
    /// them — and turning it off drops the fetch, since nothing would ever tell it that it had gone
    /// stale.
    /// </summary>
    /// <remarks>
    /// Pressed again while the fetch is still on its way, it turns them off: the fetch is called off
    /// and its answer dropped. Otherwise a second press — Ctrl+H twice, quickly — started a second
    /// fetch rather than changing its mind, and both landed showing them.
    /// </remarks>
    /// <returns>False when the fetch couldn't be made. <see cref="ShowOrHideCompletedAsync"/> says why.</returns>
    public async Task<bool> ToggleCompletedAsync(CancellationToken ct = default)
        => await ShowOrHideCompletedAsync(ct) == CompletedToggle.Done;

    /// <summary>
    /// <see cref="ToggleCompletedAsync"/>, saying why when the fetch couldn't be made.
    /// </summary>
    /// <remarks>
    /// The reason is this fetch's own rather than read off the status afterwards. A pause from an
    /// earlier rate limit can still be standing when a later fetch finds the network gone, and the
    /// status alone would have called that one a rate limit too.
    /// </remarks>
    /// <returns>What came of it</returns>
    public async Task<CompletedToggle> ShowOrHideCompletedAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? fetching = null;

        lock (_publishing)
        {
            if (_fetchingCompleted is { } underway)
            {
                underway.Cancel();
                _fetchingCompleted = null;
                return CompletedToggle.Done;
            }

            if (ShowingCompleted)
            {
                ShowingCompleted = false;
                CompletedTruncated = false;
            }
            else
            {
                fetching = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _fetchingCompleted = fetching;
            }
        }

        if (fetching is null)
        {
            _engine.ClearCompleted();
            Publish();
            return CompletedToggle.Done;
        }

        try
        {
            var fetch = await _engine.FetchCompletedAsync(fetching.Token);

            lock (_publishing)
            {
                NoteReachable(true);

                // Turned off while it was on its way: the answer is for a question nobody's asking.
                if (!fetching.IsCancellationRequested)
                {
                    CompletedTruncated = fetch.Truncated;
                    ShowingCompleted = true;
                }
            }
        }
        catch (OperationCanceledException) when (fetching.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Called off by the second press, which has already said what it did.
        }
        catch (TodoistRateLimitException ex)
        {
            // Being refused is not being unreachable: the cached view is current and the network is
            // fine. Reported as offline it would have read as "showing cached", which is wrong.
            Pause(ex);
            return CompletedToggle.RateLimited;
        }
        catch (TodoistNetworkException ex)
        {
            // Nothing to show and no way to get it. Left off rather than switched on and empty,
            // which would read as "you have completed nothing".
            lock (_publishing)
                NoteReachable(false, ex);

            return ex.Status == 403 ? CompletedToggle.Refused : CompletedToggle.Offline;
        }
        finally
        {
            bool abandoned;
            lock (_publishing)
            {
                if (_fetchingCompleted == fetching)
                    _fetchingCompleted = null;

                // Only while nothing has been asked for since: a third press may have a fetch of
                // its own on the way, and this one's leavings mustn't clear that.
                abandoned = fetching.IsCancellationRequested && _fetchingCompleted is null && !ShowingCompleted;
            }

            if (abandoned)
                _engine.ClearCompleted();

            fetching.Dispose();

            // A rejected token propagates from here too, and the status has to say so.
            Publish();
        }

        return CompletedToggle.Done;
    }

    /// <summary>The fetch of completed tasks still on its way, or null when there's none.</summary>
    private CancellationTokenSource? _fetchingCompleted;

    /// <summary>
    /// Whether completed tasks are on their way, so a press that will call the fetch off isn't
    /// announced as one starting it.
    /// </summary>
    public bool FetchingCompleted
    {
        get
        {
            lock (_publishing)
                return _fetchingCompleted is not null;
        }
    }

    /// <summary>Reopens a completed task, moving it back among the active ones.</summary>
    public void Reopen(string id)
    {
        var named = Named(id);
        _engine.ReopenItem(id);

        // Put back on purpose, so there's nothing left to keep it on the list for.
        lock (_publishing)
            _ticked.Remove(id);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryReopened, named), $"reopen:{id}");
        Publish();
    }

    // ---- Navigation ----------------------------------------------------------------------------

    public void Select(ViewSelection selection) => Open(selection, selection.Key);

    /// <summary>
    /// Opens a view: what is selected, which row is lit, and the search let go of.
    /// </summary>
    /// <remarks>
    /// The one place a view is opened, so every way of opening one behaves the same — clicking the
    /// tree, stepping through it with the keyboard, and the palette. Doing it at each of them
    /// instead is how they came to differ.
    ///
    /// The search goes because it is a question about the whole account and opening a view is a
    /// different question. Left on, the rows stayed the search's and opening a view did nothing
    /// anyone could see: it was open underneath with nothing to show for it.
    /// </remarks>
    /// <param name="selection">The view to open</param>
    /// <param name="key">The sidebar row it was opened from, which a favourited project has two of</param>
    private void Open(ViewSelection selection, string key)
    {
        lock (_publishing)
        {
            Selection = selection;
            SelectedKey = key;
            SearchQuery = string.Empty;
        }

        Remember(key);
        Publish();
    }

    /// <summary>How many views the tray offers a way back to.</summary>
    private const int MostRecentViews = 5;

    /// <summary>
    /// How many are kept, which is more than are shown.
    /// </summary>
    /// <remarks>
    /// The ones shown are whittled down from these — the view being looked at now comes out, and so
    /// does anything the account no longer has — so keeping only five would leave a short list
    /// shorter still.
    /// </remarks>
    private const int RecentKept = 12;

    /// <summary>The keys of views opened this session, newest first.</summary>
    private readonly List<string> _recent = [];

    /// <summary>
    /// Held while <see cref="_recent"/> is read or changed: a view is opened on the window's thread,
    /// and the list is renamed in a publish, which can be on the sync loop's.
    /// </summary>
    private readonly Lock _recentGate = new();

    /// <summary>
    /// The views most recently opened, newest first, as a way back to them.
    /// </summary>
    /// <remarks>
    /// Read against the sidebar each time rather than stored as labels, so a project renamed or
    /// deleted elsewhere doesn't linger here under a name the account no longer uses.
    ///
    /// The view being looked at now is left out. From the tray, where this is offered, that view is
    /// what opening the window gives you anyway, and an entry that lands you where you already are
    /// is one of five places wasted.
    ///
    /// Told apart by what they open rather than by the row they were opened from: a favourited
    /// project is two rows with two keys, and offering it once from Favourites and again from the
    /// tree would be the same project twice under the same name.
    /// </remarks>
    public IReadOnlyList<RecentView> RecentViews
    {
        get
        {
            var here = Sidebar.FirstOrDefault(n => n.Key == SelectedKey);

            List<string> recent;
            lock (_recentGate)
                recent = [.. _recent];

            return recent
                .Select(k => Sidebar.FirstOrDefault(n => n.Key == k))
                .OfType<SidebarNode>()
                .Where(n => here is null || !Identity(n).Equals(Identity(here)))
                .DistinctBy(Identity)
                .Take(MostRecentViews)
                .Select(n => new RecentView(n.Key, Describe(n)))
                .ToList();
        }
    }

    /// <summary>
    /// What makes two sidebar rows the same view.
    /// </summary>
    /// <remarks>
    /// A label is known by its name, and Todoist lets two differ by case alone while a task's
    /// labels join to either — so they're one view here, as they are everywhere else in this file.
    /// </remarks>
    /// <param name="node">The row to identify</param>
    /// <returns>What it opens, whatever row it was opened from</returns>
    private static (SidebarKind Kind, string Id) Identity(SidebarNode node)
        => (node.Kind, node.Kind == SidebarKind.Label ? node.Id.ToLowerInvariant() : node.Id);

    /// <summary>
    /// What to call a view in a flat list.
    /// </summary>
    /// <remarks>
    /// The sidebar says what a row is by where it sits; a menu has only the words. A label carries
    /// the <c>@</c> it's written with, and a section names its project — "Backlog" under two
    /// projects is two entries reading the same otherwise. A team's filter names the team, for the
    /// same reason.
    /// </remarks>
    /// <param name="node">The row being offered</param>
    /// <returns>Its name, said so it can't be mistaken for another row's</returns>
    private string Describe(SidebarNode node)
    {
        if (node.Kind == SidebarKind.Label)
            return "@" + node.Label;

        if (node.Team is { } team) return $"{team} › {node.Label}";

        if (node.Kind != SidebarKind.Section)
            return node.Label;

        var snapshot = _engine.Snapshot();
        var owner = snapshot.Sections.FirstOrDefault(s => s.Id == node.Id)?.ProjectId is { } project
            ? snapshot.Projects.FirstOrDefault(p => p.Id == project)?.Name
            : null;

        return owner is { Length: > 0 } ? $"{owner} › {node.Label}" : node.Label;
    }

    /// <summary>Notes a view as the most recently opened, keeping each one once.</summary>
    /// <param name="key">The sidebar key of the view just opened</param>
    private void Remember(string key)
    {
        lock (_recentGate)
        {
            _recent.Remove(key);
            _recent.Insert(0, key);

            if (_recent.Count > RecentKept)
                _recent.RemoveRange(RecentKept, _recent.Count - RecentKept);
        }
    }

    /// <summary>
    /// Puts each view in <see cref="_recent"/> under the id the server has given it.
    /// </summary>
    /// <remarks>
    /// Done as the server's ids arrive rather than when the list is read. The engine only remembers
    /// a rename for so long, and a view still held under its old key once it had forgotten would
    /// drop out for good. It's also what lets opening the view again under its new key find it,
    /// rather than hold it a second time and take two of the places kept.
    /// </remarks>
    private void FollowRenameInRecent()
    {
        lock (_recentGate)
        {
            for (var i = 0; i < _recent.Count; i++)
                _recent[i] = RenamedKey(_recent[i]);
        }
    }

    /// <summary>
    /// The sidebar row that is selected, which is not the same as the selection: a favourited project
    /// appears twice, and the two rows are told apart by their key alone.
    /// </summary>
    public string SelectedKey { get; private set; } = ViewSelection.Default.Key;

    /// <summary>
    /// Opens the view a sidebar key names. A restart goes through <see cref="RestoreView"/> instead.
    /// </summary>
    /// <returns>False when nothing in the sidebar has that key, so the caller can leave things be.</returns>
    public bool SelectByKey(string? key)
    {
        if (key is null || Sidebar.FirstOrDefault(n => n.Key == key) is not { Opens: true } node)
        {
            return false;
        }

        Open(SelectionOf(node), node.Key);
        return true;
    }

    /// <summary>
    /// Opens the view the window was left on last time, or leaves it on Today when there's none to
    /// go back to.
    /// </summary>
    /// <remarks>
    /// Today covers a view that was never saved and one the cache no longer has. A view the cache
    /// does have opens straight away, so the window comes up where it was left, and is checked
    /// again once the first sync is back — see <see cref="SettleRestore"/>.
    /// </remarks>
    /// <param name="key">The sidebar key that was saved, or null when nothing was</param>
    public void RestoreView(string? key)
    {
        var restored = SelectByKey(key);

        lock (_publishing)
            _unconfirmedRestore = restored;
    }

    /// <summary>
    /// Whether a restart reopened a view from the cache, and no sync has come back since to say
    /// whether the account still has it.
    /// </summary>
    private bool _unconfirmedRestore;

    /// <summary>
    /// Falls back to Today, after a restart, when the view on screen is one the account no longer
    /// has.
    /// </summary>
    /// <remarks>
    /// The cache a view is reopened from is only as fresh as the last sync before the restart, so a
    /// label deleted on the phone in between came back as an empty view of nothing. The first sync
    /// to return is the first word on whether it's really there. It's asked of whatever's on screen
    /// by then, which may be a view opened since out of the same stale cache.
    ///
    /// The selection is checked as well as the row it was opened from: a favourited project that's
    /// been unstarred elsewhere has lost its row under Favourites, but it's still a project, and
    /// it's still there to show.
    /// </remarks>
    private void SettleRestore()
    {
        _unconfirmedRestore = false;

        if (Sidebar.Any(n => n.Key == SelectedKey || n.Key == Selection.Key))
            return;

        Selection = ViewSelection.Default;
        SelectedKey = Selection.Key;
    }

    /// <summary>
    /// Whether the account still holds the project, section, label or filter a view is of.
    /// </summary>
    /// <remarks>
    /// An archived project or section counts as gone, as it does in the sidebar: its tasks aren't
    /// shown, and nothing should be filed into it. A smart view is always there.
    /// </remarks>
    /// <param name="view">The view to look for</param>
    /// <param name="snapshot">The account as it stands</param>
    /// <returns>False when what it's of has gone</returns>
    private static bool StillHeld(ViewSelection view, ModelSnapshot snapshot) => view switch
    {
        { View: not null } => true,
        { ProjectId: { } id } => snapshot.Projects.Any(p => p.Id == id && !p.IsArchived),
        { SectionId: { } id } => snapshot.Sections.Any(s => s.Id == id && !s.IsArchived),
        { LabelName: { } name } => snapshot.Labels.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)),
        { FilterId: { } id } => snapshot.Filters.Any(f => f.Id == id),
        { WorkspaceFilterId: { } id } => snapshot.WorkspaceFilters.Any(f => f.Id == id),
        _ => true,
    };

    /// <summary>
    /// Moves the selection onto the id the server has given a project or section made here.
    /// </summary>
    /// <remarks>
    /// One made here goes by an id of our own until the sync that sends it comes back with the
    /// server's. The selection kept the old one, so a project opened as soon as it was made went
    /// empty a moment later with nothing lit in the sidebar: its tasks had moved to the new id, and
    /// so had its row. Labels are selected by name and filters are never made here, so neither of
    /// them is renamed under it.
    /// </remarks>
    private void FollowRename()
    {
        var renamed = Selection with
        {
            ProjectId = Selection.ProjectId is { } project ? _engine.Resolve(project) : null,
            SectionId = Selection.SectionId is { } section ? _engine.Resolve(section) : null,
        };

        if (renamed == Selection)
            return;

        // The key is renamed as it stands rather than worked out again from the selection, so a
        // project opened from its copy under Favourites stays on that row.
        Selection = renamed;
        SelectedKey = RenamedKey(SelectedKey);
    }

    /// <summary>
    /// Puts the folded tasks and the ones just ticked off under the ids the server has given them.
    /// </summary>
    /// <remarks>
    /// A task made here goes by an id of our own until the sync that sends it comes back. Held
    /// under the old one, a task folded offline unfolded after that sync, and the folds saved for
    /// the next start named a task nobody has; a new task just ticked off dropped off the list
    /// before its moment was up. Done as the ids arrive, since the engine only remembers a rename
    /// for so long.
    /// </remarks>
    private void FollowRenameInTasks()
    {
        foreach (var id in _collapsed.ToList())
        {
            if (_engine.Resolve(id) is var renamed && renamed != id)
            {
                _collapsed.Remove(id);
                _collapsed.Add(renamed);
            }
        }

        foreach (var (id, ticked) in _ticked.ToList())
        {
            var renamed = _engine.Resolve(id);
            var under = ticked.Under.Select(_engine.Resolve).ToList();

            if (renamed == id && under.SequenceEqual(ticked.Under, StringComparer.Ordinal))
                continue;

            _ticked.Remove(id);
            _ticked[renamed] = ticked with { Under = under };
        }
    }

    /// <summary>The start of each sidebar key that carries an id the server can rename.</summary>
    private static readonly string[] Renameable =
    [
        SidebarKeys.For(SidebarKind.Project, string.Empty),
        SidebarKeys.Favourite(SidebarKind.Project, string.Empty),
        SidebarKeys.For(SidebarKind.Section, string.Empty),
    ];

    /// <summary>
    /// The key a sidebar row goes by now, given the one it was opened by.
    /// </summary>
    /// <remarks>
    /// Only a project's rows and a section's carry an id the server can rename. Every other key
    /// comes back as it was.
    /// </remarks>
    /// <param name="key">A sidebar key that's been held since the row was opened</param>
    /// <returns>The key under the server's id, or the same key when nothing has renamed it</returns>
    private string RenamedKey(string key)
        => Renameable.FirstOrDefault(p => key.StartsWith(p, StringComparison.Ordinal)) is { } prefix
            ? prefix + _engine.Resolve(key[prefix.Length..])
            : key;

    /// <summary>
    /// Moves the label view, the row it's lit on and the recent views onto the names a sync has
    /// given labels.
    /// </summary>
    /// <remarks>
    /// A label view is held by name, so a rename made on another device read as a deletion and the
    /// window fell back to Today. A label keeps its id across a rename, which is what matches the
    /// name it had at the last publish to the one it has now. A name another label still answers to
    /// isn't followed: that view hasn't gone anywhere. Nor is one whose labels went to different
    /// names, since neither of them is the view that was open; it falls back as a deletion does.
    /// </remarks>
    /// <param name="before">The account as the last publish saw it, or null before the first</param>
    /// <param name="after">The account as it stands now</param>
    private void FollowLabelRename(ModelSnapshot? before, ModelSnapshot after)
    {
        if (before is null) return;

        var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var split = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var old in before.Labels.Where(l => l.Id.Length > 0))
        {
            var id = _engine.Resolve(old.Id);
            if (after.Labels.FirstOrDefault(l => l.Id == id) is not { } now || now.Name == old.Name) continue;
            if (after.Labels.Any(l => l.Id != id && string.Equals(l.Name, old.Name, StringComparison.OrdinalIgnoreCase))) continue;

            if (!renames.TryAdd(old.Name, now.Name) && !string.Equals(renames[old.Name], now.Name, StringComparison.OrdinalIgnoreCase))
            {
                split.Add(old.Name);
            }
        }

        foreach (var ambiguous in split)
        {
            renames.Remove(ambiguous);
        }

        if (renames.Count == 0) return;

        // The row is renamed whether or not the selection is: a rename made here has already moved
        // the selection, but not off the label's copy under Favourites.
        if (Selection.LabelName is { } name && renames.TryGetValue(name, out var renamed)) Selection = ViewSelection.OfLabel(renamed);
        SelectedKey = RenamedLabelKey(SelectedKey, renames);

        lock (_recentGate)
        {
            for (var i = 0; i < _recent.Count; i++)
            {
                _recent[i] = RenamedLabelKey(_recent[i], renames);
            }
        }

        Rekey(_groupBy, key => RenamedLabelKey(key, renames));

        var following = _subtaskViews.Select(key => RenamedLabelKey(key, renames)).ToList();
        _subtaskViews.Clear();
        _subtaskViews.UnionWith(following);
    }

    /// <summary>
    /// Moves each view's grouping onto the key its view goes by now.
    /// </summary>
    /// <remarks>
    /// A project made here gets the server's id at the next sync, and a label renamed anywhere
    /// gets its new name. Left under the old key, the view lost its grouping and the old key was
    /// saved for nothing. A key already in use keeps what it had.
    /// </remarks>
    /// <param name="groupings">Each view's column, by its key</param>
    /// <param name="renamed">The key a view goes by now, given the one it went by</param>
    private static void Rekey(Dictionary<string, TaskColumn> groupings, Func<string, string> renamed)
    {
        foreach (var (key, column) in groupings.ToList())
        {
            var now = renamed(key);
            if (now == key) continue;

            groupings.Remove(key);
            groupings.TryAdd(now, column);
        }
    }

    /// <summary>The start of each sidebar key that carries a label's name.</summary>
    private static readonly string[] LabelKeys =
    [
        SidebarKeys.For(SidebarKind.Label, string.Empty),
        SidebarKeys.Favourite(SidebarKind.Label, string.Empty),
    ];

    /// <summary>
    /// The key a label's sidebar row goes by once the label's been renamed.
    /// </summary>
    /// <param name="key">A sidebar key that's been held since the row was opened</param>
    /// <param name="renames">Each label name a sync has taken away, to the name it's now</param>
    /// <returns>The key under the label's new name, or the same key when it isn't a renamed label's</returns>
    private static string RenamedLabelKey(string key, Dictionary<string, string> renames)
        => LabelKeys.FirstOrDefault(p => key.StartsWith(p, StringComparison.Ordinal)) is { } prefix
            && renames.TryGetValue(key[prefix.Length..], out var renamed)
            ? prefix + renamed
            : key;

    /// <summary>
    /// Moves to the next or previous view, skipping the headings and folders and stopping at either end.
    /// </summary>
    /// <remarks>
    /// Stepped by key rather than by selection, so the Favourites copy of a project is a row of its
    /// own: stepping by selection jumped to that project's other copy down in the tree, and there was
    /// no way to walk through the Favourites group at all.
    /// </remarks>
    /// <returns>False when there was nowhere to move to.</returns>
    public bool SelectAdjacent(int offset)
    {
        var rows = Sidebar.Where(n => n.Opens).ToList();
        if (rows.Count == 0)
            return false;

        var current = rows.FindIndex(n => n.Key == SelectedKey);
        var next = current < 0 ? 0 : Math.Clamp(current + offset, 0, rows.Count - 1);
        if (next == current)
            return false;

        var node = rows[next];
        Open(SelectionOf(node), node.Key);
        return true;
    }

    /// <summary>The view a sidebar row opens. Only for a row that <see cref="SidebarNode.Opens"/>.</summary>
    public static ViewSelection SelectionOf(SidebarNode node) => node.Kind switch
    {
        SidebarKind.SmartView => ViewSelection.Of(node.View ?? SmartView.Today),
        SidebarKind.Section => ViewSelection.OfSection(node.Id),
        SidebarKind.Label => ViewSelection.OfLabel(node.Id),
        SidebarKind.Filter => ViewSelection.OfFilter(node.Id),
        SidebarKind.WorkspaceFilter => ViewSelection.OfWorkspaceFilter(node.Id),
        _ => ViewSelection.OfProject(node.Id),
    };

    public void Search(string query)
    {
        lock (_publishing)
            SearchQuery = query ?? string.Empty;

        Republish();
    }

    // ---- Task intents --------------------------------------------------------------------------

    public void Rename(string id, string content)
    {
        // The old name is the half worth saying: the new one is on the row in front of them.
        var was = Named(id);
        _engine.UpdateItem(id, new JsonObject { ["content"] = content });

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryRenamed, was, content), $"rename:{id}");
        Publish();
    }

    /// <summary>
    /// The description on whatever the panel is about, as the markdown the account stores. Empty
    /// for something with none, and for something the account no longer holds.
    /// </summary>
    /// <param name="kind">Which of the two the id names, since the id alone doesn't say</param>
    /// <param name="id">The task or project to read, or null for neither</param>
    /// <returns>The markdown, or empty</returns>
    public string DescriptionOf(SubjectKind kind, string? id) => (kind, id) switch
    {
        (SubjectKind.Task, { } task) => _engine.DescriptionOf(task),
        (SubjectKind.Project, { } project) => _engine.ProjectDescriptionOf(project),
        _ => string.Empty,
    };

    /// <summary>
    /// Writes the description on a task or a project.
    /// </summary>
    /// <remarks>
    /// The kind decides which command is queued, and it comes from the caller rather than from
    /// looking the id up in one store and then the other: Todoist ids are only unique within a
    /// resource type, so a guess would eventually write a task's description onto a project.
    /// </remarks>
    /// <param name="kind">Which of the two the id names</param>
    /// <param name="id">The task or project to write to</param>
    /// <param name="description">The markdown to store</param>
    public void SetDescription(SubjectKind kind, string id, string description)
    {
        switch (kind)
        {
            case SubjectKind.Task:
                _engine.UpdateItem(id, new JsonObject { ["description"] = description });
                break;

            case SubjectKind.Project:
                _engine.SetProjectDescription(id, description);
                break;

            default:
                return;
        }

        // The one a run of writes is most likely to come from: typing sends one every time the
        // typing pauses, so an afternoon on a description is a line rather than forty.
        History.Note(
            kind == SubjectKind.Task
                ? string.Format(CultureInfo.CurrentCulture, Strings.HistoryDescriptionEdited, Named(id))
                : Strings.HistoryDescriptionEditedProject,
            $"description:{kind}:{id}");

        Publish();
    }

    /// <summary>
    /// Whether the description of what the panel is about can be written, and when it can't, why —
    /// because the panel has to say so, and the three reasons don't read the same.
    /// </summary>
    /// <param name="kind">Which of the two the id names</param>
    /// <param name="id">The task or project the panel is on, or null for neither</param>
    /// <returns>What the panel may do with this description</returns>
    public DescriptionAccess AccessToDescriptionOf(SubjectKind kind, string? id)
    {
        var access = Access(kind, id);

        // Shown but not written to while the token's been turned away: nothing typed could be kept.
        return access is DescriptionAccess.Writable && ReconnectNeeded ? DescriptionAccess.ReadOnly : access;
    }

    private DescriptionAccess Access(SubjectKind kind, string? id) => (kind, id) switch
    {
        // Out of the live model: a completed task fetched from the archive. Shown, not written to,
        // because an edit would be declined rather than queued.
        // Nor one the account's role in the project won't let it change.
        (SubjectKind.Task, { } task) => _engine.Holds(task) && _engine.ActionsOnTasks([task]).HasFlag(ProjectActions.EditTasks)
            ? DescriptionAccess.Writable
            : DescriptionAccess.ReadOnly,

        (SubjectKind.Project, { } project) when _engine.IsInboxProject(project) => DescriptionAccess.NotKept,
        (SubjectKind.Project, { } project) => _engine.HoldsProject(project) && _engine.ActionsInProject(project).HasFlag(ProjectActions.EditProject)
            ? DescriptionAccess.Writable
            : DescriptionAccess.ReadOnly,

        _ => DescriptionAccess.Nothing,
    };

    // ---- Comments ------------------------------------------------------------------------------

    /// <summary>
    /// How many comments a task or a project has.
    /// </summary>
    /// <remarks>
    /// Read from the count the sync already keeps, rather than by asking for the comments and
    /// counting them: that builds a row for each one and formats its date, which is a great deal of
    /// work for a number, and this is asked on every render. Off the snapshot the last publish took,
    /// too, rather than a fresh one, which projects every task in the account; every change to a
    /// comment publishes, so it's the count on screen.
    /// </remarks>
    /// <param name="ownerId">The task or project to count for</param>
    /// <returns>How many it has, and none for anything not held</returns>
    public int CommentCountOn(string? ownerId)
        => ownerId is not null && _projectedFrom is { } snapshot ? snapshot.CommentCounts.GetValueOrDefault(ownerId) : 0;

    /// <summary>
    /// The comments on a task or a project, oldest first and ready to draw.
    /// </summary>
    /// <param name="ownerId">The task or project whose comments are wanted</param>
    /// <returns>Its comments, or an empty list when it has none or isn't held</returns>
    public IReadOnlyList<CommentRow> CommentsOn(string? ownerId)
    {
        var zone = _engine.Snapshot().TimeZone;
        return _engine.CommentsFor(ownerId)
            .Select(c => new CommentRow(c.Id, c.Content, Posted(c.PostedAt, zone), c.Attachment, _engine.CommentChangeRefusal(c)))
            .ToList();
    }

    /// <summary>
    /// When a comment was posted, in the account's own timezone.
    /// </summary>
    /// <remarks>
    /// Empty for one that hasn't reached the server, which is how the pane knows to say so. That is
    /// the ordinary state of a comment written offline, not an error.
    /// </remarks>
    /// <param name="postedAt">The instant the server wrote, or null</param>
    /// <param name="zone">The account's timezone</param>
    /// <returns>A short local date and time, or empty when it hasn't been posted yet</returns>
    private static string Posted(string? postedAt, TimeZoneInfo zone)
    {
        if (postedAt is null || !DateTimeOffset.TryParse(postedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
            return string.Empty;

        return DisplayDates.DateAndTime(TimeZoneInfo.ConvertTime(when, zone).DateTime, CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// Whether a comment can be added to this task or project at all. Never while the token's been
    /// turned away: the box empties as it sends, so a refused comment would take the typing with it.
    /// </summary>
    public bool CanCommentOn(string? ownerId) => !ReconnectNeeded && _engine.CanComment(ownerId);

    /// <summary>
    /// Why a task or project can't be commented on, where it's the project that won't have it.
    /// </summary>
    /// <param name="ownerId">The task or project, or null for neither</param>
    /// <returns>The reason, or null when the project allows it, whatever else might not</returns>
    public string? CommentRefusal(string? ownerId) => ownerId is null ? null : _engine.CommentRefusal(ownerId);

    /// <summary>Adds a comment to a task or a project.</summary>
    /// <param name="ownerId">The task or project to comment on</param>
    /// <param name="content">The comment, as markdown</param>
    /// <returns>False when there was nothing to say, or nothing held to say it about</returns>
    public bool AddComment(string? ownerId, string content)
    {
        if (ownerId is null || string.IsNullOrWhiteSpace(content))
            return false;

        if (_engine.AddComment(ownerId, content.Trim()) is null)
            return false;

        // Not "on X". A comment hangs off a task or a project and the id alone doesn't say which —
        // the same reason SetDescription is told the kind rather than guessing it. Naming it would
        // mean plumbing that through here too, and until it is, saying nothing beats saying "a
        // task" about a project. It reads alongside the edit and delete lines, which say no more.
        History.Note(Strings.HistoryCommentAdded, $"comment:add:{ownerId}");
        Publish();
        return true;
    }

    /// <summary>Rewrites a comment.</summary>
    /// <returns>
    /// False when there was nothing left to say, which is a delete rather than an edit, or when
    /// what it's on can't be commented on now
    /// </returns>
    public bool EditComment(string id, string content)
    {
        if (string.IsNullOrWhiteSpace(content) || !CanChangeComment(id))
            return false;

        _engine.EditComment(id, content.Trim());

        History.Note(Strings.HistoryCommentEdited, $"comment:edit:{id}");
        Publish();
        return true;
    }

    /// <summary>Removes a comment. Not undoable — Todoist has no undelete.</summary>
    /// <returns>False when what it's on can't be commented on now, so nothing was removed</returns>
    public bool DeleteComment(string id)
    {
        if (!CanChangeComment(id))
            return false;

        _engine.DeleteComment(id);

        History.Note(Strings.HistoryCommentDeleted, $"comment:delete:{id}");
        Publish();
        return true;
    }

    /// <summary>
    /// Whether a comment can be changed: what it's on can be commented on at all.
    /// </summary>
    /// <remarks>
    /// The pane goes read-only for a task out of the archive, or while the token's been turned away,
    /// but a key reaching the presenter some other way mustn't get round that. Asked here as well,
    /// on the same terms as <see cref="CanCommentOn"/>.
    /// </remarks>
    /// <param name="id">The comment</param>
    /// <returns>False as well for a comment the account doesn't hold</returns>
    private bool CanChangeComment(string id)
    {
        var held = _engine.Resolve(id);
        var owner = _engine.RawResource(ResourceType.Notes, held)?["item_id"]?.ToString()
                    ?? _engine.RawResource(ResourceType.ProjectNotes, held)?["project_id"]?.ToString();

        return CanCommentOn(owner);
    }

    // ---- Attachments ---------------------------------------------------------------------------

    /// <summary>
    /// Empties the download cache, returning how many files went.
    /// </summary>
    /// <remarks>
    /// Nothing in it is authoritative — every file can be fetched again — so this needs no
    /// confirming and loses nothing.
    /// </remarks>
    public int ClearDownloads() => _fetcher?.Cache.Clear() ?? 0;

    /// <summary>Applies changed cache caps, and sweeps against them straight away.</summary>
    public void SetDownloadLimits(CacheLimits limits)
    {
        if (_fetcher is null)
            return;

        _fetcher.Cache.Limits = limits;
        _fetcher.Cache.Sweep();
    }

    /// <summary>Whether a file is already downloaded, so the UI can offer to open rather than fetch.</summary>
    public bool IsAttachmentHeld(FileAttachment? attachment)
        => attachment is not null && _fetcher?.IsHeld(attachment) == true;

    /// <summary>
    /// Gets an attachment onto this machine, from the cache when it's already here.
    /// </summary>
    /// <remarks>
    /// Every outcome that isn't Ready is an ordinary answer with something to say. Offline, not
    /// having the file is the expected state, and the caller's job is to say so and offer to try
    /// again — never to fail silently.
    /// </remarks>
    public Task<FetchResult> FetchAttachmentAsync(FileAttachment attachment, IProgress<long>? progress = null, CancellationToken ct = default)
        => _fetcher is null
            ? Task.FromResult(new FetchResult(FetchOutcome.Failed, Message: Strings.DownloadsUnavailable))
            : _fetcher.FetchAsync(attachment, progress, ct);

    /// <summary>
    /// Puts a copy of an attachment in a folder under its own name, fetching it first if it isn't
    /// here.
    /// </summary>
    /// <remarks>
    /// Answers as fetching does, so the caller says the same things about a file it can't get. A
    /// name that's already taken in the folder isn't written over, so the copy's path is the one to
    /// report: it may carry a number the original didn't.
    /// </remarks>
    public Task<FetchResult> SaveAttachmentAsync(FileAttachment attachment, string folder, IProgress<long>? progress = null, CancellationToken ct = default)
        => _fetcher is null
            ? Task.FromResult(new FetchResult(FetchOutcome.Failed, Message: Strings.DownloadsUnavailable))
            : _fetcher.SaveAsync(attachment, folder, progress, ct);

    /// <summary>
    /// What to say about a file that's too big to go on this task or project.
    /// </summary>
    /// <remarks>
    /// Asked before uploading rather than after — a clear refusal beats a transfer that runs and
    /// then fails. In a workspace project it's the workspace's plan that counts, so the message says
    /// so: someone on Pro would otherwise be told their own plan stops at a size it doesn't.
    /// </remarks>
    /// <param name="ownerId">The task or project the file's going on</param>
    /// <param name="fileName">What the file's called, for the message</param>
    /// <param name="bytes">Its size</param>
    /// <returns>The message, or null when the file fits or the limit isn't known</returns>
    public string? UploadRefusal(string? ownerId, string fileName, long bytes)
    {
        var (limits, fromWorkspace) = _engine.UploadLimitsFor(ownerId);
        if (limits is null || limits.AllowsUploadOf(bytes)) return null;

        // Rounded up, to a decimal place: a file only just over would otherwise be given the limit's
        // own size, and be told it's too big for it.
        var megabytes = Math.Ceiling(bytes * 10 / (1024.0 * 1024)) / 10;

        return string.Format(
            CultureInfo.CurrentCulture,
            fromWorkspace ? Strings.UploadTooBigForWorkspace : Strings.UploadTooBig,
            fileName,
            megabytes,
            limits.UploadLimitMb);
    }

    /// <summary>
    /// Adds a comment carrying a file. Online only, and by design — see <see cref="SyncEngine"/>.
    /// </summary>
    /// <returns>False when the owner isn't held; throws when the upload itself fails</returns>
    public async Task<bool> AddCommentWithFileAsync(string? ownerId, string content, string path, CancellationToken ct = default)
    {
        if (ownerId is null)
            return false;

        await using var file = File.OpenRead(path);
        var added = await _engine.AddCommentWithFileAsync(ownerId, content.Trim(), file, Path.GetFileName(path), ct);

        Publish();
        return added is not null;
    }

    /// <summary>
    /// Takes the file off a comment, leaving what was said. The upload behind it is deleted once
    /// Todoist has accepted the change, so it works offline like any other.
    /// </summary>
    /// <param name="commentId">The comment</param>
    /// <returns>
    /// Null when it worked, or what to tell the user: the comment can't be changed now and still has
    /// its file
    /// </returns>
    public string? DetachFile(string commentId)
    {
        // On the same terms as an edit or a delete. The pane asks before it gets here, but the token
        // can be turned away while its question is up, and the comment would change regardless.
        if (!CanChangeComment(commentId)) return Strings.FileNotRemoved;

        _engine.DetachFile(commentId);
        Publish();
        return null;
    }

    /// <summary>A gentle list of what has been done to the account this session.</summary>
    /// <remarks>
    /// Given the presenter's own clock rather than reaching for one. The folding rule is about
    /// elapsed time, and two time sources in here would mean a test could fix one and not the
    /// other — which is a test that passes while saying nothing.
    /// </remarks>
    public ActionHistory History { get; }

    /// <summary>
    /// What a task is called, in the form a line of history quotes it.
    /// </summary>
    /// <remarks>
    /// Asked before the change rather than after: a delete takes the name with it, and a rename
    /// makes the old one the interesting half. A task the model has never heard of is quoted as
    /// nothing at all, which reads better in a sentence than an id nobody recognises.
    ///
    /// A completed task fetched from the archive is named from there, since that's where the row
    /// being acted on came from.
    /// </remarks>
    /// <param name="id">The task to name</param>
    /// <returns>Its content in quotes, or "a task" where there is no name to give</returns>
    private string Named(string id)
    {
        var snapshot = _engine.Snapshot();
        return NameOf(snapshot.Items.FirstOrDefault(i => i.Id == id) ?? snapshot.CompletedItems.FirstOrDefault(i => i.Id == id));
    }

    /// <summary>What a task is called in a line of history, once it's been found.</summary>
    /// <param name="item">The task, or null when there's none to name</param>
    /// <returns>Its content in quotes, or "a task" where there is no name to give</returns>
    private static string NameOf(TaskItem? item)
        => item is { Content.Length: > 0 }
            ? string.Format(CultureInfo.CurrentCulture, Strings.HistoryTaskNamed, item.Content)
            : Strings.HistoryTaskUnnamed;

    public void SetPriority(string id, Priority priority)
    {
        var named = Named(id);
        _engine.UpdateItem(id, PriorityChange(priority));
        NotePriority(id, named, priority);
        Publish();
    }

    /// <summary>The change to a task that gives it a priority.</summary>
    /// <param name="priority">The priority to give it</param>
    /// <returns>The field to write</returns>
    private static JsonObject PriorityChange(Priority priority) => new() { ["priority"] = PriorityMap.ToApi(priority) };

    /// <summary>Puts a priority given to a task in the history.</summary>
    /// <param name="id">The task</param>
    /// <param name="named">What it's called, from before the change</param>
    /// <param name="priority">The priority it was given</param>
    private void NotePriority(string id, string named, Priority priority)
        => History.Note(
            priority == Priority.P4
                ? string.Format(CultureInfo.CurrentCulture, Strings.HistoryPriorityCleared, named)
                : string.Format(CultureInfo.CurrentCulture, Strings.HistoryPrioritySet, named, (int)priority),
            $"priority:{id}");

    /// <summary>Sets or, with a null date, clears the due date.</summary>
    public void SetDue(string id, DateOnly? date, TimeOnly? time = null)
    {
        var named = Named(id);
        _engine.UpdateItem(id, new JsonObject { ["due"] = ItemFields.Due(date, time) });
        NoteDue(id, named, date);
        Publish();
    }

    /// <summary>Puts a due date given to a task, or taken away, in the history.</summary>
    /// <param name="id">The task</param>
    /// <param name="named">What it's called, from before the change</param>
    /// <param name="date">The day it was given, or null when its due date was cleared</param>
    private void NoteDue(string id, string named, DateOnly? date)
        => History.Note(
            date is { } day
                ? string.Format(CultureInfo.CurrentCulture, Strings.HistoryDueSet, named, DisplayDates.DayMonth(day, CultureInfo.CurrentCulture))
                : string.Format(CultureInfo.CurrentCulture, Strings.HistoryDueCleared, named),
            $"due:{id}");

    /// <summary>Puts a due date set from words in the history.</summary>
    /// <param name="id">The task</param>
    /// <param name="named">What it's called, from before the change</param>
    /// <param name="text">The words</param>
    private void NoteDueWords(string id, string named, string text)
        => History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryDueSetText, named, text.Trim()), $"due:{id}");

    /// <summary>
    /// Moves a task to another day, keeping the time it's due at and any repeat it's on.
    /// </summary>
    /// <remarks>
    /// What the Schedule menu does, and what Todoist's own quick days do. Not <see cref="SetDue"/>,
    /// which replaces the due date whole: a repeat moved that way would stop repeating, and a task
    /// due at nine would lose the nine.
    /// </remarks>
    /// <param name="id">The task</param>
    /// <param name="day">The day it's to be due</param>
    /// <returns>False when it's already due that day or isn't there, so nothing was written</returns>
    public bool Reschedule(string id, DateOnly day)
    {
        // By its name now. A popover holds what it opened with, and a sync can rename a task added
        // a moment ago while it's up.
        id = _engine.Resolve(id);

        var snapshot = _engine.Snapshot();
        if (snapshot.Items.FirstOrDefault(i => i.Id == id) is not { } item
            || (SmartViews.DueOn(item, snapshot.TimeZone) == day && !_engine.DueAwaitingTodoist().Contains(id)))
        {
            return false;
        }

        var named = Named(id);
        if (!_engine.RescheduleItem(id, day))
            return false;

        NoteDue(id, named, day);
        Publish();
        return true;
    }

    /// <summary>The days the Schedule menu's entries put a task on, by the account's own settings.</summary>
    public ScheduleDays ScheduleDays
    {
        get
        {
            var settings = _engine.DateSettings;
            return ScheduleDays.From(Today, settings.WeekendStart, settings.NextWeek);
        }
    }

    /// <summary>
    /// Sets a task's due date from whatever the user typed, clearing it when that is nothing.
    /// </summary>
    /// <remarks>
    /// A date the local grammar can read is sent as a date, so it still means the right day with no
    /// network. Anything else goes as the words themselves, for the server to read the way the web
    /// app would — which covers both a recurrence and the phrasings the bounded local grammar was
    /// never meant to cover.
    /// </remarks>
    public void SetDueFromText(string id, string text)
    {
        var reading = ReadDay(text);

        switch (reading.Kind)
        {
            case DayReadingKind.Blank:
                SetDue(id, null);
                return;

            case DayReadingKind.Day:
                SetDue(id, reading.Day, reading.Time);
                return;
        }

        var named = Named(id);

        // Together, since a repeat can take two writes and undo has to take both back at once.
        _engine.Together(() => WriteDueWords(id, text, reading));
        NoteDueWords(id, named, text);
        Publish();
    }

    /// <summary>Sends a task's due date as words for Todoist to read.</summary>
    /// <remarks>
    /// A repeat is marked as one before the server says so. Only a hint, and only worth having until
    /// it answers: without it a task set to "daily 9am" looks ordinary to the close that follows,
    /// and gets ticked off instead of advanced.
    /// </remarks>
    /// <param name="id">The task</param>
    /// <param name="text">The words</param>
    /// <param name="reading">What they were read as here, which isn't a day</param>
    /// <returns>False when the task isn't held here, so nothing was written</returns>
    private bool WriteDueWords(string id, string text, DayReading reading)
    {
        // Todoist ignores a start beside an end on a task that already has a due date, and carries
        // on from the date it had: "every day starting 10 Nov ending 20 Nov" on a task due 13 Nov
        // comes out due the 14th. So the words go without their start, and the task is then moved
        // to it, which keeps the repeat the way the Schedule menu's moves do. Only for a start the
        // words gave — a month or a year read without one gets the next time its day comes round,
        // and moving the task there would be a move nobody asked for.
        if (reading.Kind is DayReadingKind.Repeat
            && DatesInEnglish
            && RepeatWords.Read(text, Today, null, out var started) is { Until: not null } bounded
            && started
            && RepeatWords.FirstFrom(bounded, Today) is { } start
            && start != Today)
        {
            var words = RepeatWords.Write(bounded, Today, withStart: false);
            return _engine.SetItemDueString(id, words, true)
                && _engine.UpdateItem(id, new JsonObject { ["due"] = ItemFields.RepeatFrom(words, start, bounded.Time) });
        }

        return _engine.SetItemDueString(id, text, reading.Kind is DayReadingKind.Repeat);
    }

    /// <summary>
    /// Reads what's been typed into a box asking for a day, the same way capture reads one.
    /// </summary>
    /// <param name="text">What was typed</param>
    /// <returns>What it was read as</returns>
    public DayReading ReadDay(string? text) => _parser.ReadDay(text, _engine.DateSettings);

    /// <summary>
    /// A task's due date as the due-date box opens on it: the words of a repeat, or the day and
    /// time written the way the box reads them back.
    /// </summary>
    /// <remarks>
    /// Not the server's own wording for a one-off date. That's whatever was typed when it was set,
    /// and "tomorrow" read back today would be a different day from the one the task has.
    /// </remarks>
    /// <param name="id">The task</param>
    /// <returns>The words, or empty when the task has no due date or isn't there</returns>
    public string DueWritten(string id)
    {
        var snapshot = _engine.Snapshot();
        if (snapshot.Items.FirstOrDefault(i => i.Id == id) is not { } item)
            return string.Empty;

        if (item.IsRecurring && item.DueText is { Length: > 0 } words)
            return words;

        // Words set here and still waiting for the server to say which day they mean — "in three
        // weeks" typed offline — have no day yet. Opened empty, the box would hide them, and with
        // nothing shown to clear there'd be no way to take them back before they synced.
        if (SmartViews.DueOn(item, snapshot.TimeZone) is not { } day)
            return item.DueText ?? string.Empty;

        return QuickAddParser.Written(day, SmartViews.DueTimeOf(item, snapshot.TimeZone), DatesInEnglish);
    }

    /// <summary>
    /// Whether the account reads a typed date in English, which decides whether a box asking for a
    /// day suggests and writes words or figures.
    /// </summary>
    public bool DatesInEnglish => _engine.DateSettings.ReadsEnglish;

    /// <summary>
    /// Whether a capture reads a day out of what's typed, which decides whether a capture box
    /// suggests one.
    /// </summary>
    public bool CaptureReadsDays => _engine.DateSettings.CaptureReadsDays;

    /// <summary>
    /// Today in the account's own timezone, for a window with a date to offer.
    /// </summary>
    /// <remarks>
    /// The account's and not the machine's: someone working away from home would otherwise be
    /// offered a day the rest of the app doesn't agree is today. Read off the engine directly,
    /// since taking a whole snapshot to find out what day it is would parse every task in the
    /// account for one date.
    /// </remarks>
    public DateOnly Today => _engine.Today;

    /// <summary>Sets or, with a null date, clears the day a task has to be finished by.</summary>
    /// <param name="id">The task, by any name it has gone by</param>
    /// <param name="date">The day, or null to clear it</param>
    /// <returns>
    /// False when the account doesn't hold the task, with nothing changed: one a sync has deleted,
    /// or a finished one out of the history
    /// </returns>
    public bool SetDeadline(string id, DateOnly? date)
    {
        id = _engine.Resolve(id);

        // Asked of the write itself rather than beforehand: a sync can take the task away in between.
        var named = Named(id);
        if (!_engine.UpdateItem(id, DeadlineChange(date)))
            return false;

        NoteDeadline(id, named, date);
        Publish();
        return true;
    }

    /// <summary>The change to a task that sets its deadline.</summary>
    /// <param name="date">The day, or null to clear it</param>
    /// <returns>The field to write</returns>
    private static JsonObject DeadlineChange(DateOnly? date) => new() { ["deadline"] = ItemFields.Deadline(date) };

    /// <summary>Puts a deadline given to a task, or taken away, in the history.</summary>
    /// <param name="id">The task</param>
    /// <param name="named">What it's called, from before the change</param>
    /// <param name="date">The day it was given, or null when its deadline was cleared</param>
    private void NoteDeadline(string id, string named, DateOnly? date)
        => History.Note(
            date is { } day
                ? string.Format(CultureInfo.CurrentCulture, Strings.HistoryDeadlineSet, named, DisplayDates.DayMonth(day, CultureInfo.CurrentCulture))
                : string.Format(CultureInfo.CurrentCulture, Strings.HistoryDeadlineCleared, named),
            $"deadline:{id}");

    /// <summary>
    /// How long a task stays on the list after it's been ticked off.
    /// </summary>
    /// <remarks>
    /// Ticking a task off is one click, and with completed tasks hidden the row it lands on
    /// vanishes — so a slip takes work off the screen with nothing to say what went. Keeping the
    /// row for a moment, drawn finished, says what happened and leaves the box under the pointer
    /// to click again. Five seconds: Gmail's undo bar gives that, Todoist's about seven, and a row
    /// that tells you itself needs less than either.
    /// </remarks>
    private static readonly TimeSpan Lingers = TimeSpan.FromSeconds(5);

    /// <summary>A task ticked off lately: when, and the sub-tasks that went with it.</summary>
    /// <param name="At">When it was ticked off</param>
    /// <param name="Under">The sub-tasks ticked off along with it, which stay and go with it</param>
    private sealed record Ticked(DateTimeOffset At, IReadOnlyList<string> Under);

    /// <summary>What's been ticked off lately, so it can be kept on the list a while.</summary>
    /// <remarks>
    /// Changed only under <see cref="_publishing"/>. Every publish reads it there, and a background
    /// sync publishes from its own thread while a tick happens on the window's; a plain dictionary
    /// changed under a reader can throw, or hand the reader a torn view of itself.
    /// </remarks>
    private readonly Dictionary<string, Ticked> _ticked = [];

    /// <summary>When the first of them is due to go, or null when the list holds none.</summary>
    public DateTimeOffset? LingerEnds
    {
        get
        {
            lock (_publishing)
                return _ticked.Count == 0 ? null : _ticked.Values.Min(t => t.At) + Lingers;
        }
    }

    /// <summary>Whether anything ticked off is being kept on the list for the moment.</summary>
    public bool Lingering
    {
        get
        {
            lock (_publishing)
                return _ticked.Count > 0;
        }
    }

    /// <summary>
    /// Drops what has been ticked off long enough, and publishes what's left.
    /// </summary>
    /// <returns>True when something went, so the caller knows the list moved</returns>
    public bool DropTicked()
    {
        lock (_publishing)
        {
            var now = _clock.UtcNow;
            var gone = _ticked.Where(t => now - t.Value.At >= Lingers).Select(t => t.Key).ToList();

            if (gone.Count == 0)
                return false;

            foreach (var id in gone)
                _ticked.Remove(id);
        }

        // The whole outline rather than the filter over it: which tasks are in the list at all is
        // what has changed, and that is decided when the rows are built.
        Publish();
        return true;
    }

    /// <summary>
    /// The finished tasks still being shown where they were, because they were only just ticked
    /// off.
    /// </summary>
    /// <remarks>
    /// The sub-tasks that went with one are kept as long as it is. They're finished too, and
    /// going on their own would move the rows under the pointer; staying without it, they'd be
    /// sub-tasks with no parent in view, and turn up as top-level tasks.
    ///
    /// Kept in place with finished work on show as well, rather than moved straight down among
    /// it: the next task would slide up under the pointer, and a second click meant to put the
    /// first one back would tick that one off instead.
    /// </remarks>
    /// <returns>Their ids. Asked holding <see cref="_publishing"/>, as everything reading the list is</returns>
    private HashSet<string> Kept()
        => _ticked.SelectMany(t => t.Value.Under.Prepend(t.Key)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether a row goes where finished work goes, below the rest, rather than where it stood.
    /// </summary>
    /// <param name="row">The row to place</param>
    /// <param name="kept">What's being kept where it was, from <see cref="Kept"/></param>
    /// <returns>True for a finished task that isn't being kept in place</returns>
    private static bool Settled(TaskRow row, HashSet<string> kept) => row.Completed && !kept.Contains(row.Id);

    public void Complete(string id)
    {
        var named = Named(id);

        // Kept on the list for a moment, so a slip of the mouse doesn't take a task off the screen
        // with nothing said about where it went. Not a recurring one, which moves on to its next
        // date rather than being ticked off, and has nothing to keep. Both under the lock, so a
        // publish from the sync can't catch it finished and not yet kept, and drop it from the list.
        lock (_publishing)
        {
            if (_engine.CompleteItem(id) is { } under)
                _ticked[id] = new Ticked(_clock.UtcNow, under);
        }

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryCompleted, named), $"complete:{id}");
        Publish();
    }

    public void Delete(string id)
    {
        // Named first: the delete is what takes the name away.
        var named = Named(id);
        _engine.DeleteItem(id);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryDeleted, named), $"delete:{id}");
        Publish();
    }

    // ---- Several tasks at once -----------------------------------------------------------------

    /// <summary>
    /// Ticks off several tasks, as one thing for Ctrl+Z to take back.
    /// </summary>
    /// <remarks>
    /// A task picked out alongside its parent is left to the parent, which ticks it off with
    /// everything else under it. Closing it as well would queue a second close for a task the first
    /// has already finished.
    ///
    /// Not under a repeating parent, which moves on to its next date rather than being finished,
    /// and takes nothing under it along. A sub-task picked out with one is closed in its own right.
    /// </remarks>
    /// <param name="ids">The tasks, in the order the outline shows them</param>
    public void Complete(IReadOnlyList<string> ids)
    {
        var outermost = _engine.OutermostOf(ids, covers: parent => !parent.IsRecurring);
        var named = Names(_engine.Snapshot(), outermost);

        // Under the lock for the reason the single close is: a publish from the sync mustn't catch
        // them finished and not yet kept.
        lock (_publishing)
        {
            var now = _clock.UtcNow;
            foreach (var (id, under) in _engine.CompleteItems(outermost))
            {
                _ticked[id] = new Ticked(now, under);
            }
        }

        foreach (var id in outermost)
        {
            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryCompleted, named[id]), $"complete:{id}");
        }

        Publish();
    }

    /// <summary>Puts several completed tasks back among the active ones.</summary>
    /// <param name="ids">The tasks, in the order the outline shows them</param>
    public void Reopen(IReadOnlyList<string> ids)
    {
        var named = Names(_engine.Snapshot(), ids);
        _engine.ReopenItems(ids);

        lock (_publishing)
        {
            foreach (var id in ids)
            {
                _ticked.Remove(id);
            }
        }

        foreach (var id in ids)
        {
            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryReopened, named[id]), $"reopen:{id}");
        }

        Publish();
    }

    /// <summary>
    /// Deletes several tasks, as one thing for Ctrl+Z to bring back.
    /// </summary>
    /// <remarks>
    /// A task picked out alongside its parent goes with the parent, the way Todoist deletes a
    /// task's sub-tasks along with it, rather than being deleted a second time.
    /// </remarks>
    /// <param name="ids">The tasks, in the order the outline shows them</param>
    public void Delete(IReadOnlyList<string> ids)
    {
        var outermost = _engine.OutermostOf(ids);

        // Named first: the delete is what takes the names away.
        var named = Names(_engine.Snapshot(), outermost);
        _engine.DeleteItems(outermost);

        foreach (var id in outermost)
        {
            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryDeleted, named[id]), $"delete:{id}");
        }

        Publish();
    }

    /// <summary>
    /// Gives several tasks one priority, passing over any that already have it.
    /// </summary>
    /// <param name="ids">The tasks</param>
    /// <param name="priority">The priority to give them</param>
    /// <returns>False when none of them was changed, so nothing was written</returns>
    public bool SetPriority(IReadOnlyList<string> ids, Priority priority)
        => ChangeEach(
            ids,
            (item, _) => item.Priority != priority,
            id => _engine.UpdateItem(id, PriorityChange(priority)),
            (id, named) => NotePriority(id, named, priority));

    /// <summary>
    /// Moves several tasks to another day, each keeping any repeat it's on, and its own time unless
    /// they're all being given one.
    /// </summary>
    /// <remarks>
    /// A repeating task among them has this occurrence moved and goes on repeating. Replacing its
    /// due date whole, the way <see cref="SetDue"/> does for one task, would end a repeat nobody
    /// had been shown.
    ///
    /// A sub-task picked out with its parent is moved in its own right, since a date isn't
    /// something a task passes on to what's under it.
    /// </remarks>
    /// <param name="ids">The tasks</param>
    /// <param name="day">The day they're to be due</param>
    /// <param name="time">The time they're to be due, or null for each to keep its own</param>
    /// <returns>False when none of them was changed, so nothing was written</returns>
    public bool Reschedule(IReadOnlyList<string> ids, DateOnly day, TimeOnly? time = null)
    {
        // Passed over for being on the day already, one of these would go wherever its words say
        // once Todoist had read them.
        var waiting = _engine.DueAwaitingTodoist();

        return ChangeEach(
            ids,
            (item, zone) => waiting.Contains(item.Id)
                || SmartViews.DueOn(item, zone) != day
                || (time is not null && SmartViews.DueTimeOf(item, zone) != time),
            id => _engine.RescheduleItem(id, day, time),
            (id, named) => NoteDue(id, named, day));
    }

    /// <summary>
    /// Takes the due date off several tasks, which ends the repeat of any that's on one.
    /// </summary>
    /// <param name="ids">The tasks</param>
    /// <returns>False when none of them was changed, so nothing was written</returns>
    public bool ClearDue(IReadOnlyList<string> ids)
        => ChangeEach(
            ids,
            (item, _) => item.DueDate is not null || item.DueText is { Length: > 0 },
            id => _engine.UpdateItem(id, new JsonObject { ["due"] = ItemFields.Due(null, null) }),
            (id, named) => NoteDue(id, named, null));

    /// <summary>
    /// Sets several tasks' due dates from whatever was typed, clearing them when that's nothing.
    /// </summary>
    /// <remarks>
    /// A day moves them, as <see cref="Reschedule(IReadOnlyList{string}, DateOnly, TimeOnly?)"/>
    /// does, and a repeat replaces whatever schedule each was on. Words only Todoist can read are
    /// passed over for a task that repeats unless the caller says otherwise: they could be a single
    /// day, and that would end it.
    /// </remarks>
    /// <param name="ids">The tasks</param>
    /// <param name="text">What was typed</param>
    /// <param name="replaceRepeats">Whether words only Todoist can read may replace a repeat</param>
    /// <returns>False when none of them was changed, so nothing was written</returns>
    public bool SetDueFromText(IReadOnlyList<string> ids, string text, bool replaceRepeats = false)
    {
        var reading = ReadDay(text);

        return reading switch
        {
            { Kind: DayReadingKind.Blank } => ClearDue(ids),
            { Kind: DayReadingKind.Day, Day: { } day } => Reschedule(ids, day, reading.Time),
            _ => ChangeEach(
                ids,
                (item, _) => !item.IsRecurring
                    || ((replaceRepeats || reading.Kind is DayReadingKind.Repeat)
                        && !string.Equals(item.DueText, text.Trim(), StringComparison.OrdinalIgnoreCase)),
                id => WriteDueWords(id, text, reading),
                (id, named) => NoteDueWords(id, named, text)),
        };
    }

    /// <summary>How many of several tasks repeat, which clearing their due dates would end.</summary>
    /// <param name="ids">The tasks</param>
    /// <returns>The count, leaving out any the account doesn't hold and so couldn't be cleared</returns>
    public int RepeatingAmong(IReadOnlyList<string> ids)
    {
        var current = ids.Select(_engine.Resolve).ToHashSet(StringComparer.Ordinal);
        return _engine.Snapshot().Items.Count(i => i.IsRecurring && current.Contains(i.Id));
    }

    /// <summary>Sets or, with a null date, clears the day several tasks have to be finished by.</summary>
    /// <param name="ids">The tasks</param>
    /// <param name="date">The day, or null to clear it</param>
    /// <returns>False when none of them was changed, so nothing was written</returns>
    public bool SetDeadline(IReadOnlyList<string> ids, DateOnly? date)
        => ChangeEach(
            ids,
            (item, zone) => SmartViews.DeadlineOn(item, zone) != date,
            id => _engine.UpdateItem(id, DeadlineChange(date)),
            (id, named) => NoteDeadline(id, named, date));

    /// <summary>
    /// Makes the same change to each of several tasks, passing over any that don't need it.
    /// </summary>
    /// <remarks>
    /// Only the tasks the model holds. The rest are completed tasks out of the archive, which an
    /// edit is declined for, and counting them had the history say they'd been changed.
    /// </remarks>
    /// <param name="ids">The tasks</param>
    /// <param name="needs">Whether a task would be changed by it, given the account's timezone</param>
    /// <param name="write">Makes the change to one, saying whether it was taken</param>
    /// <param name="note">Puts one that was changed in the history, by its id and what it's called</param>
    /// <returns>False when none of them was changed, so nothing was written</returns>
    private bool ChangeEach(
        IReadOnlyList<string> ids,
        Func<TaskItem, TimeZoneInfo, bool> needs,
        Func<string, bool> write,
        Action<string, string> note)
    {
        var snapshot = _engine.Snapshot();
        var held = snapshot.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var changing = ids.Distinct(StringComparer.Ordinal)
            .Where(id => held.GetValueOrDefault(_engine.Resolve(id)) is { } item && needs(item, snapshot.TimeZone))
            .ToList();

        var named = Names(snapshot, changing);
        var written = new List<string>();

        // Together, so the store commits them once. Only the writes go inside: the gate is held
        // there, and the history is noted outside it.
        _engine.Together(() =>
        {
            foreach (var id in changing)
            {
                // Declined for one a sync has taken away since the snapshot.
                if (write(id)) written.Add(id);
            }
        });

        foreach (var id in written)
        {
            note(id, named[id]);
        }

        if (written.Count == 0) return false;

        Publish();
        return true;
    }

    /// <summary>
    /// Everywhere several tasks could be moved to, with the place they sit marked when they all sit
    /// in the same one.
    /// </summary>
    /// <param name="ids">The tasks about to move</param>
    /// <returns>Every project and section the sidebar shows that the account can add tasks to</returns>
    public IReadOnlyList<MoveDestination> DestinationsFor(IReadOnlyList<string> ids)
    {
        var snapshot = _engine.Snapshot();
        var held = snapshot.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);

        // The ones that will move: a sub-task picked out with its parent goes with it, so where it
        // sits doesn't count. Counted, it stopped the parent's own place being marked, and choosing
        // it moved nothing.
        var tasks = _engine.OutermostOf(ids).Select(id => held.GetValueOrDefault(_engine.Resolve(id))).ToList();

        // Marked only when it's true of all of them. Marking where the first one sits would have the
        // picker refuse a place the rest could perfectly well go to.
        var first = tasks.FirstOrDefault();
        var together = first is not null
                       && tasks.All(t => t is { ParentId: null }
                                         && t.SectionId == first.SectionId
                                         && (t.ProjectId ?? snapshot.InboxProjectId) == (first.ProjectId ?? snapshot.InboxProjectId));

        return OpenTo(MoveDestinations.From(Sidebar, together ? first : null, snapshot.InboxProjectId));
    }

    /// <summary>
    /// Moves several tasks to the top level of a project or a section, each taking its sub-tasks
    /// with it.
    /// </summary>
    /// <remarks>
    /// A task picked out alongside its parent stays with the parent. Moving it on its own would
    /// take it out from under the task it was filed beneath, which nobody picking out a branch to
    /// move has asked for.
    /// </remarks>
    /// <param name="ids">The tasks, in the order the outline shows them</param>
    /// <param name="destination">Where to, from <see cref="DestinationsFor(IReadOnlyList{string})"/></param>
    /// <returns>How many were moved, which leaves out any already there, or gone</returns>
    public int MoveTo(IReadOnlyList<string> ids, MoveDestination destination)
    {
        var outermost = _engine.OutermostOf(ids);
        var named = Names(_engine.Snapshot(), outermost);
        var moved = new List<string>();

        // Together, for the reason a priority given to several is.
        _engine.Together(() =>
        {
            foreach (var id in outermost)
            {
                if (Send(id, destination)) moved.Add(id);
            }
        });

        foreach (var id in moved)
        {
            NoteMoved(id, named[id], destination);
        }

        if (moved.Count > 0) Publish();

        return moved.Count;
    }

    /// <summary>
    /// What can be done to several tasks at once, so a menu can grey out the rest.
    /// </summary>
    /// <remarks>
    /// Only a move to somewhere else is asked about: the rest of what <see cref="TaskAbilities"/>
    /// holds is about one task's place among its neighbours, and a batch doesn't have one. A move is
    /// offered when every one of them can go, since one that can't is a completed task out of the
    /// archive and would be left behind without a word.
    /// </remarks>
    /// <param name="ids">The tasks</param>
    /// <returns>What they can be made to do together</returns>
    public TaskAbilities AbilitiesForAll(IReadOnlyList<string> ids) => ids.Count switch
    {
        0 => TaskAbilities.None,
        1 => AbilitiesFor(ids[0]),
        _ => new TaskAbilities(CanMoveTo: ids.All(_engine.Holds), Allowed: _engine.ActionsOnTasks(ids)),
    };

    /// <summary>
    /// Why a command can't be run on some tasks, where it's a project they're in that won't have it.
    /// </summary>
    /// <remarks>
    /// For a keystroke, which reaches a command without a menu having opened to grey it. Asked before
    /// anything's opened to ask the user for more, so they aren't refused after they've answered.
    /// </remarks>
    /// <param name="command">The command</param>
    /// <param name="ids">The tasks it'd run on</param>
    /// <returns>The reason, or null when every project they're in allows it</returns>
    public string? RefusalFor(AppCommand command, params IReadOnlyList<string> ids)
        => Commands.Needs(command) is var needed and not ProjectActions.None ? _engine.RefusalForTasks(ids, needed) : null;

    /// <summary>
    /// Why a command can't be run on a sidebar row, where it's the project that won't have it.
    /// </summary>
    /// <param name="command">The command</param>
    /// <param name="node">The row it'd run on</param>
    /// <returns>The reason, or null when the project allows it, or the row isn't in one</returns>
    public string? RefusalFor(AppCommand command, SidebarNode node) => (Commands.Needs(command, node.Kind), node.Kind) switch
    {
        (ProjectActions.None, _) => null,
        (var needed, SidebarKind.Project) => _engine.RefusalInProject(node.Id, needed),
        (var needed, SidebarKind.Section) => _engine.RefusalInSection(node.Id, needed),
        _ => null,
    };

    /// <summary>What to call each of several tasks in the history.</summary>
    /// <remarks>
    /// Read from a snapshot the caller already has. Each one projects every task in the account,
    /// and taking one per question made a batch pay for three or four.
    /// </remarks>
    /// <param name="snapshot">The model as it stands</param>
    /// <param name="ids">The tasks, by whatever names the outline holds them under</param>
    /// <returns>Each one's name, the way <see cref="Named"/> gives it</returns>
    private Dictionary<string, string> Names(ModelSnapshot snapshot, IReadOnlyList<string> ids)
    {
        // The model's own copy first, then what's been fetched from the archive.
        var held = snapshot.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        foreach (var done in snapshot.CompletedItems)
        {
            held.TryAdd(done.Id, done);
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var id in ids)
        {
            names[id] = NameOf(held.GetValueOrDefault(_engine.Resolve(id)));
        }

        return names;
    }

    /// <summary>Takes back the last thing done.</summary>
    /// <returns>False when nothing was taken back</returns>
    public bool Undo() => Undo(out _);

    /// <summary>
    /// Takes back the last thing done, saying why if a project won't have some of it taken back.
    /// </summary>
    /// <param name="refusal">Why some or all of it was left as it is, or null when nothing was refused</param>
    /// <returns>False when nothing was taken back</returns>
    public bool Undo(out string? refusal)
    {
        var undone = _engine.Undo(out refusal);

        if (undone)
        {
            // What the undo reopened has nothing left to wait for. Anything else ticked off lately
            // is still finished, and still owed its moment — clearing the lot made a task ticked
            // off a second before vanish because something else was taken back.
            var open = _engine.Snapshot().Items.Where(i => !i.Completed).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

            lock (_publishing)
            {
                foreach (var reopened in _ticked.Keys.Where(open.Contains).ToList())
                    _ticked.Remove(reopened);
            }

            // Its own line rather than rubbing out the one before it. Taking something back is a
            // thing that was done, and a list that quietly forgot it would be the less true account.
            History.Note(Strings.HistoryUndo, $"undo:{Guid.NewGuid():N}");
            Publish();
        }

        return undone;
    }

    /// <summary>Does again what the last <see cref="Undo()"/> took back.</summary>
    /// <returns>False when nothing was done again</returns>
    public bool Redo() => Redo(out _);

    /// <summary>
    /// Does again what the last <see cref="Undo()"/> took back, saying why if a project won't have
    /// some of it done again.
    /// </summary>
    /// <param name="refusal">Why some or all of it wasn't done again, or null when nothing was refused</param>
    /// <returns>False when nothing was done again</returns>
    /// <remarks>
    /// What it ticks off again is kept on the list for a moment, the way a tick-off is, so the
    /// redo can be seen to have done something before the rows go.
    /// </remarks>
    public bool Redo(out string? refusal)
    {
        bool redone;

        // Under the lock for the reason a tick-off is: a publish from the sync mustn't catch a task
        // finished and not yet kept, and drop it from the list.
        lock (_publishing)
        {
            redone = _engine.Redo(out var ticked, out refusal);

            var now = _clock.UtcNow;
            foreach (var (id, under) in ticked)
                _ticked[id] = new Ticked(now, under);
        }

        if (redone)
        {
            // A line of its own, as an undo has: the change happened twice, and the list says so.
            History.Note(Strings.HistoryRedo, $"redo:{Guid.NewGuid():N}");
            Publish();
        }

        return redone;
    }

    /// <summary>
    /// What can be done to a task from where it sits, so a menu can grey out the rest.
    /// </summary>
    /// <remarks>
    /// Asked of the engine, which owns the sibling ordering these answers come from, and asked only
    /// when a menu opens rather than on every publish — four questions per open costs nothing, and
    /// four more fields on every row of a five-thousand-row outline would.
    /// </remarks>
    /// <param name="id">The task in question, or null when there is none</param>
    public TaskAbilities AbilitiesFor(string? id)
        => id is null
            ? TaskAbilities.None
            : new TaskAbilities(
                _engine.CanIndentItem(id, OneSectionAtATime),
                _engine.CanOutdentItem(id),
                _engine.CanMoveItem(id, -1, OneSectionAtATime),
                _engine.CanMoveItem(id, 1, OneSectionAtATime),
                _engine.Holds(id),
                TodoistLinkFor(id) is not null,
                _engine.CanNestUnder(id),
                _engine.ActionsOnTasks([id]));

    /// <summary>
    /// Where a task's page is in the Todoist web app.
    /// </summary>
    /// <remarks>
    /// Worked out again when it's followed rather than kept from when the menu opened, since a sync
    /// can land in between and give a task added here the server's id.
    /// </remarks>
    /// <param name="id">The task, by whatever name the outline holds it under</param>
    /// <returns>The link, or null when Todoist hasn't got the task yet</returns>
    public string? TodoistLinkFor(string? id)
        => id is not null && _engine.ServerIdOf(id) is { } serverId
            ? Links.TodoistTask(serverId)
            : null;

    /// <summary>
    /// The name of the project a task can be shown in, for the menu entry that goes there.
    /// </summary>
    /// <remarks>
    /// Read from the snapshot the rows came from rather than a new one. The Mac asks again for every
    /// item in the menu, and a new snapshot projects every task in the account.
    /// </remarks>
    /// <param name="id">The task, or null when there is none</param>
    /// <returns>
    /// The project's name, or null when the open view is already one project, or the task's project
    /// isn't one the sidebar shows
    /// </returns>
    public string? ProjectToShow(string? id)
    {
        if (id is null) return null;

        lock (_publishing)
        {
            if (_projectedFrom is not { } snapshot || ShowingOneProject) return null;

            return TaskIn(snapshot, id) is { } task ? HomeOf(snapshot, task)?.Name : null;
        }
    }

    /// <summary>
    /// Whether the tasks on screen are all one project's, so there's nowhere to show one in its own.
    /// </summary>
    /// <remarks>
    /// Not during a search, which answers from the whole account whatever view it was typed over.
    /// </remarks>
    public bool ShowingOneProject
    {
        get
        {
            lock (_publishing)
                return InOneProject && !Searching;
        }
    }

    /// <summary>
    /// Opens the project a task is in, with the task on screen to be selected.
    /// </summary>
    /// <remarks>
    /// Any task it's nested under is unfolded, or it would have no row in the project to select. Not
    /// where the project is grouped by a column, which lays it out flat and hides nothing: the folds
    /// there are kept for when the grouping goes.
    /// </remarks>
    /// <param name="id">The task, by whatever name the outline holds it under</param>
    /// <returns>False when the task or its project has gone, which leaves the view where it was</returns>
    public bool ShowInProject(string id)
    {
        var snapshot = _engine.Snapshot();

        if (TaskIn(snapshot, id) is not { } task || HomeOf(snapshot, task) is not { } home) return false;

        bool flat;
        lock (_publishing)
            flat = _groupBy.ContainsKey(home.View.Key);

        if (!flat) Unfold(Above(snapshot, task.Id));

        Open(home.View, home.View.Key);
        return true;
    }

    /// <summary>
    /// A task in a snapshot, by the name it was asked for under or the one it goes by now.
    /// </summary>
    /// <remarks>
    /// A sync can rename a task made here after the snapshot was taken, and the snapshot still has it
    /// under the old name. Looked up only by the name it has now, a task that's on screen would seem
    /// to have gone.
    /// </remarks>
    /// <param name="snapshot">The account as it stood</param>
    /// <param name="id">The task, by whatever name the outline holds it under</param>
    /// <returns>The task, finished or not, or null when it's under neither name</returns>
    private TaskItem? TaskIn(ModelSnapshot snapshot, string id)
    {
        return Named(id) ?? (_engine.Resolve(id) is var now && now != id ? Named(now) : null);

        TaskItem? Named(string name)
            => snapshot.Items.FirstOrDefault(i => i.Id == name) ?? snapshot.CompletedItems.FirstOrDefault(i => i.Id == name);
    }

    /// <summary>Every task one is nested under, from its parent up.</summary>
    /// <param name="snapshot">The account as it stands</param>
    /// <param name="id">The task, by its name in the snapshot</param>
    /// <returns>Their ids, or none for a task at the top level</returns>
    private static string[] Above(ModelSnapshot snapshot, string id)
    {
        var parents = snapshot.Items
            .DistinctBy(i => i.Id)
            .ToDictionary(i => i.Id, i => i.ParentId, StringComparer.Ordinal);

        var above = new List<string>();

        // A parent cycle in the data would otherwise go round for good.
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };

        for (var parent = parents.GetValueOrDefault(id); parent is not null && seen.Add(parent); parent = parents.GetValueOrDefault(parent))
        {
            above.Add(parent);
        }

        return [.. above];
    }

    /// <summary>
    /// Forgets that tasks were folded, ahead of a publish that has to show what's under them.
    /// </summary>
    /// <remarks>
    /// Compared by the names they were given and the ones they have now. A task made here and folded
    /// is held under our own id until the publish after the sync that renames it, so between the two
    /// its new name finds nothing to remove, and the publish would fold it again. Both names, since
    /// the sync can rename it between one side being looked up and the other.
    /// </remarks>
    /// <param name="ids">The tasks to unfold</param>
    private void Unfold(params string[] ids)
    {
        var named = ids.Concat(ids.Select(_engine.Resolve)).ToHashSet(StringComparer.Ordinal);

        lock (_publishing)
            _collapsed.RemoveWhere(id => named.Contains(id) || named.Contains(_engine.Resolve(id)));
    }

    /// <summary>
    /// The view that shows the whole of a task's project, and what it's called.
    /// </summary>
    /// <remarks>
    /// For an Inbox task that's the Inbox at the top of the sidebar rather than the project of the
    /// same name further down, since it also has the tasks with no project at all.
    /// </remarks>
    /// <param name="snapshot">The account as it stands</param>
    /// <param name="task">The task, from the same snapshot</param>
    /// <returns>The view and its name, or null when its project isn't shown</returns>
    private static (ViewSelection View, string Name)? HomeOf(ModelSnapshot snapshot, TaskItem task)
    {
        if (SmartViews.IsInbox(task, snapshot.InboxProjectId))
        {
            return (ViewSelection.Of(SmartView.Inbox), ViewPath.Named(SmartView.Inbox));
        }

        return snapshot.Projects.FirstOrDefault(p => p.Id == task.ProjectId && !p.IsArchived) is { } project
            ? (ViewSelection.OfProject(project.Id), project.Name)
            : null;
    }

    /// <summary>Whether the open view is one project, or one section of one. The Inbox counts.</summary>
    private bool InOneProject
        => Selection.ProjectId is not null || Selection.SectionId is not null || Selection.View == SmartView.Inbox;

    /// <summary>Moves a task one place up or down among its siblings.</summary>
    /// <returns>False when it was already at that end, so the caller can skip a needless sync.</returns>
    public bool Move(string id, int offset)
    {
        var named = Named(id);
        var moved = _engine.MoveItem(id, offset, OneSectionAtATime);

        if (moved)
        {
            // One line for a run of nudges: moving a row three places is three presses and one act.
            History.Note(string.Format(CultureInfo.CurrentCulture, offset < 0 ? Strings.HistoryMovedUp : Strings.HistoryMovedDown, named), $"move:{id}");
            Publish();
        }

        return moved;
    }

    /// <summary>Makes a task a child of the one above it.</summary>
    /// <remarks>
    /// A task indented under one that's folded unfolds it, the way adding a sub-task does. Left
    /// folded, the task would vanish as it landed, and the selection with it.
    /// </remarks>
    public bool Indent(string id)
    {
        var named = Named(id);
        var indented = _engine.IndentItem(id, OneSectionAtATime);

        if (indented)
        {
            var moved = _engine.Resolve(id);
            if (_engine.Snapshot().Items.FirstOrDefault(i => i.Id == moved)?.ParentId is { } parent)
            {
                Unfold(parent);
            }

            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryIndented, named), $"nest:{id}");
            Publish();
        }

        return indented;
    }

    /// <summary>
    /// Whether an indent was refused for how deep it would go rather than for want of a task above
    /// it, so the refusal can say which.
    /// </summary>
    /// <param name="id">The task that wouldn't indent</param>
    /// <returns>True when there was somewhere to go and it was too deep to go there</returns>
    public bool IndentTooDeep(string id) => _engine.IndentTooDeep(id, OneSectionAtATime);

    /// <summary>
    /// Whether the outline shows a section at a time: grouped under its headings, or one section
    /// open on its own.
    /// </summary>
    /// <remarks>
    /// Moving and indenting a task go by the project's order, which runs through every section, so
    /// the task above one in that order can be in another section. Shown a section at a time, that
    /// task isn't beside it on screen, and a nudge past it would look like nothing happened, or an
    /// indent under it would carry the task off into the other section.
    /// </remarks>
    private bool OneSectionAtATime => GroupingBySection || Selection.SectionId is not null;

    /// <summary>Promotes a sub-task alongside its parent.</summary>
    public bool Outdent(string id)
    {
        var named = Named(id);
        var outdented = _engine.OutdentItem(id);

        if (outdented)
        {
            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryOutdented, named), $"nest:{id}");
            Publish();
        }

        return outdented;
    }

    /// <summary>
    /// Everywhere a task could be moved to, in the order the sidebar lists them, with the place it
    /// already sits marked.
    /// </summary>
    /// <param name="id">The task about to move</param>
    /// <returns>Every project and section the sidebar shows that the account can add tasks to</returns>
    public IReadOnlyList<MoveDestination> DestinationsFor(string id)
    {
        var snapshot = _engine.Snapshot();
        return OpenTo(MoveDestinations.From(Sidebar, snapshot.Items.FirstOrDefault(i => i.Id == id), snapshot.InboxProjectId));
    }

    /// <summary>
    /// The destinations a task can be put in, leaving out projects the account can't add tasks to.
    /// </summary>
    /// <remarks>Where the task already is stays, whatever it allows, since the picker marks it.</remarks>
    /// <param name="destinations">Everywhere the sidebar shows</param>
    /// <returns>The ones to offer, in the same order</returns>
    private List<MoveDestination> OpenTo(IReadOnlyList<MoveDestination> destinations)
        => [.. destinations.Where(d => d.Here || AllowedIn(d.Kind, d.Id).HasFlag(ProjectActions.EditTasks))];

    /// <summary>What the account may do in a project, or in the project a section belongs to.</summary>
    /// <param name="kind">Which of the two it is; anything else belongs to no project</param>
    /// <param name="id">The project or section</param>
    /// <returns>Everything it may do</returns>
    private ProjectActions AllowedIn(SidebarKind kind, string id) => kind switch
    {
        SidebarKind.Project => _engine.ActionsInProject(id),
        SidebarKind.Section => _engine.ActionsInSection(id),
        _ => ProjectActions.All,
    };

    /// <summary>
    /// Moves a task to the top level of a project or a section, taking its sub-tasks with it.
    /// </summary>
    /// <remarks>
    /// A project or section deleted by a sync while the picker was open is turned away by the engine,
    /// which asks under the same lock as the move rather than leaving a gap between the two.
    /// </remarks>
    /// <param name="id">The task to move</param>
    /// <param name="destination">Where to, from <see cref="DestinationsFor"/></param>
    /// <returns>False when it was already there, or the task or the destination has gone</returns>
    public bool MoveTo(string id, MoveDestination destination)
    {
        var named = Named(id);

        if (!Send(id, destination)) return false;

        NoteMoved(id, named, destination);
        Publish();
        return true;
    }

    /// <summary>Sends one task to the top level of a project or a section.</summary>
    /// <param name="id">The task</param>
    /// <param name="destination">Where to</param>
    /// <returns>False when it was already there, or the task or the destination has gone</returns>
    private bool Send(string id, MoveDestination destination) => destination.Kind switch
    {
        SidebarKind.Project => _engine.MoveItemToProject(id, destination.Id),
        SidebarKind.Section => _engine.MoveItemToSection(id, destination.Id),
        _ => false,
    };

    /// <summary>
    /// Puts a task sent somewhere else in the history.
    /// </summary>
    /// <remarks>
    /// Its own run rather than the nudges' one. Moving a row up and then sending it to another
    /// project are two things done, and folding them would leave only the second.
    /// </remarks>
    /// <param name="id">The task</param>
    /// <param name="named">What it's called, from before the move</param>
    /// <param name="destination">Where it went</param>
    private void NoteMoved(string id, string named, MoveDestination destination)
        => History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryMovedTo, named, destination.Path), $"move:to:{id}");

    /// <summary>
    /// Whether tasks can be dragged about the outline as it's shown now.
    /// </summary>
    /// <remarks>
    /// Only where a row's place on screen is its place in the account: one project, or one section
    /// of one, in the account's own order. Sorted or grouped by a column, or searched, the row above
    /// a task isn't the one before it. A view across projects — Today, a label, a filter — sets tasks from
    /// different projects side by side, so a drop between two of them would quietly move a task to
    /// another project when all anyone meant was to shuffle their day. Nowhere while the token's been
    /// turned away, or in a project whose tasks the account can't change, since the drop would only
    /// be refused.
    /// </remarks>
    public bool CanDrag
        => !ReconnectNeeded
           && Sort.IsDefault
           && !Searching
           && GroupedBy == TaskColumn.None
           && InOneProject
           && _engine.ActionsInProject(Selection.ProjectId ?? SectionProjectId(Selection)).HasFlag(ProjectActions.EditTasks);

    /// <summary>Whether a task can be put down where a drag is pointing, so the pointer can say so.</summary>
    /// <remarks>
    /// The task goes by the name it has now. One added a moment ago can be renamed by a sync while
    /// it's being dragged, and the rows are then under its new name, so the old one would find no
    /// row to compare and every drop beside it would look like a move.
    /// </remarks>
    /// <param name="id">The task being dragged, by whatever name the drag began with</param>
    /// <param name="target">Where it'd go, from <see cref="OutlineDrop"/></param>
    /// <returns>True when dropping it there would move it</returns>
    public bool CanDrop(string id, DropTarget target)
    {
        id = _engine.Resolve(id);

        if (!CanDrag || !OutlineDrop.Moves(Rows, id, target)) return false;

        if (SectionHeadedBy(target) is { } section) return IntoSection(id, section, act: false);

        return target.Zone == DropZone.Onto
            ? _engine.CanNestItem(id, target.Id)
            : _engine.CanPlaceItem(id, target.Id, after: target.Zone == DropZone.After, bySection: GroupingBySection);
    }

    /// <summary>
    /// Puts a dragged task down beside another, or under it.
    /// </summary>
    /// <remarks>
    /// A task put under another that's folded unfolds it, the way adding a sub-task does. Left
    /// folded, the task would vanish as it landed, which looks like the drop lost it.
    /// </remarks>
    /// <param name="id">The task being dragged</param>
    /// <param name="target">Where it's been let go, from <see cref="OutlineDrop"/></param>
    /// <returns>False when it changed nothing, or the task or the one it was dropped by has gone</returns>
    public bool Drop(string id, DropTarget target)
    {
        // By its name now, as the question asked on the way over does.
        id = _engine.Resolve(id);

        if (!CanDrag || !OutlineDrop.Moves(Rows, id, target))
            return false;

        var named = Named(id);

        if (SectionHeadedBy(target) is { } section)
        {
            if (!IntoSection(id, section, act: true)) return false;

            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryMoved, named), $"drop:{Guid.NewGuid():N}");
            Publish();
            return true;
        }

        var onto = target.Zone == DropZone.Onto;
        var dropped = onto
            ? _engine.NestItem(id, target.Id)
            : _engine.PlaceItem(id, target.Id, after: target.Zone == DropZone.After, bySection: GroupingBySection);

        if (!dropped)
            return false;

        if (onto) Unfold(target.Id);

        // A line of its own each time. Nudges by key run together because three presses are one
        // move, but each drop is a whole move made with one gesture.
        History.Note(onto ? string.Format(CultureInfo.CurrentCulture, Strings.HistoryMovedUnder, named, Named(target.Id)) : string.Format(CultureInfo.CurrentCulture, Strings.HistoryMoved, named), $"drop:{Guid.NewGuid():N}");
        Publish();
        return true;
    }

    /// <summary>The section whose heading a drop is over, or null when it's over a task.</summary>
    /// <param name="target">The drop, from <see cref="OutlineDrop"/></param>
    /// <returns>The section's id</returns>
    private string? SectionHeadedBy(DropTarget target)
        => target.Row >= 0 && target.Row < Rows.Count && Rows[target.Row] is { IsHeading: true } heading && heading.Id == target.Id
            ? heading.SectionId
            : null;

    /// <summary>
    /// Puts a task first in a section, which is what a drop on the section's heading asks for.
    /// </summary>
    /// <remarks>
    /// Before the first task shown under the heading, when there is one, so it lands right under
    /// where it was let go. An empty section has nothing to go before, so the task is just moved in.
    /// </remarks>
    /// <param name="id">The task being put down</param>
    /// <param name="section">The section whose heading it's on</param>
    /// <param name="act">Whether to make the move, or only say whether it could be made</param>
    /// <returns>False when it's already first there, or the engine won't take it</returns>
    private bool IntoSection(string id, string section, bool act)
    {
        var at = Rows.ToList().FindIndex(r => r.IsHeading && r.SectionId == section);
        var first = at < 0 || at + 1 >= Rows.Count || Rows[at + 1] is not { IsHeading: false, Completed: false, Depth: 0 } next
            ? null
            : next.Id;

        if (first is null)
        {
            return act ? _engine.MoveItemToSection(id, section) : _engine.CanMoveItemToSection(id, section);
        }

        if (first == id) return false;

        return act
            ? _engine.PlaceItem(id, first, after: false, bySection: true)
            : _engine.CanPlaceItem(id, first, after: false, bySection: true);
    }

    // ---- Reminder intents ----------------------------------------------------------------------

    /// <summary>
    /// Whether the account's plan allows reminders. False until the first sync has said otherwise,
    /// so the UI offers nothing it would then have to take back.
    /// </summary>
    public bool RemindersAvailable { get; private set; }

    /// <summary>The plan the account is on, or empty until a sync has said. Not the upgrade target.</summary>
    public string PlanName { get; private set; } = string.Empty;

    /// <summary>Whether the account still holds this task, whatever the current view happens to show.</summary>
    /// <remarks>
    /// A completed task fetched out of the archive answers false: those are held apart from the
    /// live model, and an edit to one would be declined rather than queued. Asked of the model
    /// directly rather than of a snapshot, which projects every task in the account to answer a
    /// question about one — and this is asked each time the selection moves.
    /// </remarks>
    public bool HasTask(string? id) => id is not null && _engine.Holds(id);

    /// <summary>
    /// What a task is called now, given what it was called when the caller took hold of it.
    /// </summary>
    /// <remarks>
    /// A task created here carries a name of our own until a sync fetches the server's, and every
    /// view holding the old one has to be able to tell that rename from a deletion. Answers with
    /// what it was given when nothing has renamed it, so a caller can compare without asking first.
    /// </remarks>
    /// <param name="id">An id a view is holding</param>
    /// <returns>The id that task goes by now</returns>
    public string CurrentIdOf(string id) => _engine.Resolve(id);

    /// <summary>
    /// The reminders on a task: the ones tied to its due date first, longest warning to shortest,
    /// then the ones set for a moment of their own.
    /// </summary>
    public IReadOnlyList<Reminder> RemindersFor(string itemId)
        => _engine.Snapshot().Reminders
            .Where(r => r.ItemId == itemId)
            .OrderBy(r => r.Kind)
            .ThenByDescending(r => r.MinuteOffset)
            .ToList();

    /// <summary>
    /// The reminders on a task as the reminders dialog lists them, in the same order as
    /// <see cref="RemindersFor"/>.
    /// </summary>
    /// <param name="itemId">The task</param>
    /// <returns>A row for each reminder, showing a moment in the account's timezone</returns>
    public IReadOnlyList<ReminderRow> ReminderRowsFor(string itemId)
    {
        var zone = _engine.Snapshot().TimeZone;
        return [.. RemindersFor(itemId).Select(r => new ReminderRow(r, zone))];
    }

    /// <summary>
    /// Whether a reminder can be set a number of minutes before a task is due, which needs a due
    /// date with a time: Todoist has nothing to count back from otherwise.
    /// </summary>
    /// <param name="itemId">The task, by any name it has gone by</param>
    /// <returns>True when it has a due time</returns>
    public bool TakesRelativeReminder(string itemId)
    {
        itemId = _engine.Resolve(itemId);

        var snapshot = _engine.Snapshot();
        return snapshot.Items.FirstOrDefault(i => i.Id == itemId) is { } item
            && SmartViews.DueTimeOf(item, snapshot.TimeZone) is not null;
    }

    /// <summary>Adds a reminder a number of minutes before the task is due.</summary>
    /// <returns>False when the plan won't take it, so the caller can say why rather than failing later.</returns>
    public bool AddRelativeReminder(string itemId, int minutesBefore)
    {
        if (!CanAddReminder())
            return false;

        var added = _engine.AddRelativeReminder(itemId, minutesBefore) is not null;

        if (added)
        {
            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryReminderAdded, Named(itemId)), $"reminder:add:{itemId}");
            Publish();
        }

        return added;
    }

    /// <summary>Adds a reminder for a fixed moment, whatever the task's own due date is.</summary>
    public bool AddAbsoluteReminder(string itemId, DateOnly date, TimeOnly time)
    {
        if (!CanAddReminder())
            return false;

        var added = _engine.AddAbsoluteReminder(itemId, date, time) is not null;

        if (added)
        {
            History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryReminderAdded, Named(itemId)), $"reminder:add:{itemId}");
            Publish();
        }

        return added;
    }

    /// <summary>
    /// Whether another time-based reminder would be accepted. The plan caps how many the account
    /// may hold, and a save the server refuses is the one thing this UI is meant never to offer.
    /// </summary>
    private bool CanAddReminder()
    {
        var snapshot = _engine.Snapshot();
        if (!snapshot.RemindersAvailable)
            return false;

        var cap = snapshot.PlanLimits?.MaxTimeReminders ?? 0;
        if (cap <= 0)
            return true; // no cap reported, so nothing to check it against

        return snapshot.Reminders.Count(r => r.Kind is not ReminderKind.Location) < cap;
    }

    public void DeleteReminder(string id)
    {
        // One a sync has taken away meanwhile: there was nothing to remove, so nothing to note.
        if (!_engine.DeleteReminder(id))
            return;

        History.Note(Strings.HistoryReminderRemoved, $"reminder:delete:{id}");
        Publish();
    }

    // ---- Label intents -------------------------------------------------------------------------

    /// <summary>
    /// Every label of this name. Nothing stops an account holding two — offline creates racing, or
    /// a rename onto an existing name — and to a task they are indistinguishable, since a task
    /// names its labels rather than pointing at them. So the sidebar shows one row and operations
    /// on it apply to all of them; acting on whichever happened to be enumerated first would leave
    /// the other behind, still carrying the name.
    /// </summary>
    private List<Label> LabelsNamed(string name)
        => Labels.Where(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Replaces the labels on a task with the given set.</summary>
    public void SetLabels(string id, IReadOnlyList<string> labels)
    {
        _engine.SetItemLabels(id, labels);
        Publish();
    }

    /// <summary>Adds a label to the account if it isn't there already.</summary>
    /// <returns>The label's name, or <c>null</c> when the name was blank and nothing was added.</returns>
    public string? AddLabel(string name)
    {
        // A nameless label is one the server will reject, and a rejected command retries to its
        // ceiling and then sits in the outbox as a failure the user can do nothing about.
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return null;

        var existing = _engine.Snapshot().Labels
            .FirstOrDefault(l => string.Equals(l.Name, trimmed, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
            return existing.Name;

        _engine.AddLabel(trimmed);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryLabelAdded, trimmed), $"label:add:{trimmed}");
        Publish();
        return trimmed;
    }

    /// <summary>Renames every label of <paramref name="name"/>, and follows it if it is in view.</summary>
    public void RenameLabel(string name, string newName)
    {
        var labels = LabelsNamed(name);
        if (labels.Count == 0)
            return;

        foreach (var label in labels)
            _engine.RenameLabel(label.Id, newName);

        // A label view is held by name, so a rename moves it. Without this the selection names a
        // label the account no longer has: nothing highlighted, and an outline that empties itself
        // the moment the server carries the rename across to the tasks.
        lock (_publishing)
        {
            if (string.Equals(Selection.LabelName, name, StringComparison.OrdinalIgnoreCase))
                Selection = ViewSelection.OfLabel(newName);
        }

        Publish();
    }

    /// <summary>Favourites or unfavourites every label of this name, so the sidebar row is coherent.</summary>
    public void ToggleLabelFavorite(string name)
    {
        var labels = LabelsNamed(name);
        if (labels.Count == 0)
            return;

        // The row shows a star when any of them is favourited, so that is what it toggles off.
        var favourite = !labels.Any(l => l.IsFavorite);
        foreach (var label in labels)
            _engine.SetLabelFavorite(label.Id, favourite);

        Publish();
    }

    public void DeleteLabel(string name)
    {
        var labels = LabelsNamed(name);
        if (labels.Count == 0)
            return;

        foreach (var label in labels)
            _engine.DeleteLabel(label.Id);

        // Don't leave the outline showing a label that no longer exists.
        lock (_publishing)
        {
            if (string.Equals(Selection.LabelName, name, StringComparison.OrdinalIgnoreCase))
                Selection = ViewSelection.Default;
        }

        Publish();
    }

    // ---- Structure intents ---------------------------------------------------------------------

    public void AddProject(string name)
    {
        _engine.AddProject(name);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryProjectAdded, name), $"project:add:{name}");
        Publish();
    }

    public void RenameProject(string id, string name)
    {
        _engine.RenameProject(id, name);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryProjectRenamed, name), $"project:rename:{id}");
        Publish();
    }

    /// <summary>Renames a team's folder.</summary>
    /// <param name="id">The folder</param>
    /// <param name="name">Its new name</param>
    public void RenameFolder(string id, string name)
    {
        _engine.RenameFolder(id, name);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistoryFolderRenamed, name), $"folder:rename:{id}");
        Publish();
    }

    public void ToggleProjectFavorite(string id)
    {
        var current = _engine.Snapshot().Projects.FirstOrDefault(p => p.Id == id);
        if (current is null)
            return;

        _engine.SetProjectFavorite(id, !current.IsFavorite);
        Publish();
    }

    public void DeleteProject(string id)
    {
        // Captured first: the delete cascades to descendants, so afterwards there's no way to tell
        // whether the selected section or project belonged to what just went.
        var doomed = DescendantProjects(id);
        var doomedSections = _engine.Snapshot().Sections
            .Where(s => s.ProjectId is { } p && doomed.Contains(p))
            .Select(s => s.Id)
            .ToHashSet();

        var named = _engine.Snapshot().Projects.FirstOrDefault(p => p.Id == id)?.Name;
        _engine.DeleteProject(id);

        History.Note(named is null ? Strings.HistoryProjectDeletedUnnamed : string.Format(CultureInfo.CurrentCulture, Strings.HistoryProjectDeleted, named), $"project:delete:{id}");

        // Don't leave the outline pointed at something that no longer exists.
        lock (_publishing)
        {
            if ((Selection.ProjectId is { } selected && doomed.Contains(selected))
                || (Selection.SectionId is { } section && doomedSections.Contains(section)))
            {
                Selection = ViewSelection.Default;
            }
        }

        Publish();
    }

    private HashSet<string> DescendantProjects(string id)
        => ProjectTree.WithDescendants(_engine.Snapshot().Projects, [id]);

    public void AddSection(string name, string projectId)
    {
        _engine.AddSection(name, projectId);

        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistorySectionAdded, name), $"section:add:{projectId}:{name}");
        Publish();
    }

    public void RenameSection(string id, string name)
    {
        _engine.RenameSection(id, name);
        History.Note(string.Format(CultureInfo.CurrentCulture, Strings.HistorySectionRenamed, name), $"section:rename:{id}");
        Publish();
    }

    /// <summary>
    /// Moves a project or a section one place up or down among the rows it sits with.
    /// </summary>
    /// <remarks>
    /// A favourited project is two rows in the sidebar and one project underneath, so a move made
    /// from either row moves the same thing. What it looks like from the Favourites copy is the
    /// list under Projects reordering, which is the truthful answer: the star is a second place to
    /// find it, not a second place for it to live.
    /// </remarks>
    /// <param name="node">The sidebar row to move</param>
    /// <param name="offset">How far, and which way — negative is up the list</param>
    /// <returns>False when it was already at that end, so the caller can skip a needless sync</returns>
    public bool MoveSelection(SidebarNode node, int offset)
    {
        var moved = node.Kind switch
        {
            SidebarKind.Project => _engine.MoveProject(node.Id, offset),
            SidebarKind.Section => _engine.MoveSection(node.Id, offset),
            _ => false,
        };

        if (!moved)
            return false;

        var kind = node.Kind == SidebarKind.Section ? "section" : "project";
        var wording = node.Kind == SidebarKind.Section
            ? (offset < 0 ? Strings.HistorySectionMovedUp : Strings.HistorySectionMovedDown)
            : (offset < 0 ? Strings.HistoryProjectMovedUp : Strings.HistoryProjectMovedDown);

        // One line for a run of nudges, the same as moving a task: shifting a project three places
        // is three presses and one act.
        History.Note(string.Format(CultureInfo.CurrentCulture, wording, node.Label), $"{kind}:move:{node.Id}");
        Publish();
        return true;
    }

    /// <summary>
    /// Whether a sidebar row has anywhere to go, and a page in Todoist, so a menu can grey out what
    /// it can't do.
    /// </summary>
    /// <remarks>
    /// Only the up and down, the Todoist page and what the project allows of <see cref="TaskAbilities"/>
    /// are filled in.
    /// Indenting a project is a different operation with a different command behind it, and nothing
    /// offers it yet.
    /// </remarks>
    /// <param name="node">The sidebar row in question, or null when there is none</param>
    /// <returns>What it can do</returns>
    public TaskAbilities SelectionAbilitiesFor(SidebarNode? node) => node?.Kind switch
    {
        SidebarKind.Project => new TaskAbilities(
            CanMoveUp: _engine.CanMoveProject(node.Id, -1),
            CanMoveDown: _engine.CanMoveProject(node.Id, 1),
            CanShowInTodoist: TodoistLinkForSelection(node) is not null,
            Allowed: AllowedIn(node.Kind, node.Id)),

        SidebarKind.Section => new TaskAbilities(
            CanMoveUp: _engine.CanMoveSection(node.Id, -1),
            CanMoveDown: _engine.CanMoveSection(node.Id, 1),
            Allowed: AllowedIn(node.Kind, node.Id)),

        SidebarKind.Filter => new TaskAbilities(CanShowInTodoist: true),

        _ => TaskAbilities.None,
    };

    /// <summary>
    /// Where a sidebar row's page is in the Todoist web app.
    /// </summary>
    /// <remarks>
    /// A project or a saved filter. A section, a label, a smart view and a team's filter are left
    /// out: Todoist's pages for those haven't been tried from here, and a link that lands somewhere else is worse
    /// than an entry that's greyed. Worked out again when it's followed, as a task's link is, since
    /// a sync can give a project made here the server's id in between.
    /// </remarks>
    /// <param name="node">The sidebar row, or null when there is none</param>
    /// <returns>The link, or null when the row has no page or Todoist hasn't got it yet</returns>
    public string? TodoistLinkForSelection(SidebarNode? node) => node?.Kind switch
    {
        SidebarKind.Project => _engine.ServerProjectIdOf(node.Id) is { } serverId
            ? Links.TodoistProject(serverId)
            : null,

        SidebarKind.Filter => Links.TodoistFilter(node.Id, node.Label),

        _ => null,
    };

    /// <summary>
    /// Whether a sidebar row can be dragged to reorder it.
    /// </summary>
    /// <remarks>
    /// A project or a section, from its own place in the tree. The copy of a project under
    /// Favourites isn't dragged: a drop there would have to mean reordering the Projects list
    /// further down, which isn't where the pointer is. The Inbox isn't either, since Todoist keeps
    /// it at the top whatever its order says.
    ///
    /// Nor is a workspace's project, which the account can't reorder yet, so picking one up would
    /// leave nowhere to put it down. Its sections still drag within it, if the account's role lets it
    /// change them.
    /// </remarks>
    /// <param name="node">The row the drag would start from</param>
    /// <returns>True when it can be dragged</returns>
    public bool CanDragInSidebar(SidebarNode node)
        => !ReconnectNeeded
           && node.Kind is SidebarKind.Project or SidebarKind.Section
           && InTree(node)
           && !(node.Kind == SidebarKind.Project && (_engine.IsInboxProject(node.Id) || _engine.IsWorkspaceProject(node.Id)))
           && !(node.Kind == SidebarKind.Section && !AllowedIn(node.Kind, node.Id).HasFlag(ProjectActions.EditTasks));

    /// <summary>
    /// Whether a dragged project or section can be put down beside another row.
    /// </summary>
    /// <param name="dragged">The row being dragged</param>
    /// <param name="beside">The row it'd be put down next to</param>
    /// <param name="after">Whether it'd go after that row rather than before it</param>
    /// <returns>True when dropping it there would reorder it</returns>
    public bool CanDropInSidebar(SidebarNode dragged, SidebarNode beside, bool after)
        => Placeable(dragged, beside) && dragged.Kind switch
        {
            SidebarKind.Project => _engine.CanPlaceProject(dragged.Id, beside.Id, after),
            SidebarKind.Section => _engine.CanPlaceSection(dragged.Id, beside.Id, after),
            _ => false,
        };

    /// <summary>Puts a dragged project or section down beside another row.</summary>
    /// <param name="dragged">The row being dragged</param>
    /// <param name="beside">The row it's been let go next to</param>
    /// <param name="after">Whether it goes after that row rather than before it</param>
    /// <returns>False when it changed nothing, or either row has gone</returns>
    public bool DropInSidebar(SidebarNode dragged, SidebarNode beside, bool after)
    {
        if (!Placeable(dragged, beside))
            return false;

        var placed = dragged.Kind == SidebarKind.Project
            ? _engine.PlaceProject(dragged.Id, beside.Id, after)
            : _engine.PlaceSection(dragged.Id, beside.Id, after);

        if (!placed)
            return false;

        // A line each time, as a drop in the outline gets: each one is a whole move.
        var wording = dragged.Kind == SidebarKind.Section ? Strings.HistorySectionMoved : Strings.HistoryProjectMoved;
        History.Note(string.Format(CultureInfo.CurrentCulture, wording, dragged.Label), $"drop:{Guid.NewGuid():N}");
        Publish();
        return true;
    }

    /// <summary>
    /// Whether a task dragged out of the outline can be put down on a sidebar row.
    /// </summary>
    /// <remarks>
    /// A project or a section takes it, the way Move to… would, and the copy of a project
    /// under Favourites is the same project. Anywhere it's already top level turns it away.
    /// </remarks>
    /// <param name="id">The task being dragged</param>
    /// <param name="node">The row it'd be put down on</param>
    /// <returns>True when dropping it there would move it</returns>
    public bool CanDropTaskOn(string id, SidebarNode node) => node.Kind switch
    {
        SidebarKind.Project => _engine.CanMoveItemToProject(id, node.Id),
        SidebarKind.Section => _engine.CanMoveItemToSection(id, node.Id),
        _ => false,
    };

    /// <summary>Moves a task dragged out of the outline to the project or section it was let go on.</summary>
    /// <param name="id">The task being dragged</param>
    /// <param name="node">The row it's been let go on</param>
    /// <returns>False when it was already there, or the task or the place has gone</returns>
    public bool DropTaskOn(string id, SidebarNode node)
    {
        // By its name now. One added a moment ago can be renamed by a sync while it's being dragged,
        // and under the old name nothing finds it to say what was moved.
        id = _engine.Resolve(id);

        // The same path as Move to…, so the line it leaves names where the task went the same way.
        var destination = DestinationsFor(id).FirstOrDefault(d => d.Kind == node.Kind && d.Id == node.Id);

        return destination is not null && MoveTo(id, destination);
    }

    /// <summary>Whether two sidebar rows are a project or section and one beside which it could go.</summary>
    private bool Placeable(SidebarNode dragged, SidebarNode beside)
        => CanDragInSidebar(dragged) && beside.Kind == dragged.Kind && InTree(beside);

    /// <summary>Whether a row is in its own place in the tree, rather than the copy under Favourites.</summary>
    private static bool InTree(SidebarNode node) => node.Key == SidebarKeys.For(node.Kind, node.Id);

    public void DeleteSection(string id)
    {
        var named = _engine.Snapshot().Sections.FirstOrDefault(x => x.Id == id)?.Name;
        _engine.DeleteSection(id);

        History.Note(named is null ? Strings.HistorySectionDeletedUnnamed : string.Format(CultureInfo.CurrentCulture, Strings.HistorySectionDeleted, named), $"section:delete:{id}");

        lock (_publishing)
        {
            if (Selection.SectionId == id)
                Selection = ViewSelection.Default;
        }

        Publish();
    }

    // ---- Building the view ---------------------------------------------------------------------

    private string? SectionProjectId(ViewSelection view)
        => view.SectionId is { } id
            ? _engine.Snapshot().Sections.FirstOrDefault(s => s.Id == id)?.ProjectId
            : null;

    /// <summary>
    /// Reads capture text and finds the project and section it names.
    /// </summary>
    /// <remarks>
    /// A name that finds no place, or more than one, stays in the title as it was typed, the way
    /// Todoist keeps an unknown <c>#word</c>: "Fix issue #42" is a title, not a project called 42.
    /// The names are left on the parse so the preview can say why the word stayed.
    /// </remarks>
    private (QuickAddParse Parse, string? ProjectId, string? SectionId) Resolve(string text)
    {
        var parse = _parser.Parse(text, _engine.DateSettings);
        var (projectId, sectionId) = Place(parse);

        parse = parse with
        {
            Content = parse.TitleKeeping(project: projectId is null, section: sectionId is null),
        };

        return (Unblank(parse, text), projectId, sectionId);
    }

    /// <summary>
    /// Keeps the raw input where every word was a token and no task text is left, rather than
    /// creating a blank task the server would reject and silently discard.
    /// </summary>
    private static QuickAddParse Unblank(QuickAddParse parse, string text)
        => string.IsNullOrWhiteSpace(parse.Content) ? parse with { Content = text.Trim() } : parse;

    /// <summary>The project and section a parse names, where each names exactly one.</summary>
    private (string? ProjectId, string? SectionId) Place(QuickAddParse parse)
    {
        // An ambiguous name is treated as unresolved: filing the task under whichever project
        // happened to be enumerated first would be a guess.
        string? projectId = null;
        if (parse.ProjectName is not null)
        {
            var projects = _engine.FindProjectsByName(parse.ProjectName);
            if (projects.Count == 1)
                projectId = projects[0].Id;
        }

        string? sectionId = null;

        // A named project that didn't resolve means we don't know where this task belongs, so a
        // section matching by name alone would file it somewhere the user never asked for.
        var projectKnown = parse.ProjectName is null || projectId is not null;
        if (parse.SectionName is not null && projectKnown)
        {
            var sections = _engine.FindSectionsByName(parse.SectionName, projectId);
            if (sections.Count == 1)
            {
                // A bare section implies its project; sending one without the other is invalid, so
                // a section that doesn't name its own project is no use to us.
                if (projectId is not null)
                    sectionId = sections[0].Id;
                else if (sections[0].ProjectId is { } owner)
                {
                    sectionId = sections[0].Id;
                    projectId = owner;
                }
            }
        }

        return (projectId, sectionId);
    }

    /// <summary>Re-reads the model and republishes. Call after anything that mutates the engine.</summary>
    private void Publish()
    {
        lock (_publishing)
        {
            var snapshot = _engine.Snapshot();

            // Cleared before the outline is built, which is what decides whether it gets set again.
            _unsupportedFilter = null;

            Labels = snapshot.Labels.OrderBy(l => l.ItemOrder).ThenBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            LabelColours = Labels
                .Where(l => l.Id.Length > 0)
                .DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(l => l.Name, l => TodoistPalette.Of(l.Color), StringComparer.OrdinalIgnoreCase);
            RemindersAvailable = snapshot.RemindersAvailable;
            PlanName = snapshot.PlanLimits?.PlanName ?? string.Empty;
            Sidebar = BuildSidebar(snapshot);

            // Ahead of everything that asks whether the view is still in the sidebar. One made here
            // is in it under the server's id by now, and a label renamed elsewhere under its new
            // name. Under the old ones either would read as gone.
            FollowRename();
            FollowRenameInRecent();
            FollowRenameInTasks();
            Rekey(_groupBy, RenamedKey);
            FollowLabelRename(_projectedFrom, snapshot);

            // After the sidebar, which is what it's checked against, and before the path and the
            // rows, which follow from wherever it leaves the selection.
            if (_unconfirmedRestore && _lastSyncedAt is not null)
                SettleRestore();

            // A place deleted by a sync — on the phone, say — left an empty view of nothing, and a
            // capture made from it was filed against an id the account no longer has. Fallen back
            // the way deleting it here does.
            if (!StillHeld(Selection, snapshot))
                Selection = ViewSelection.Default;

            _viewPath = ViewPath.For(Selection, snapshot);

            // The selected row can go — deleted here, or removed by a sync — and every path that
            // falls the selection back to a default would otherwise have to remember to move the key
            // with it.
            if (Sidebar.Count > 0 && Sidebar.All(n => n.Key != SelectedKey))
                SelectedKey = Selection.Key;

            _allRows = BuildOutline(snapshot, scoped: true);

            _projectedFrom = snapshot;
            _searchableRows = null;

            ApplyFilter(snapshot.PendingCount, snapshot.FailedCount);
        }

        RowsChanged?.Invoke();
    }

    /// <summary>Re-applies the search filter to the rows already projected.</summary>
    private void Republish()
    {
        lock (_publishing)
            ApplyFilter(_engine.PendingCount, _engine.FailedCount);

        RowsChanged?.Invoke();
    }

    private List<SidebarNode> BuildSidebar(ModelSnapshot snapshot)
    {
        var today = snapshot.Today;
        var inbox = snapshot.InboxProjectId;
        var active = VisibleItems(snapshot, withKept: false);

        // Archived projects and sections are still returned by sync; they don't belong in the sidebar.
        var projects = snapshot.Projects.Where(p => !p.IsArchived && p.Id.Length > 0).ToList();
        var sections = snapshot.Sections.Where(s => !s.IsArchived && s.Id.Length > 0).ToList();

        // Every count in the sidebar comes off one pass. Counting per node instead would be a scan
        // of the whole account per project and per section, on every publish — and a sync publishes.
        var todayCount = 0;
        var upcomingCount = 0;
        var inboxCount = 0;
        var byProject = new Dictionary<string, int>(StringComparer.Ordinal);
        var bySection = new Dictionary<string, int>(StringComparer.Ordinal);
        var byLabel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var horizon = today.AddDays(SmartViews.UpcomingDays);

        foreach (var item in active)
        {
            // Resolved once and compared twice. Asking the two predicates separately parsed every
            // task's due date twice per publish, and a publish happens on every keystroke.
            if (SmartViews.DueOn(item, snapshot.TimeZone) is { } due)
            {
                if (due <= today) todayCount++;
                else if (due <= horizon) upcomingCount++;
            }

            if (SmartViews.IsInbox(item, inbox)) inboxCount++;

            if (item.ProjectId is { } itemProject)
                byProject[itemProject] = byProject.GetValueOrDefault(itemProject) + 1;
            if (item.SectionId is { } itemSection)
                bySection[itemSection] = bySection.GetValueOrDefault(itemSection) + 1;

            foreach (var label in item.Labels)
                byLabel[label] = byLabel.GetValueOrDefault(label) + 1;
        }

        // Kept for the tray badge, which wants the same number the sidebar shows and shouldn't have
        // to read it back out of a rendered row label.
        DueToday = todayCount;

        var nodes = new List<SidebarNode>
        {
            View(SmartView.Today, todayCount),
            View(SmartView.Upcoming, upcomingCount),
            View(SmartView.Inbox, inboxCount),
        };

        // Already sorted by Publish; the sidebar only drops the ones it can't address.
        var labels = Labels.Where(l => l.Id.Length > 0).ToList();

        var filters = snapshot.Filters
            .Where(f => f.Id.Length > 0)
            .OrderBy(f => f.ItemOrder)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // A workspace project can turn up before its workspace has synced; it still gets a heading,
        // with nothing better to call it yet.
        var workspaceNames = snapshot.Workspaces
            .Where(w => w.Id.Length > 0)
            .DistinctBy(w => w.Id, StringComparer.Ordinal)
            .ToDictionary(w => w.Id, w => w.Name, StringComparer.Ordinal);

        // Every workspace's top level, laid out once: the favourites go in the same order as the tree.
        var workspaceTrees = projects
            .Where(p => p.ParentId is null && p.WorkspaceId is not null)
            .GroupBy(p => p.WorkspaceId!, StringComparer.Ordinal)
            .Select(g => (
                Id: g.Key,
                Name: WorkspaceName(g.Key),
                Entries: WorkspaceTree.Of(snapshot.Workspaces.FirstOrDefault(w => w.Id == g.Key), g, snapshot.Folders.Where(f => f.WorkspaceId == g.Key))))
            .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(w => w.Id, StringComparer.Ordinal)
            .ToList();

        // Projects nest, and each carries its sections beneath it.
        var byParent = projects
            .GroupBy(p => p.ParentId ?? string.Empty)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.ChildOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToList());

        // How far down the tree each of a workspace's projects is, sub-projects included.
        var teamPlaces = new Dictionary<string, int>(StringComparer.Ordinal);
        Place(workspaceTrees.SelectMany(w => w.Entries).SelectMany(e => e.Projects));

        // Todoist is moving the order from a number to a key, and sends the number until it has. With
        // none sent they're all nought, which leaves it to the key.
        var workspaceFilters = snapshot.WorkspaceFilters
            .Where(f => f.Id.Length > 0)
            .OrderBy(f => f.ItemOrder)
            .ThenBy(f => f.OrderKey, StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(f => f.WorkspaceId ?? string.Empty, StringComparer.Ordinal)
            .Select(g => (Id: g.Key, Name: WorkspaceName(g.Key), Filters: g.ToList()))
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.Id, StringComparer.Ordinal)
            .ToList();

        // Favourites are grouped by kind — projects, then labels, then filters — each in its own
        // order. Interleaving them would put three unrelated order fields in one sequence. The
        // projects go in the same groups as the tree below, the account's own and then each
        // workspace's, since each of those is numbered in an order of its own.
        var favouriteProjects = projects
            .Where(p => p.IsFavorite)
            .OrderBy(p => p.WorkspaceId is not null)
            .ThenBy(p => p.WorkspaceId is { } id ? WorkspaceName(id) : string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.WorkspaceId, StringComparer.Ordinal)
            .ThenBy(p => teamPlaces.GetValueOrDefault(p.Id, int.MaxValue))
            .ThenBy(p => p.ChildOrder)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        // Deduped for the same reason the Labels group below is: two labels of one name are one
        // view, and two rows sharing a key are two rows the tree can't tell apart.
        var favouriteLabels = labels.Where(l => l.IsFavorite).DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var favouriteFilters = filters.Where(f => f.IsFavorite).ToList();
        var favouriteWorkspaceFilters = workspaceFilters.SelectMany(g => g.Filters).Where(f => f.IsFavorite).ToList();

        if (favouriteProjects.Count + favouriteLabels.Count + favouriteFilters.Count + favouriteWorkspaceFilters.Count > 0)
        {
            nodes.Add(Header("Favourites", Strings.SidebarFavourites));

            // Keyed apart from their copies further down, so clicking one doesn't select the other.
            foreach (var favorite in favouriteProjects)
                nodes.Add(new SidebarNode(SidebarKind.Project, favorite.Id, favorite.Name, 1,
                    Key: SidebarKeys.Favourite(SidebarKind.Project, favorite.Id), IsFavorite: true, Count: byProject.GetValueOrDefault(favorite.Id), Colour: TodoistPalette.Of(favorite.Color),
                    IsInbox: favorite.IsInboxProject));

            foreach (var favorite in favouriteLabels)
                nodes.Add(new SidebarNode(SidebarKind.Label, favorite.Name, favorite.Name, 1,
                    Key: SidebarKeys.Favourite(SidebarKind.Label, favorite.Name), IsFavorite: true, Count: byLabel.GetValueOrDefault(favorite.Name), Colour: TodoistPalette.Of(favorite.Color)));

            foreach (var favorite in favouriteFilters)
                nodes.Add(new SidebarNode(SidebarKind.Filter, favorite.Id, favorite.Name, 1,
                    Key: SidebarKeys.Favourite(SidebarKind.Filter, favorite.Id), IsFavorite: true, Colour: TodoistPalette.Of(favorite.Color)));

            foreach (var favorite in favouriteWorkspaceFilters)
            {
                nodes.Add(new SidebarNode(SidebarKind.WorkspaceFilter, favorite.Id, favorite.Name, 1,
                    Key: SidebarKeys.Favourite(SidebarKind.WorkspaceFilter, favorite.Id), IsFavorite: true, Colour: TodoistPalette.Of(favorite.Color),
                    Team: WorkspaceName(favorite.WorkspaceId ?? string.Empty)));
            }
        }

        nodes.Add(Header("Projects", Strings.SidebarProjects));

        var listed = new HashSet<string>();
        AddProjects(byParent.GetValueOrDefault(string.Empty, []).Where(p => p.WorkspaceId is null), 1);

        // Each workspace under a heading of its own, with the projects in a folder set in under it.
        foreach (var workspace in workspaceTrees)
        {
            nodes.Add(Header(SidebarKeys.WorkspaceHeading(workspace.Id), workspace.Name));

            foreach (var entry in workspace.Entries)
            {
                if (entry.Folder is { } folder)
                {
                    nodes.Add(new SidebarNode(SidebarKind.Folder, folder.Id, folder.Name, 1, Key: SidebarKeys.For(SidebarKind.Folder, folder.Id)));
                }

                AddProjects(entry.Projects, entry.Folder is null ? 1 : 2);
            }
        }

        if (labels.Count > 0)
        {
            nodes.Add(Header("Labels", Strings.SidebarLabels));

            // Selected by name, since that is how a task refers to a label. Two labels sharing a
            // name are the same view, so they are listed once — starred if either of them is, or
            // the row would contradict the copy of itself under Favourites.
            var starred = labels.Where(l => l.IsFavorite).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var label in labels.DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
                nodes.Add(new SidebarNode(SidebarKind.Label, label.Name, label.Name, 1,
                    Key: SidebarKeys.For(SidebarKind.Label, label.Name), IsFavorite: starred.Contains(label.Name), Count: byLabel.GetValueOrDefault(label.Name), Colour: TodoistPalette.Of(label.Color)));
        }

        if (filters.Count > 0)
        {
            nodes.Add(Header("Filters", Strings.SidebarFilters));

            // No count: unlike the others it can't be had from the single pass above, and running
            // every saved query over every task on each publish is not worth a number in brackets.
            foreach (var filter in filters)
                nodes.Add(new SidebarNode(SidebarKind.Filter, filter.Id, filter.Name, 1,
                    Key: SidebarKeys.For(SidebarKind.Filter, filter.Id), IsFavorite: filter.IsFavorite, Colour: TodoistPalette.Of(filter.Color)));
        }

        // A heading for each team's, since two teams can each have a filter of the same name. Not in
        // with the workspace's projects, where a filter would look like one more of them.
        foreach (var team in workspaceFilters)
        {
            nodes.Add(Header(SidebarKeys.WorkspaceFiltersHeading(team.Id), string.Format(CultureInfo.CurrentCulture, Strings.SidebarWorkspaceFilters, team.Name)));

            foreach (var filter in team.Filters)
            {
                nodes.Add(new SidebarNode(SidebarKind.WorkspaceFilter, filter.Id, filter.Name, 1,
                    Key: SidebarKeys.For(SidebarKind.WorkspaceFilter, filter.Id), IsFavorite: filter.IsFavorite, Colour: TodoistPalette.Of(filter.Color),
                    Team: team.Name));
            }
        }

        return nodes;

        /// <summary>Notes where some projects come in the tree, each followed by its sub-projects.</summary>
        /// <param name="level">The projects, in order</param>
        void Place(IEnumerable<Project> level)
        {
            foreach (var project in level)
            {
                // One already placed is a parent cycle in the data, which would never end.
                if (teamPlaces.TryAdd(project.Id, teamPlaces.Count)) Place(byParent.GetValueOrDefault(project.Id, []));
            }
        }

        /// <summary>
        /// Lists some projects, each with its sections and sub-projects beneath it.
        /// </summary>
        /// <param name="level">The projects, in order</param>
        /// <param name="depth">The indent they sit at</param>
        void AddProjects(IEnumerable<Project> level, int depth)
        {
            foreach (var project in level)
            {
                // A parent cycle in the data would otherwise recurse until the stack goes.
                if (!listed.Add(project.Id))
                    continue;

                nodes.Add(new SidebarNode(SidebarKind.Project, project.Id, project.Name, depth,
                    Key: SidebarKeys.For(SidebarKind.Project, project.Id), IsFavorite: project.IsFavorite, Count: byProject.GetValueOrDefault(project.Id), Colour: TodoistPalette.Of(project.Color),
                    IsInbox: project.IsInboxProject));

                var owned = sections
                    .Where(s => s.ProjectId == project.Id)
                    .OrderBy(s => s.SectionOrder)
                    .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase);

                foreach (var section in owned)
                    nodes.Add(new SidebarNode(SidebarKind.Section, section.Id, section.Name, depth + 1,
                        Key: SidebarKeys.For(SidebarKind.Section, section.Id), Count: bySection.GetValueOrDefault(section.Id)));

                AddProjects(byParent.GetValueOrDefault(project.Id, []), depth + 1);
            }
        }

        SidebarNode View(SmartView view, int count)
            => new(SidebarKind.SmartView, view.ToString(), ViewPath.Named(view), 0, Key: SidebarKeys.For(SidebarKind.SmartView, view.ToString()), View: view, Count: count);

        SidebarNode Header(string id, string label)
            => new(SidebarKind.Header, id, label, 0, Key: SidebarKeys.For(SidebarKind.Header, id));

        /// <summary>What a workspace's heading says.</summary>
        /// <param name="id">The workspace's id</param>
        /// <returns>Its name, or a plain word for one that hasn't synced yet</returns>
        string WorkspaceName(string id)
            => workspaceNames.TryGetValue(id, out var name) && name.Length > 0 ? name : Strings.SidebarWorkspace;
    }

    /// <summary>Active tasks that aren't filed under an archived project.</summary>
    /// <param name="snapshot">The account as it stands</param>
    /// <param name="withKept">
    /// Whether to take in the finished tasks still on the list for a moment — true for the list
    /// itself, false for a count of what's left to do, which one of those is already out of
    /// </param>
    private List<TaskItem> VisibleItems(ModelSnapshot snapshot, bool withKept)
    {
        var archived = snapshot.Projects.Where(p => p.IsArchived).Select(p => p.Id).ToHashSet();
        var kept = withKept ? Kept() : [];
        return snapshot.Items
            .Where(i => (!i.Completed || kept.Contains(i.Id)) && (i.ProjectId is null || !archived.Contains(i.ProjectId)))
            .ToList();
    }

    /// <summary>
    /// Flattens the tasks in the current selection into an outline, depth-first, so a sub-task
    /// appears under its parent. A task whose parent isn't in view becomes a root of its own. In a
    /// view showing sub-tasks, each task it picks brings everything under it.
    /// </summary>
    private List<TaskRow> BuildOutline(ModelSnapshot snapshot, bool scoped)
    {
        var projects = snapshot.Projects
            .DistinctBy(p => p.Id)
            .ToDictionary(p => p.Id, p => (p.Name, Colour: TodoistPalette.Of(p.Color)));

        var sections = snapshot.Sections
            .DistinctBy(s => s.Id)
            .ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);

        // Counted once for the whole outline rather than looked up per row.
        var reminderCounts = snapshot.Reminders
            .Where(r => r.ItemId is not null)
            .GroupBy(r => r.ItemId!)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var (selected, selectedCompleted) = scoped ? InSelection(snapshot) : (_ => true, _ => true);
        var items = VisibleItems(snapshot, withKept: true);
        var visible = items
            .Where(i => i.Id.Length > 0 && selected(i))
            .ToList();
        var present = visible.Select(i => i.Id).ToHashSet();

        var withSubtasks = scoped && WithSubtasks;
        var broughtIn = new HashSet<string>(StringComparer.Ordinal);
        if (withSubtasks)
        {
            foreach (var item in Beneath(items, present))
            {
                visible.Add(item);
                broughtIn.Add(item.Id);
            }

            present.UnionWith(broughtIn);
        }

        var byParent = visible
            .GroupBy(i => i.ParentId is { } p && present.Contains(p) ? p : string.Empty)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(i => i.ProjectId ?? string.Empty, StringComparer.Ordinal)
                      .ThenBy(i => i.ChildOrder)
                      .ThenBy(i => i.Id, StringComparer.Ordinal)
                      .ToList());

        var rows = new List<TaskRow>(visible.Count);
        var emitted = new HashSet<string>();
        Emit(string.Empty, 0);

        // Data with a task above itself gives everything in the loop a parent in view, once the ones
        // between have been brought in, and none of it a place at the top. What the view picked is
        // still shown, as it is without them.
        if (broughtIn.Count > 0)
        {
            foreach (var item in visible.Where(i => !broughtIn.Contains(i.Id))) EmitTask(item, 0);
        }

        // Less what's already up there, kept where it was for a moment after being ticked off.
        if (ShowingCompleted)
            rows.AddRange(CompletedRows(snapshot, i => selectedCompleted(i) && !present.Contains(i.Id), Row));

        return rows;

        void Emit(string parentKey, int depth)
        {
            if (!byParent.TryGetValue(parentKey, out var children))
                return;

            foreach (var item in children) EmitTask(item, depth);
        }

        void EmitTask(TaskItem item, int depth)
        {
            // A parent cycle in the data would otherwise recurse until the stack goes.
            if (!emitted.Add(item.Id)) return;

            var under = byParent.GetValueOrDefault(item.Id);

            rows.Add(Row(item, depth) with
            {
                HasChildren = under is not null && (!withSubtasks || under.Any(c => broughtIn.Contains(c.Id))),
                BroughtIn = broughtIn.Contains(item.Id),
            });
            Emit(item.Id, depth + 1);
        }

        TaskRow Row(TaskItem item, int depth)
        {
            var project = item.ProjectId is not null && projects.TryGetValue(item.ProjectId, out var found)
                ? found
                : default;

            var created = Instant(item.AddedAt);

            // The engine dates a task ticked off here as it does it. One ticked off by an older
            // version and not yet acked has no time, and is taken as just now rather than left
            // blank at the bottom of a sort by the column.
            DateTimeOffset? completed = item.Completed ? Instant(item.CompletedAt) ?? Now() : null;

            return new TaskRow(
                item.Id,
                item.Content,
                item.Priority,
                project.Name ?? string.Empty,
                item.DueText ?? DateShown(item.DueDate, snapshot.TimeZone, snapshot.Today),
                item.Labels,
                depth,
                item.IsRecurring,
                reminderCounts.GetValueOrDefault(item.Id),
                item.Completed,
                SmartViews.DueOn(item, snapshot.TimeZone),
                snapshot.CommentCounts.GetValueOrDefault(item.Id),
                ProjectColour: project.Name is null ? null : project.Colour,
                Deadline: DateShown(item.Deadline, snapshot.TimeZone, snapshot.Today),
                DeadlineOn: SmartViews.DeadlineOn(item, snapshot.TimeZone),
                Advancing: item.IsRecurring && snapshot.Closing.Contains(item.Id),
                SectionId: item.SectionId,
                ProjectId: project.Name is null ? null : item.ProjectId,
                Section: item.SectionId is not null && sections.TryGetValue(item.SectionId, out var section) ? section : string.Empty,
                CreatedDate: DayShown(created, snapshot.Today),
                CreatedAt: created,
                CompletedDate: DayShown(completed, snapshot.Today),
                CompletedAt: completed);
        }

        DateTimeOffset? Instant(string? stored)
            => DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
                ? TimeZoneInfo.ConvertTime(instant, snapshot.TimeZone)
                : null;

        DateTimeOffset Now() => TimeZoneInfo.ConvertTime(_clock.UtcNow, snapshot.TimeZone);
    }

    /// <summary>
    /// The tasks filed under the ones a view picks, at any depth, that it doesn't pick itself.
    /// </summary>
    /// <remarks>
    /// Leaving out the tasks the view picks is also what ends this where the data has a task above
    /// itself. A task has one parent, so the only way into such a loop is from a picked task in it.
    /// </remarks>
    /// <param name="items">Every task the outline could show</param>
    /// <param name="picked">The ids of the tasks the view picks</param>
    /// <returns>Each one once</returns>
    private static List<TaskItem> Beneath(List<TaskItem> items, HashSet<string> picked)
    {
        var byParent = items
            .Where(i => i.Id.Length > 0 && i.ParentId is not null && !picked.Contains(i.Id))
            .ToLookup(i => i.ParentId!, StringComparer.Ordinal);

        var found = new List<TaskItem>();
        var from = new Stack<string>(picked);

        while (from.TryPop(out var parent))
        {
            foreach (var child in byParent[parent])
            {
                found.Add(child);
                from.Push(child.Id);
            }
        }

        return found;
    }

    /// <summary>
    /// A date as a column shows it — a due date the server hasn't described in words, or a deadline.
    /// </summary>
    /// <remarks>
    /// Todoist supplies the wording for a due date — "1 Aug", "every Monday" — and one set here has
    /// none until it has been round-tripped, so without this the stored ISO date would show through
    /// and the row would read as a different kind of thing from the ones either side of it. A
    /// deadline is never worded at all, so it comes through here every time. The year is only worth
    /// the width when it isn't this one, by the calendar the date is written in.
    ///
    /// Written in the machine's region, like the rest of Termyn's own dates, the day headings above
    /// these rows among them. It isn't trying to copy the server's wording: that's in the language
    /// the account reads and follows the account's own date format, so no one culture would match it
    /// for every account, and a deadline has no wording of the server's to match anyway.
    /// </remarks>
    /// <param name="stored">The ISO date, floating datetime, or UTC instant Todoist stores, or null</param>
    /// <param name="zone">The account's timezone, which a UTC instant is shown in</param>
    /// <param name="today">Today in the account's timezone, for deciding whether to show the year</param>
    /// <returns>A short date, with the time when the task is due at one, or empty when no date is set</returns>
    private static string DateShown(string? stored, TimeZoneInfo zone, DateOnly today)
    {
        if (stored is null)
            return string.Empty;

        // A task with a fixed timezone arrives as a UTC instant; the other two forms are already in
        // the account's own terms. An all-day date is ten characters and no more, so anything
        // longer carries a time worth showing.
        if (stored.EndsWith('Z'))
        {
            return DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
                ? Written(TimeZoneInfo.ConvertTime(instant, zone).DateTime, withTime: true)
                : stored;
        }

        return DateTime.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when)
            ? Written(when, withTime: stored.Length > 10)
            : stored;

        string Written(DateTime moment, bool withTime)
        {
            var culture = CultureInfo.CurrentCulture;
            var day = DateOnly.FromDateTime(moment);

            return (DisplayDates.SameYear(day, today, culture), withTime) switch
            {
                (true, true) => DisplayDates.DayMonthAndTime(moment, culture),
                (true, false) => DisplayDates.DayMonth(day, culture),
                (false, true) => DisplayDates.DateAndTime(moment, culture),
                (false, false) => DisplayDates.DayMonthYear(day, culture),
            };
        }
    }

    /// <summary>
    /// The day a moment in the task's history fell on, as the Created and Completed columns show it.
    /// </summary>
    /// <remarks>
    /// The day without the time, unlike a due date: when a task was added or ticked off is worth
    /// knowing to the day, and the time would make both columns twice as wide for every row. The
    /// year only when it isn't this one, as the other date columns have it.
    /// </remarks>
    /// <param name="at">The moment, already in the account's timezone, or null</param>
    /// <param name="today">Today in the account's timezone, for deciding whether to show the year</param>
    /// <returns>A short date, or empty when there's no moment to show</returns>
    private static string DayShown(DateTimeOffset? at, DateOnly today)
    {
        if (at is not { } moment) return string.Empty;

        var culture = CultureInfo.CurrentCulture;
        var day = DateOnly.FromDateTime(moment.DateTime);
        return DisplayDates.SameYear(day, today, culture) ? DisplayDates.DayMonth(day, culture) : DisplayDates.DayMonthYear(day, culture);
    }

    /// <summary>
    /// Stands in for the completion time of a task ticked off here and not yet acked. Sorts above
    /// every real ISO timestamp, which is where a task finished a moment ago belongs.
    /// </summary>
    private const string JustNow = "￿";

    /// <summary>
    /// The completed tasks belonging to the current view, most recently finished first, flat. They
    /// go below the active ones rather than in among them: a task's place in the outline comes from
    /// its sibling order, which stops meaning anything once it is done.
    /// </summary>
    private static List<TaskRow> CompletedRows(
        ModelSnapshot snapshot,
        Func<TaskItem, bool> selected,
        Func<TaskItem, int, TaskRow> row)
    {
        var archived = snapshot.Projects.Where(p => p.IsArchived).Select(p => p.Id).ToHashSet();

        return snapshot.CompletedItems
            .Where(i => i.Id.Length > 0 && (i.ProjectId is null || !archived.Contains(i.ProjectId)))
            .Where(selected)
            // Ordinal on the server's own ISO timestamps, which sort as text. A task ticked off here
            // has none until the server acks, and it was finished a moment ago — so it stands in for
            // a timestamp that sorts above every real one, rather than the empty string, which would
            // drop it to the bottom of three months of history.
            .OrderByDescending(i => i.CompletedAt ?? JustNow, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => row(i, 0))
            .ToList();
    }

    /// <summary>
    /// The tests for "is this task in the current view", resolved once per publish. A filter has to
    /// be parsed and its projects indexed, which is far too much work to repeat per task.
    /// </summary>
    /// <param name="snapshot">The account as it stands</param>
    /// <returns>
    /// The test for an active task and the one for a completed task. They're the same test except
    /// in a smart view or a filter, where being done changes what a date means
    /// </returns>
    private (Func<TaskItem, bool> Active, Func<TaskItem, bool> Completed) InSelection(ModelSnapshot snapshot)
    {
        if (Selection.SectionId is { } sectionId)
            return Both(item => item.SectionId == sectionId);

        if (Selection.ProjectId is { } projectId)
            return Both(item => item.ProjectId == projectId);

        if (Selection.LabelName is { } label)
            return Both(item => item.Labels.Contains(label, StringComparer.OrdinalIgnoreCase));

        if (Selection.FilterId is { } filterId)
        {
            return FilterPredicates(
                snapshot,
                snapshot.Filters.FirstOrDefault(f => f.Id == filterId),
                f => Links.TodoistFilter(f.Id, f.Name));
        }

        if (Selection.WorkspaceFilterId is { } sharedId)
        {
            return FilterPredicates(
                snapshot,
                snapshot.WorkspaceFilters.FirstOrDefault(f => f.Id == sharedId),
                _ => Links.TodoistFilters);
        }

        if (Selection.View is not { } view)
            return Both(_ => true);

        return (
            item => SmartViews.Matches(item, view, snapshot.Today, snapshot.TimeZone, snapshot.InboxProjectId),
            item => SmartViews.MatchesCompleted(item, view, snapshot.Today, snapshot.TimeZone, snapshot.InboxProjectId));
    }

    /// <summary>One test that serves active and completed tasks alike.</summary>
    private static (Func<TaskItem, bool>, Func<TaskItem, bool>) Both(Func<TaskItem, bool> test) => (test, test);

    /// <summary>The tests a saved filter's query makes, or ones nothing passes when it can't be read.</summary>
    /// <param name="snapshot">The account as it stands</param>
    /// <param name="filter">The filter, or null when it's no longer held</param>
    /// <param name="link">Where in Todoist to send someone to see one that can't be read here</param>
    private (Func<TaskItem, bool> Active, Func<TaskItem, bool> Completed) FilterPredicates(ModelSnapshot snapshot, Filter? filter, Func<Filter, string> link)
    {
        if (filter is null)
            return Both(_ => false);

        var vocabulary = FilterVocabulary.From(snapshot.Projects, snapshot.Labels, snapshot.Sections, snapshot.Workspaces, snapshot.Folders);
        var parsed = FilterParser.Parse(filter.Query, vocabulary);

        // Some terms need the account itself — who "me" is, or which day it calls "next week" — and
        // neither is known until the user resource has synced. Answering with nothing would look
        // like the answer rather than the gap it is.
        var needs = parsed.Expression is { } e ? FilterExpression.Needs(e) : AccountFacts.None;

        var unknownAccount =
            (needs.HasFlag(AccountFacts.UserId) && snapshot.UserId is null)
            || (needs.HasFlag(AccountFacts.NextWeek) && snapshot.NextWeek is null);

        if (!parsed.IsSupported || unknownAccount)
        {
            // Nothing, not everything. A full task list looks like a filter that ran and matched
            // broadly, which is the mistake this whole path exists to avoid.
            _unsupportedFilter = new UnreadableFilter(
                ForDisplay(filter.Query),
                link(filter));
            return Both(_ => false);
        }

        var context = new FilterContext(
            snapshot.Projects,
            snapshot.Today,
            snapshot.TimeZone,
            snapshot.Sections,
            snapshot.UserId,
            snapshot.NextWeek,
            snapshot.Workspaces,
            snapshot.Folders);
        return (
            item => FilterEvaluator.Matches(parsed.Expression!, item, context),
            item => FilterEvaluator.MatchesCompleted(parsed.Expression!, item, context));
    }

    /// <summary>
    /// A filter query cut down to something a one-line notice can hold. The query comes off the
    /// account, so it can be any length and can carry newlines that would break the line it sits on.
    /// </summary>
    private static string ForDisplay(string query)
    {
        var flat = query.ReplaceLineEndings(" ").Trim();

        // A saved filter with no query at all still has to say something, or the notice trails off
        // after the colon with nothing behind it.
        if (flat.Length == 0)
            return Strings.FilterNoQuery;

        return flat.Length > 200 ? flat[..200] + "…" : flat;
    }

    private void ApplyFilter(int pending, int failed)
    {
        IReadOnlyList<TaskRow> rows;

        if (!Searching)
        {
            rows = _allRows;
        }
        else
        {
            // Matches rarely share a parent, so a filtered result is a flat list rather than a
            // tree with most of its structure missing.
            var q = SearchQuery.Trim();
            rows = Searchable()
                .Where(r =>
                    r.Content.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Project.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Labels.Any(l => l.Contains(q, StringComparison.OrdinalIgnoreCase)))
                // Flat, and with no children claimed: what a match's sub-tasks do is nothing to do
                // with the match, and an expander on a row whose children aren't in the list would
                // offer to hide something that isn't there.
                .Select(r => r with { Depth = 0, HasChildren = false })
                .ToList();
        }

        var ordered = Ordered(rows);
        var column = ColumnGroup;

        if (Nesting)
        {
            // Folded last, since it's the headings that settle which tasks are still under their
            // parent. No sections here: the views that show sub-tasks aren't a project's.
            var laid = Grouping ? ByDay(ordered) : ordered;
            _unfolded = column == TaskColumn.None ? laid : ByColumn(laid, column);
            Rows = WithoutFoldedSubtasks(_unfolded);
        }
        else
        {
            // One or the other, never both. Grouping lays the view out flat under its days, and a
            // fold hides what sits under a task — which, under a day, is nothing at all. Sections
            // are another matter: a sub-task is always in its parent's section, so the tree survives
            // being grouped and folds work under the headings as they do without them.
            //
            // A column's grouping goes under either, and lays its tasks out flat the way the days
            // do, so nothing is folded while it's on.
            var outer = Grouping ? ByDay(ordered) : BySection(column == TaskColumn.None ? Folded(ordered) : ordered);
            _unfolded = ordered;
            Rows = column == TaskColumn.None ? outer : ByColumn(outer, column);
        }

        Status = ComposeStatus(pending, failed);
    }

    /// <summary>
    /// The views that show the sub-tasks of the tasks they pick, by the view's sidebar key.
    /// </summary>
    /// <remarks>
    /// One per view, as the groupings are: wanting them in Today says nothing about a filter that
    /// looks for something in particular. Changed only under <see cref="_publishing"/>, since the
    /// outline is built from it there.
    /// </remarks>
    private readonly HashSet<string> _subtaskViews = new(StringComparer.Ordinal);

    /// <summary>Whether the open view shows the sub-tasks of the tasks it picks.</summary>
    public bool ShowingSubtasks
    {
        get
        {
            lock (_publishing)
                return WithSubtasks;
        }
    }

    /// <summary>
    /// Whether the open view is one that showing sub-tasks would change.
    /// </summary>
    /// <remarks>
    /// Not during a search, which answers from the whole account and lays its matches out flat.
    /// </remarks>
    public bool CanShowSubtasks
    {
        get
        {
            lock (_publishing)
                return PicksTasks && !Searching;
        }
    }

    /// <summary>
    /// Whether the open view picks tasks one at a time, by their date, a label or a query.
    /// </summary>
    /// <remarks>
    /// A project, a section, the Inbox and All aren't among them. A sub-task is always in its
    /// parent's project and section, so those have every sub-task already.
    /// </remarks>
    private bool PicksTasks
        => Selection.View is SmartView.Today or SmartView.Upcoming || Selection.LabelName is not null || Selection.FilterId is not null || Selection.WorkspaceFilterId is not null;

    /// <summary>Whether the open view shows sub-tasks, read under <see cref="_publishing"/>.</summary>
    private bool WithSubtasks => PicksTasks && _subtaskViews.Contains(Selection.Key);

    /// <summary>Whether sub-tasks stay under their parents when the outline's put under headings.</summary>
    private bool Nesting => WithSubtasks && !Searching;

    /// <summary>
    /// Shows or hides the sub-tasks of the tasks the open view picks.
    /// </summary>
    /// <remarks>
    /// Published rather than republished, since it changes which tasks are in the outline at all.
    /// </remarks>
    /// <param name="on">True to show them</param>
    /// <returns>False when it was already that way, or the view isn't one it would change</returns>
    public bool SetShowSubtasks(bool on)
    {
        lock (_publishing)
        {
            if (!PicksTasks || !(on ? _subtaskViews.Add(Selection.Key) : _subtaskViews.Remove(Selection.Key))) return false;
        }

        Publish();

        return true;
    }

    /// <summary>Every view that shows sub-tasks, in order, for saving with the rest of the view state.</summary>
    public IReadOnlyList<string> SubtaskViews
    {
        get
        {
            lock (_publishing)
                return _subtaskViews.Order(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Puts back the views a previous session left showing sub-tasks.</summary>
    /// <param name="saved">Their sidebar keys</param>
    public void RestoreSubtaskViews(IEnumerable<string> saved)
    {
        var restored = saved.ToList();

        lock (_publishing)
        {
            _subtaskViews.Clear();
            _subtaskViews.UnionWith(restored);
        }

        // On a start this comes before the first projection, and there's nothing yet to change.
        if (_projectedFrom is not null) Publish();
    }

    /// <summary>
    /// Files an outline under headings, keeping a sub-task under its parent wherever the two go
    /// under the same one.
    /// </summary>
    /// <remarks>
    /// A task the view picks goes under its own headings, so each heading has everything that
    /// belongs to it. Where its parent isn't under the same one, it's at the top level there. A task
    /// that was only brought in goes wherever its parent does.
    ///
    /// Each heading's tree is finished before any of it is written out. A task can leave its parent
    /// and have a sub-task of its own under the parent's heading, and written as it was found that
    /// one would land among the parent's other sub-tasks and take the ones after it.
    /// </remarks>
    /// <typeparam name="T">What tells one heading from another</typeparam>
    /// <param name="rows">The outline, depth-first</param>
    /// <param name="headings">The headings a task goes under on its own account</param>
    /// <returns>The rows under each heading, depth-first from the top level</returns>
    private Dictionary<T, List<TaskRow>> Filed<T>(IReadOnlyList<TaskRow> rows, Func<TaskRow, IEnumerable<T>> headings)
        where T : notnull
    {
        var roots = new Dictionary<T, List<Node>>();

        foreach (var node in Nest(rows)) File(node, []);

        // The rest are still among the siblings they were sorted with.
        if (!Sort.IsDefault)
        {
            var kept = Kept();
            foreach (var top in roots.Values) top.Sort((a, b) => Compare(a.Row, b.Row, kept));
        }

        return roots.ToDictionary(r => r.Key, r => Written(r.Value));

        void File(Node node, Dictionary<T, Node> above)
        {
            var here = new Dictionary<T, Node>();

            foreach (var heading in node.Row.BroughtIn ? above.Keys : headings(node.Row))
            {
                var filed = here[heading] = new Node(node.Row);

                if (above.TryGetValue(heading, out var parent))
                {
                    parent.Children.Add(filed);
                }
                else
                {
                    if (!roots.TryGetValue(heading, out var top)) roots[heading] = top = [];

                    top.Add(filed);
                }
            }

            foreach (var child in node.Children) File(child, here);
        }

        static List<TaskRow> Written(List<Node> top)
        {
            var written = new List<TaskRow>();
            Write(top, 0);
            return written;

            void Write(List<Node> siblings, int depth)
            {
                foreach (var node in siblings)
                {
                    written.Add(node.Row with { Depth = depth, HasChildren = node.Children.Any(c => c.Row.BroughtIn), Collapsed = false });
                    Write(node.Children, depth + 1);
                }
            }
        }
    }

    /// <summary>
    /// Upcoming, under a heading for each day. Every other view is handed back untouched.
    /// </summary>
    /// <remarks>
    /// Last of all, so the headings are laid over whatever order and folding settled on: sort by
    /// priority in Upcoming and each day comes out by priority, with the days still in order.
    ///
    /// The tasks go flat to be grouped. A sub-task due on a different day from its parent can't sit
    /// under both its parent and its own day, and the day is what this view is for — so nesting is
    /// what gives, and every task stands under the day it's due. With sub-tasks showing, one due the
    /// same day as its parent stays under it, and so does one that isn't due in the week ahead.
    ///
    /// A finished task keeps to the bottom under no heading at all, the way it does everywhere
    /// else: it isn't work waiting on a day.
    /// </remarks>
    /// <param name="rows">The outline as ordering left it</param>
    /// <returns>The rows to show, headings and all</returns>
    private IReadOnlyList<TaskRow> ByDay(IReadOnlyList<TaskRow> rows)
    {
        if (rows.Count == 0 || _projectedFrom is not { } snapshot)
            return rows;

        // Sorted, because the rows arrive in the account's own order — or in whatever order a
        // column was clicked for — and neither has anything to say about which day comes first.
        var days = new SortedDictionary<DateOnly, List<TaskRow>>();
        var loose = new List<TaskRow>();
        var nested = new List<TaskRow>();
        var nesting = Nesting;
        var kept = Kept();

        foreach (var row in rows)
        {
            // The day comes off DueOn rather than the Due column beside it: the column shows the
            // words Todoist gave the task, which for a repeat is "every Monday" and names no day.
            // A finished task keeps to the bottom, and so does anything with no day to file it
            // under — shown under no heading rather than quietly dropped. One only just ticked off
            // stays under its day until it goes.
            if (Settled(row, kept) || (row.DueOn is null && !(nesting && row.BroughtIn)))
            {
                loose.Add(row);
                continue;
            }

            if (nesting)
            {
                nested.Add(row);
                continue;
            }

            var due = row.DueOn!.Value;
            if (!days.TryGetValue(due, out var under))
                days[due] = under = [];

            under.Add(row with { Depth = 0, HasChildren = false, Collapsed = false });
        }

        // A sub-task came in among its siblings, wherever its parent was sorted to.
        if (!Sort.IsDefault)
        {
            foreach (var under in days.Values) under.Sort((a, b) => Compare(a, b, kept));
        }

        // Only ever asked the day of a task the view picked, which has one.
        foreach (var (day, under) in Filed(nested, row => new[] { row.DueOn!.Value })) days[day] = under;

        var grouped = new List<TaskRow>(rows.Count + days.Count);

        foreach (var (day, under) in days)
        {
            grouped.Add(DayRow(day, snapshot.Today));
            grouped.AddRange(under);
        }

        grouped.AddRange(loose);
        return grouped;
    }

    /// <summary>
    /// Whether a project with sections is shown under a heading for each one.
    /// </summary>
    /// <remarks>
    /// A setting rather than anything about the view: it holds for every project, and it's saved
    /// with the rest of the view state so a restart keeps it.
    /// </remarks>
    public bool GroupBySection { get; private set; }

    /// <summary>
    /// Turns grouping by section on or off.
    /// </summary>
    /// <remarks>
    /// Republished only when there's already something on screen. On a start this is put back
    /// before the first projection, and there's nothing yet for it to change.
    /// </remarks>
    /// <param name="on">True to group a project's tasks under its sections</param>
    /// <returns>False when it was already that way, so the caller can leave the list alone</returns>
    public bool SetGroupBySection(bool on)
    {
        lock (_publishing)
        {
            if (GroupBySection == on) return false;

            GroupBySection = on;
        }

        if (_projectedFrom is not null) Republish();

        return true;
    }

    /// <summary>Whether the open view is a project with sections, which is where grouping by them shows.</summary>
    public bool CanGroupBySection
    {
        get
        {
            lock (_publishing)
                return _projectedFrom is { } snapshot && SectionsToGroup(snapshot).Count > 0;
        }
    }

    /// <summary>
    /// The sections the open view would be grouped under, in the sidebar's order.
    /// </summary>
    /// <remarks>
    /// None outside a project, though the Inbox counts as one since it can have sections too. None
    /// during a search either, which answers from the whole account with matches rather than with
    /// the project's own outline.
    /// </remarks>
    /// <param name="snapshot">The account as it stands</param>
    /// <returns>The project's sections still in use, or none where the view isn't one project</returns>
    private List<Section> SectionsToGroup(ModelSnapshot snapshot)
    {
        var project = Selection.ProjectId ?? (Selection.View == SmartView.Inbox ? snapshot.InboxProjectId : null);

        if (project is null || Searching) return [];

        return snapshot.Sections
            .Where(s => s.ProjectId == project && !s.IsArchived && s.Id.Length > 0)
            .DistinctBy(s => s.Id)
            // The sidebar's own order, name and all, so two sections a sync has left with the same
            // order come out the same way round under both.
            .OrderBy(s => s.SectionOrder)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Whether the outline is being laid out under a heading for each section.</summary>
    private bool GroupingBySection => GroupBySection && _projectedFrom is { } snapshot && SectionsToGroup(snapshot).Count > 0;

    /// <summary>
    /// A project's tasks under a heading for each of its sections, when that's been asked for.
    /// Every other view, and a project with no sections, is handed back untouched.
    /// </summary>
    /// <remarks>
    /// Laid over whatever order and folding settled on, the way the day headings are: each top-level
    /// task goes under its section's heading with everything nested beneath it, so a sort orders the
    /// tasks within each section and the sections stay in their own order.
    ///
    /// Tasks in no section come first under no heading, which is where Todoist puts them too. Every
    /// section gets its heading even with nothing in it, since that heading is the only place left to
    /// drop a task into it. A finished task keeps to the bottom under no heading, as it does in
    /// Upcoming; one only just ticked off stays where it was until it goes.
    /// </remarks>
    /// <param name="rows">The outline as ordering and folding left it</param>
    /// <returns>The rows to show, headings and all</returns>
    private IReadOnlyList<TaskRow> BySection(IReadOnlyList<TaskRow> rows)
    {
        if (!GroupBySection || _projectedFrom is not { } snapshot) return rows;

        var sections = SectionsToGroup(snapshot);
        if (sections.Count == 0) return rows;

        var under = sections.ToDictionary(s => s.Id, _ => new List<TaskRow>(), StringComparer.Ordinal);
        var loose = new List<TaskRow>();
        var settled = new List<TaskRow>();
        var kept = Kept();

        // Where the rows are going, set by each top-level task for itself and everything after it
        // until the next. A section the project no longer has, archived say, files its tasks with
        // the ones in no section rather than dropping them.
        var into = loose;

        foreach (var row in rows)
        {
            if (row.Depth == 0)
            {
                into = Settled(row, kept) ? settled
                    : row.SectionId is { } section && under.TryGetValue(section, out var heading) ? heading
                    : loose;
            }

            into.Add(row);
        }

        var grouped = new List<TaskRow>(rows.Count + sections.Count);
        grouped.AddRange(loose);

        foreach (var section in sections)
        {
            grouped.Add(SectionRow(section));
            grouped.AddRange(under[section.Id]);
        }

        grouped.AddRange(settled);
        return grouped;
    }

    /// <summary>The row that heads a section's tasks.</summary>
    /// <param name="section">The section being headed</param>
    /// <returns>A row carrying the section's name and id, which is no task</returns>
    private static TaskRow SectionRow(Section section)
        => new(
            $"section:{section.Id}",
            section.Name,
            Priority.P4,
            string.Empty,
            string.Empty,
            [],
            IsHeading: true,
            SectionId: section.Id);

    /// <summary>
    /// The column each view is grouped by, keyed by the view's sidebar key. A view that isn't in
    /// here isn't grouped by any column.
    /// </summary>
    /// <remarks>
    /// One per view rather than one for them all: grouping a project by priority says nothing about
    /// how anyone wants Upcoming laid out. Changed only under <see cref="_publishing"/>, since the
    /// outline is built from it there.
    /// </remarks>
    private readonly Dictionary<string, TaskColumn> _groupBy = new(StringComparer.Ordinal);

    /// <summary>The column the open view is grouped by, or <see cref="TaskColumn.None"/> when it isn't.</summary>
    public TaskColumn GroupedBy
    {
        get
        {
            lock (_publishing)
                return ColumnGroup;
        }
    }

    /// <summary>
    /// The column the open view is grouped by, read under <see cref="_publishing"/>. One saved for
    /// the view that can't group it, Due in Upcoming say, counts as none.
    /// </summary>
    private TaskColumn ColumnGroup
        => _groupBy.TryGetValue(Selection.Key, out var column) && Groupable(column) ? column : TaskColumn.None;

    /// <summary>Whether the open view can be grouped by a column.</summary>
    /// <param name="column">The column</param>
    /// <returns>False for the task's own column, and for Due in Upcoming</returns>
    public bool CanGroupBy(TaskColumn column)
    {
        lock (_publishing)
            return Groupable(column);
    }

    /// <summary>Every column the open view can be grouped by, for the menus.</summary>
    public IReadOnlyCollection<TaskColumn> GroupableColumns
    {
        get
        {
            lock (_publishing)
                return Enum.GetValues<TaskColumn>().Where(Groupable).ToList();
        }
    }

    /// <summary>
    /// Whether a column has anything to group by in the open view.
    /// </summary>
    /// <remarks>
    /// Not the task's own column, where every task would be a group of one. Not Due in Upcoming
    /// either, which is already under a heading for each day, so each day would hold one group.
    /// That goes by the view alone, searching or not: a search there lays the results out flat,
    /// but a grouping chosen then is saved for Upcoming, and would do nothing once it ended.
    /// </remarks>
    /// <param name="column">The column</param>
    /// <returns>True when it can be grouped by</returns>
    private bool Groupable(TaskColumn column) => column switch
    {
        TaskColumn.Priority or TaskColumn.Project or TaskColumn.Deadline or TaskColumn.Labels => true,
        TaskColumn.Due => Selection.View != SmartView.Upcoming,
        _ => false,
    };

    /// <summary>
    /// Groups the open view by a column, or stops grouping it when it's already grouped by that
    /// one.
    /// </summary>
    /// <remarks>
    /// What clicking a column's entry does. It's ticked while the view is grouped by it, and
    /// clicking a ticked entry takes the tick off.
    /// </remarks>
    /// <param name="column">The column</param>
    /// <returns>False when nothing changed, as for <see cref="GroupBy"/></returns>
    public bool ToggleGroupBy(TaskColumn column)
    {
        lock (_publishing)
        {
            if (column != TaskColumn.None && ColumnGroup == column) column = TaskColumn.None;
        }

        return GroupBy(column);
    }

    /// <summary>
    /// Groups the open view by a column, or stops grouping it.
    /// </summary>
    /// <remarks>
    /// Republished only when there's already something on screen, as the section setting is.
    /// </remarks>
    /// <param name="column">The column, or <see cref="TaskColumn.None"/> to stop grouping</param>
    /// <returns>False when it was already that way, or the view can't be grouped by that column</returns>
    public bool GroupBy(TaskColumn column)
    {
        lock (_publishing)
        {
            if (column != TaskColumn.None && !Groupable(column)) return false;

            // None takes away whatever's saved for the view, even a column the view can't be
            // grouped by, so there's always a way back to nothing saved.
            if (column == TaskColumn.None)
            {
                if (!_groupBy.Remove(Selection.Key)) return false;
            }
            else
            {
                if (_groupBy.TryGetValue(Selection.Key, out var saved) && saved == column) return false;

                _groupBy[Selection.Key] = column;
            }
        }

        if (_projectedFrom is not null) Republish();

        return true;
    }

    /// <summary>
    /// Every view grouped by a column, for saving with the rest of the view state.
    /// </summary>
    /// <remarks>
    /// In order of key, so the same groupings come out the same way in a file the user is invited
    /// to open and edit.
    /// </remarks>
    public IReadOnlyDictionary<string, string> GroupedViews
    {
        get
        {
            lock (_publishing)
            {
                return _groupBy
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Value.ToString(), StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Puts back the groupings a previous session left.
    /// </summary>
    /// <remarks>
    /// A column the file names that isn't one, or can never be grouped by, is left out rather than
    /// refused: the file can be edited by hand, and one bad entry shouldn't cost the rest.
    /// </remarks>
    /// <param name="saved">The column each view was grouped by, by its sidebar key</param>
    public void RestoreGroupedViews(IReadOnlyDictionary<string, string> saved)
    {
        lock (_publishing)
        {
            _groupBy.Clear();

            foreach (var (key, name) in saved)
            {
                if (Enum.TryParse<TaskColumn>(name, ignoreCase: true, out var column)
                    && column is TaskColumn.Priority or TaskColumn.Project or TaskColumn.Due or TaskColumn.Deadline or TaskColumn.Labels)
                {
                    _groupBy[key] = column;
                }
            }
        }

        if (_projectedFrom is not null) Republish();
    }

    /// <summary>
    /// The outline with a heading for each value of a column, under whatever headings it already
    /// had.
    /// </summary>
    /// <remarks>
    /// Laid over the day or section headings rather than in place of them: each stretch of tasks
    /// under one of those is grouped on its own, so Upcoming grouped by priority still reads a day
    /// at a time.
    ///
    /// Flat, the way the days are. A sub-task can have a different priority or label from its
    /// parent, and it goes under its own rather than its parent's. A task with several labels goes
    /// under each of them, so it can be on screen more than once. With sub-tasks showing, one that
    /// goes under the same value as its parent stays under the parent.
    ///
    /// Finished work keeps to the bottom under no heading, as it does everywhere else.
    /// </remarks>
    /// <param name="rows">The outline as ordering and the other groupings left it</param>
    /// <param name="column">The column to group by</param>
    /// <returns>The rows to show, headings and all</returns>
    private IReadOnlyList<TaskRow> ByColumn(IReadOnlyList<TaskRow> rows, TaskColumn column)
    {
        if (rows.Count == 0 || _projectedFrom is not { } snapshot) return rows;

        var kept = Kept();
        var nesting = Nesting;
        var grouped = new List<TaskRow>(rows.Count * 2);
        var settled = new List<TaskRow>();
        var stretch = new List<TaskRow>();

        // The heading the stretch is under, or none: a project's tasks in no section come before
        // its first section's heading.
        var scope = string.Empty;

        foreach (var row in rows)
        {
            if (row.IsHeading)
            {
                Flush();
                grouped.Add(row);
                scope = row.Id;
                continue;
            }

            var settling = Settled(row, kept);
            (settling ? settled : stretch).Add(nesting && !settling ? row : row with { Depth = 0, HasChildren = false, Collapsed = false });
        }

        Flush();
        grouped.AddRange(settled);
        return grouped;

        // Under another heading, the column's go one level in, so the two read as a heading and
        // the groups within it. With nothing over them they're not indented.
        void Flush()
        {
            grouped.AddRange(Grouped(stretch, column, scope, scope.Length == 0 ? 0 : 1, snapshot.Today));
            stretch.Clear();
        }
    }

    /// <summary>One value of a column, as a heading to group under.</summary>
    /// <param name="Key">What tells it apart from the column's other values</param>
    /// <param name="Title">What its heading says</param>
    /// <param name="Priority">The priority it stands for, for ordering by</param>
    /// <param name="Day">The day it stands for, for ordering by</param>
    private sealed record GroupValue(string Key, string Title, Priority Priority = Priority.P4, DateOnly? Day = null)
    {
        public List<TaskRow> Rows { get; } = [];
    }

    /// <summary>
    /// One stretch of tasks under a heading for each value of a column, with the tasks that have
    /// none last.
    /// </summary>
    /// <remarks>
    /// The groups come in the column's own order: highest priority first, the earliest day first,
    /// names alphabetically. Sorted by the same column the other way, they turn round with it. Within
    /// each group the tasks are in the order the outline's sorted by, or the account's own.
    /// </remarks>
    /// <param name="tasks">The tasks in the stretch, flat unless the view's showing sub-tasks</param>
    /// <param name="column">The column to group by</param>
    /// <param name="scope">The id of the heading the stretch is under, or empty for none</param>
    /// <param name="depth">How far in the headings sit</param>
    /// <param name="today">Today in the account's timezone, for naming the days</param>
    /// <returns>The headings and the tasks under them</returns>
    private IEnumerable<TaskRow> Grouped(List<TaskRow> tasks, TaskColumn column, string scope, int depth, DateOnly today)
    {
        if (tasks.Count == 0) return [];

        var values = new Dictionary<string, GroupValue>(StringComparer.Ordinal);
        var none = new GroupValue(string.Empty, NoValue(column));

        if (Nesting)
        {
            foreach (var (group, filed) in Filed(tasks, GroupsOf)) group.Rows.AddRange(filed);
        }
        else
        {
            foreach (var task in tasks)
            {
                foreach (var group in GroupsOf(task)) group.Rows.Add(task);
            }

            // A sub-task came in among its siblings, wherever its parent was sorted to.
            if (!Sort.IsDefault)
            {
                var kept = Kept();
                foreach (var group in values.Values.Append(none)) group.Rows.Sort((a, b) => Compare(a, b, kept));
            }
        }

        var ordered = values.Values.ToList();
        ordered.Sort((a, b) => CompareValues(a, b, column));

        if (Sort.Column == column && Sort.Descending) ordered.Reverse();

        var shown = new List<TaskRow>(tasks.Count + ordered.Count + 1);

        foreach (var group in ordered)
        {
            shown.Add(GroupRow($"group:{scope}:{column}:v:{group.Key}", group.Title, depth));
            shown.AddRange(group.Rows);
        }

        if (none.Rows.Count > 0)
        {
            shown.Add(GroupRow($"group:{scope}:{column}:none", none.Title, depth));
            shown.AddRange(none.Rows);
        }

        return shown;

        // The same group each time for the same value, and the one for none when a task hasn't any.
        IEnumerable<GroupValue> GroupsOf(TaskRow task)
        {
            var any = false;

            foreach (var value in ValuesOf(task, column, today))
            {
                if (!values.TryGetValue(value.Key, out var group)) values[value.Key] = group = value;

                any = true;
                yield return group;
            }

            if (!any) yield return none;
        }
    }

    /// <summary>The values a task is grouped under: one, none, or for labels as many as it has.</summary>
    /// <param name="task">The task</param>
    /// <param name="column">The column to group by</param>
    /// <param name="today">Today in the account's timezone, for naming the days</param>
    /// <returns>Each value, fresh, ready to be a group of its own</returns>
    private static IEnumerable<GroupValue> ValuesOf(TaskRow task, TaskColumn column, DateOnly today)
    {
        switch (column)
        {
            case TaskColumn.Priority:
                yield return new GroupValue(
                    ((int)task.Priority).ToString(CultureInfo.InvariantCulture),
                    string.Format(CultureInfo.CurrentCulture, Strings.GroupHeadingPriority, (int)task.Priority),
                    task.Priority);
                break;

            // By id, so two projects of the same name are two groups. Both are headed by name,
            // and come out in the order their ids give, which is the same each time.
            case TaskColumn.Project when task.Project.Length > 0:
                yield return new GroupValue(task.ProjectId ?? task.Project, task.Project);
                break;

            // The day it falls on rather than the words in the column, which for a repeat are
            // "every Monday" and name no day to put it under.
            case TaskColumn.Due when task.DueOn is { } due:
                yield return new GroupValue(due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DateHeading(due, today), Day: due);
                break;

            case TaskColumn.Deadline when task.DeadlineOn is { } deadline:
                yield return new GroupValue(deadline.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DateHeading(deadline, today), Day: deadline);
                break;

            case TaskColumn.Labels:
                foreach (var label in task.Labels.Distinct(StringComparer.Ordinal))
                {
                    yield return new GroupValue(label, label);
                }

                break;
        }
    }

    /// <summary>Which of two values of a column comes first.</summary>
    /// <param name="a">One value</param>
    /// <param name="b">The other</param>
    /// <param name="column">The column they're values of</param>
    /// <returns>Less than nought when <paramref name="a"/> comes first</returns>
    private static int CompareValues(GroupValue a, GroupValue b, TaskColumn column)
    {
        var order = column switch
        {
            TaskColumn.Priority => a.Priority.CompareTo(b.Priority),
            TaskColumn.Due or TaskColumn.Deadline => Nullable.Compare(a.Day, b.Day),
            _ => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase),
        };

        // Two labels can differ only in case, and they'd still be two groups.
        return order != 0 ? order : string.CompareOrdinal(a.Key, b.Key);
    }

    /// <summary>What the heading over the tasks with no value in a column says.</summary>
    /// <param name="column">The column</param>
    /// <returns>"No due date", "No labels" and so on</returns>
    private static string NoValue(TaskColumn column) => column switch
    {
        TaskColumn.Due => Strings.GroupHeadingNoDue,
        TaskColumn.Deadline => Strings.GroupHeadingNoDeadline,
        TaskColumn.Labels => Strings.GroupHeadingNoLabels,
        _ => Strings.GroupHeadingNoProject,
    };

    /// <summary>
    /// A day as a group's heading says it: the date with the weekday after it, the way Upcoming's
    /// days read, and the year only when it isn't this one.
    /// </summary>
    /// <param name="day">The day</param>
    /// <param name="today">Today in the account's timezone</param>
    /// <returns>The heading's words</returns>
    private static string DateHeading(DateOnly day, DateOnly today)
    {
        var culture = CultureInfo.CurrentCulture;
        var named = day == today ? Strings.DayHeadingToday
            : day == today.AddDays(1) ? Strings.DayHeadingTomorrow
            : day.ToString("dddd", culture);
        var date = DisplayDates.SameYear(day, today, culture) ? DisplayDates.DayMonth(day, culture) : DisplayDates.DayMonthYear(day, culture);

        return $"{date} · {named}";
    }

    /// <summary>The row that heads one value of a column's tasks.</summary>
    /// <param name="id">An id no other row has</param>
    /// <param name="title">What it says</param>
    /// <param name="depth">How far in it sits</param>
    /// <returns>A heading row, which is no task</returns>
    private static TaskRow GroupRow(string id, string title, int depth)
        => new(id, title, Priority.P4, string.Empty, string.Empty, [], Depth: depth, IsHeading: true);

    /// <summary>Whether the outline is being laid out under a heading for each day.</summary>
    /// <remarks>
    /// Upcoming alone, and not while searching: a search crosses the whole account and answers
    /// with matches rather than with days, and the matches aren't all due in the week ahead.
    /// </remarks>
    private bool Grouping => Selection.View == SmartView.Upcoming && !Searching;

    /// <summary>
    /// The row that heads a day's tasks.
    /// </summary>
    /// <remarks>
    /// Written in the machine's own culture, as the dates Termyn writes in the due and deadline
    /// columns are. Tomorrow is named rather than given its weekday, since that's how anybody would
    /// say it.
    /// </remarks>
    /// <param name="day">The day being headed</param>
    /// <param name="today">Today in the account's timezone, for naming tomorrow</param>
    /// <returns>A row carrying the heading, which is no task</returns>
    private static TaskRow DayRow(DateOnly day, DateOnly today)
    {
        var named = day == today.AddDays(1)
            ? Strings.DayHeadingTomorrow
            : day.ToString("dddd", CultureInfo.CurrentCulture);

        return new TaskRow(
            $"day:{day:yyyy-MM-dd}",
            $"{DisplayDates.DayMonth(day, CultureInfo.CurrentCulture)} · {named}",
            Priority.P4,
            string.Empty,
            string.Empty,
            [],
            IsHeading: true);
    }

    /// <summary>
    /// Tasks whose sub-tasks are being kept out of sight.
    /// </summary>
    /// <remarks>
    /// Saved with the rest of the view state and put back on the next start, so a list somebody has
    /// arranged stays arranged. It is theirs rather than the account's — nothing here is sent
    /// anywhere, and a task folded on one machine is untouched on another.
    ///
    /// An id stays here after whatever was under it has gone — outdented, or deleted. Nothing reads
    /// it while the row has no children, and if the task is given sub-tasks again they start hidden,
    /// which is the last thing that was asked for.
    ///
    /// Changed only under <see cref="_publishing"/>, for the same reason as the ticked-off tasks:
    /// the outline is built from it there, and that can be a background sync's publish.
    /// </remarks>
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);

    /// <summary>
    /// The folded tasks, for saving alongside the rest of the view state.
    /// </summary>
    /// <remarks>
    /// In order, which a set has none of: what comes out of one is whatever its buckets happen to
    /// hold, and that shifts as ids are added and removed. This is written into a file the user is
    /// invited to open and edit, so the same folds have to come out the same way twice rather than
    /// rearranging themselves on a restart that changed nothing.
    /// </remarks>
    public IReadOnlyList<string> CollapsedTasks
    {
        get
        {
            lock (_publishing)
                return _collapsed.OrderBy(id => id, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// Puts back the folds a previous session left.
    /// </summary>
    /// <remarks>
    /// Assigned rather than added to: this is how the list stood, not something laid on top of how
    /// it stands now. Republished only when there is already something on screen — on a start this
    /// runs before the first projection, and there is nothing yet for it to change.
    /// </remarks>
    /// <param name="ids">The tasks that were folded when the window last closed</param>
    public void RestoreCollapsed(IEnumerable<string> ids)
    {
        var restored = ids.ToList();

        lock (_publishing)
        {
            _collapsed.Clear();
            foreach (var id in restored)
                _collapsed.Add(id);
        }

        if (_projectedFrom is not null)
            Republish();
    }

    /// <summary>Whether this task's sub-tasks are being kept out of sight.</summary>
    /// <param name="id">The task to ask about</param>
    /// <returns>True when its sub-tasks are hidden</returns>
    public bool IsCollapsed(string id)
    {
        lock (_publishing)
            return _collapsed.Contains(id);
    }

    /// <summary>
    /// Hides or shows what is filed under a task.
    /// </summary>
    /// <remarks>
    /// Republished rather than rebuilt: which rows are on screen changes, but they are the rows
    /// already projected — hiding some of them has no business going back to the account for them.
    /// </remarks>
    /// <param name="id">The task whose sub-tasks are being hidden or shown</param>
    /// <param name="collapsed">True to hide them, false to show them again</param>
    /// <returns>False when it was already that way, so the caller can leave the list alone</returns>
    public bool SetCollapsed(string id, bool collapsed)
    {
        lock (_publishing)
        {
            if (!(collapsed ? _collapsed.Add(id) : _collapsed.Remove(id)))
                return false;
        }

        Republish();
        return true;
    }

    /// <summary>
    /// Whether anything on screen could still be folded, or unfolded.
    /// </summary>
    /// <remarks>
    /// Neither is offered where the view is grouped by day or by a column, unless it's showing
    /// sub-tasks: it's laid out flat, so nothing on screen has anything under it, and an entry that
    /// did nothing visible would be worse than one that's plainly unavailable. Nor during a search,
    /// for the same reason: the results are flat, and the rows a fold would act on are the view's,
    /// hidden behind them.
    /// </remarks>
    public bool CanCollapseAll
    {
        get
        {
            lock (_publishing)
                return Foldable && _unfolded.Any(r => r.HasChildren && !_collapsed.Contains(r.Id));
        }
    }

    /// <inheritdoc cref="CanCollapseAll" />
    public bool CanExpandAll
    {
        get
        {
            lock (_publishing)
                return Foldable && _unfolded.Any(r => r.HasChildren && _collapsed.Contains(r.Id));
        }
    }

    /// <summary>Whether the rows on screen are the view's outline, which folding acts on.</summary>
    private bool Foldable => Nesting || (!Grouping && !Searching && ColumnGroup == TaskColumn.None);

    /// <summary>
    /// Folds, or unfolds, every task in the view that has anything under it.
    /// </summary>
    /// <remarks>
    /// The view and nothing beyond it. Folds in projects that aren't open are left exactly as they
    /// were: what is on screen is what was asked about, and a list nobody is looking at has no
    /// business being rearranged by a menu entry aimed at this one.
    ///
    /// Every depth at once, which is what makes it recursive: the rows it walks are the whole
    /// outline for the view, folded or not, so a task three levels down is as reachable as one at
    /// the top. Only the ones with something under them are touched, so unfolding doesn't sweep up
    /// a task whose sub-tasks aren't in this view to be shown.
    /// </remarks>
    /// <param name="collapsed">True to fold them all away, false to open them all up</param>
    /// <returns>False when they were all that way already, so the caller can leave the list alone</returns>
    public bool FoldAll(bool collapsed)
    {
        var changed = false;

        lock (_publishing)
        {
            // Nothing on screen to fold. Folding the view hidden behind a search would change a
            // list nobody's looking at, and it would turn up changed when the search was let go.
            if (!Foldable)
                return false;

            foreach (var row in _unfolded.Where(r => r.HasChildren))
            {
                changed |= collapsed ? _collapsed.Add(row.Id) : _collapsed.Remove(row.Id);
            }
        }

        if (changed)
            Republish();

        return changed;
    }

    /// <summary>
    /// The task standing in for one that has gone off the screen with the sub-tasks it was among —
    /// its nearest ancestor that is still on it.
    /// </summary>
    /// <remarks>
    /// For a selection that has just been folded away, or was on a sub-task in a view that's stopped
    /// showing them. Read from the account, since the view may not have the task at all now, against
    /// the rows actually on screen — so the answer is the row the user's task was under, however many
    /// levels up that turns out to be.
    /// </remarks>
    /// <param name="id">A task that was on screen and now isn't</param>
    /// <returns>The nearest ancestor still on screen, or null when there is none</returns>
    public string? NearestShown(string id)
    {
        // Both from the one publish: the sync's can replace either of them in between.
        ModelSnapshot? snapshot;
        IReadOnlyList<TaskRow> rows;
        lock (_publishing)
        {
            snapshot = _projectedFrom;
            rows = Rows;
        }

        if (snapshot is null) return null;

        var shown = rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in snapshot.Items)
        {
            if (item.ParentId is { } above) parents[item.Id] = above;
        }

        // All the way up rather than only to the parent, which can be folded away itself. Each link
        // is taken out as it's followed, so data with a task above itself comes to an end.
        while (parents.Remove(id, out var parent))
        {
            if (shown.Contains(parent)) return parent;

            id = parent;
        }

        return null;
    }

    /// <summary>
    /// Drops the rows sitting under a collapsed one, and marks the collapsed ones as such.
    /// </summary>
    /// <remarks>
    /// One pass, because the rows arrive depth-first: everything under a task follows it and is
    /// deeper than it, so a row is hidden exactly while the last collapsed row above it is still
    /// shallower. Coming back out to that depth ends the stretch.
    ///
    /// A search result is already flat and carries no children, so nothing here finds anything to
    /// hide in one — which is right, since the matches rarely share a parent to be folded into.
    /// </remarks>
    /// <param name="rows">The outline, depth-first</param>
    /// <returns>The rows that should be on screen</returns>
    private IReadOnlyList<TaskRow> Folded(IReadOnlyList<TaskRow> rows)
    {
        if (_collapsed.Count == 0)
            return rows;

        var shown = new List<TaskRow>(rows.Count);

        // The depth of the collapsed row currently being hidden under, or none.
        var under = int.MaxValue;

        foreach (var row in rows)
        {
            if (row.Depth <= under)
                under = int.MaxValue;

            if (row.Depth > under)
                continue;

            var collapsed = row.HasChildren && _collapsed.Contains(row.Id);
            shown.Add(collapsed ? row with { Collapsed = true } : row);

            if (collapsed)
                under = row.Depth;
        }

        return shown;
    }

    /// <summary>
    /// <see cref="Folded"/> for a view showing sub-tasks, where a fold hides only the ones that were
    /// brought in.
    /// </summary>
    /// <remarks>
    /// A task the view picked is always shown. It may have been folded away in its project long ago,
    /// and it's still due today, or still wearing the label. One whose parent is hidden moves out to
    /// sit under the nearest task above it that isn't, and what was brought in with it stays with it.
    /// </remarks>
    /// <param name="rows">The outline, depth-first, headings and all</param>
    /// <returns>The rows that should be on screen</returns>
    private IReadOnlyList<TaskRow> WithoutFoldedSubtasks(IReadOnlyList<TaskRow> rows)
    {
        if (_collapsed.Count == 0) return rows;

        var shown = new List<TaskRow>(rows.Count);

        // The task open at each level: whether what was brought in under it is hidden, and the depth
        // it's shown at. A hidden one has the depth of the nearest shown above it.
        var above = new List<(bool Hides, int Depth)>();

        foreach (var row in rows)
        {
            // Never under a task, though a column's can be indented under a day's. The tasks after it
            // start from the top level again.
            if (row.IsHeading)
            {
                shown.Add(row);
                continue;
            }

            if (above.Count > row.Depth) above.RemoveRange(row.Depth, above.Count - row.Depth);

            var (hides, depth) = above.Count > 0 ? above[^1] : (false, -1);

            if (row.BroughtIn && hides)
            {
                above.Add((true, depth));
                continue;
            }

            var collapsed = row.HasChildren && _collapsed.Contains(row.Id);
            shown.Add(row with { Depth = depth + 1, Collapsed = collapsed });
            above.Add((collapsed, depth + 1));
        }

        return shown;
    }

    /// <summary>How the outline is ordered. The account's own order until a column is clicked.</summary>
    public TaskSort Sort { get; private set; } = TaskSort.Default;

    /// <summary>
    /// Orders the outline by a column, turning it round if it is already the one in use.
    /// </summary>
    /// <remarks>
    /// Republished rather than rebuilt: the rows are the same rows, only in a different order, and
    /// a click on a header has no business going back to the model for them.
    /// </remarks>
    public void SortBy(TaskColumn column)
    {
        lock (_publishing)
            Sort = Sort.Clicked(column);

        Republish();
    }

    /// <summary>
    /// Orders the outline exactly as asked: by a column pointing one way, or in the account's own
    /// order.
    /// </summary>
    /// <remarks>
    /// For a menu that names the direction outright — the Mac's Sort By, with Ascending and
    /// Descending under the columns — where a header click only ever turns the current one round.
    /// No column is the account's order whichever way it's said to point, so the two can't come out
    /// as different orders that look the same.
    /// </remarks>
    /// <param name="sort">The order wanted</param>
    /// <returns>False when the outline was already in it, so the caller can leave things be.</returns>
    public bool SortBy(TaskSort sort)
    {
        var wanted = sort.IsDefault ? TaskSort.Default : sort;

        lock (_publishing)
        {
            if (wanted == Sort)
                return false;

            Sort = wanted;
        }

        Republish();
        return true;
    }

    /// <summary>Puts the outline back into the account's own order.</summary>
    /// <returns>False when it was already in it, so the caller can leave things be.</returns>
    public bool ClearSort()
    {
        lock (_publishing)
        {
            if (Sort.IsDefault)
                return false;

            Sort = TaskSort.Default;
        }

        Republish();
        return true;
    }

    /// <summary>
    /// Puts the rows in the order the user asked for.
    /// </summary>
    /// <remarks>
    /// A sort reorders each set of siblings and leaves the nesting alone: the top level is put in
    /// order, and the tasks under each of those are put in order beneath it. A sub-task belongs to
    /// the task above it whatever column the list is sorted by, so it travels with its parent
    /// rather than being ranked against the whole account.
    /// </remarks>
    private IReadOnlyList<TaskRow> Ordered(IReadOnlyList<TaskRow> rows)
    {
        if (Sort.IsDefault)
            return rows;

        var ordered = new List<TaskRow>(rows.Count);
        var kept = Kept();
        Emit(Nest(rows));
        return ordered;

        void Emit(List<Node> siblings)
        {
            siblings.Sort((a, b) => Compare(a.Row, b.Row, kept));

            foreach (var node in siblings)
            {
                ordered.Add(node.Row);
                Emit(node.Children);
            }
        }
    }

    /// <summary>Which of two rows comes first in the order the user asked for.</summary>
    /// <param name="a">One row</param>
    /// <param name="b">The other</param>
    /// <param name="kept">What's being kept where it was, from <see cref="Kept"/></param>
    /// <returns>Less than nought when <paramref name="a"/> comes first</returns>
    private int Compare(TaskRow a, TaskRow b, HashSet<string> kept)
    {
        // Completed rows keep to the bottom whatever the column. Their place stopped meaning
        // anything when they were ticked off, and sorting by priority is not a request to have
        // last month's finished work back among this week's. One ticked off a moment ago holds
        // its place until it goes.
        if (Settled(a, kept) != Settled(b, kept)) return Settled(a, kept) ? 1 : -1;

        // An empty cell goes to the bottom whichever way the column points: blank is not the
        // smallest value in the column, it is the absence of one.
        if (Blank(a) != Blank(b)) return Blank(a) ? 1 : -1;

        var order = Sort.Descending ? -Key(a, b) : Key(a, b);
        if (order != 0) return order;

        // Ties read alphabetically, then by id so the same list comes out the same way twice.
        var content = string.Compare(a.Content, b.Content, StringComparison.CurrentCultureIgnoreCase);
        return content != 0 ? content : string.CompareOrdinal(a.Id, b.Id);

        int Key(TaskRow a, TaskRow b) => Sort.Column switch
        {
            TaskColumn.Content => string.Compare(a.Content, b.Content, StringComparison.CurrentCultureIgnoreCase),
            TaskColumn.Priority => a.Priority.CompareTo(b.Priority),
            TaskColumn.Project => string.Compare(a.Project, b.Project, StringComparison.CurrentCultureIgnoreCase),
            TaskColumn.Due => Nullable.Compare(a.DueOn, b.DueOn),
            TaskColumn.Deadline => Nullable.Compare(a.DeadlineOn, b.DeadlineOn),
            TaskColumn.Labels => string.Compare(LabelKey(a), LabelKey(b), StringComparison.CurrentCultureIgnoreCase),
            TaskColumn.Section => string.Compare(a.Section, b.Section, StringComparison.CurrentCultureIgnoreCase),

            // By the moment rather than the day the column shows, so a day's tasks keep the order
            // they were added or ticked off in.
            TaskColumn.Created => Nullable.Compare(a.CreatedAt, b.CreatedAt),
            TaskColumn.Completed => Nullable.Compare(a.CompletedAt, b.CompletedAt),
            _ => 0,
        };

        bool Blank(TaskRow row) => Sort.Column switch
        {
            TaskColumn.Project => row.Project.Length == 0,
            TaskColumn.Section => row.Section.Length == 0,

            // Undated is not "furthest away" — it isn't on the calendar at all. The same goes for a
            // task nobody has given a deadline: it isn't the most distant one, it hasn't got one.
            TaskColumn.Due => row.DueOn is null,
            TaskColumn.Deadline => row.DeadlineOn is null,

            TaskColumn.Labels => row.Labels.Count == 0,
            TaskColumn.Created => row.CreatedAt is null,
            TaskColumn.Completed => row.CompletedAt is null,
            _ => false,
        };

        // Ordered by the first label it wears, which is the one the column leads with.
        static string LabelKey(TaskRow row) => row.Labels.Count == 0 ? string.Empty : row.Labels[0];
    }

    /// <summary>A row with the rows nested under it, while an order is worked out for both.</summary>
    private sealed record Node(TaskRow Row)
    {
        public List<Node> Children { get; } = [];
    }

    /// <summary>
    /// Reads the flattened outline back into the tree it was flattened from.
    /// </summary>
    /// <remarks>
    /// The rows arrive depth-first with an indent level apiece, which is enough to put the nesting
    /// back: a row belongs to the last row above it sitting one level shallower. Done from the rows
    /// rather than by asking the model again, so ordering the list stays a rearrangement of what is
    /// already on screen — a click on a column header has no business going back to the account.
    /// </remarks>
    /// <returns>The top-level rows, each carrying whatever is nested under it</returns>
    private static List<Node> Nest(IReadOnlyList<TaskRow> rows)
    {
        var roots = new List<Node>();

        // The row currently open at each level, so a row can find the one it belongs to.
        var open = new List<Node>();

        foreach (var row in rows)
        {
            var node = new Node(row);
            var depth = row.Depth;

            if (depth > 0 && depth <= open.Count)
            {
                open[depth - 1].Children.Add(node);
            }
            else
            {
                // Nothing above it to belong to — an indent the projection wouldn't produce, and a
                // row of its own if it ever did.
                roots.Add(node);
                depth = 0;
            }

            open.RemoveRange(depth, open.Count - depth);
            open.Add(node);
        }

        return roots;
    }

    /// <summary>
    /// Every task as rows, for search. Search runs over everything loaded rather than just the view
    /// in front of you — otherwise Ctrl+F from Today silently misses most of the account — but it
    /// costs a full projection, so it waits until something is actually typed.
    /// </summary>
    private IReadOnlyList<TaskRow> Searchable()
        => _searchableRows ??= _projectedFrom is { } snapshot ? BuildOutline(snapshot, scoped: false) : [];

    /// <summary>How many of the rows on show are tasks, which is what the status bar counts.</summary>
    /// <remarks>
    /// A task is counted once however many times it's shown. Only grouping by label shows one more
    /// than once, so the others are counted without building a set on every publish.
    /// </remarks>
    private int Counted => ColumnGroup == TaskColumn.Labels
        ? Rows.Where(r => !r.IsHeading).Select(r => r.Id).Distinct(StringComparer.Ordinal).Count()
        : Rows.Count(r => !r.IsHeading);

    /// <summary>The whole status line: what is on screen, then where the sync loop stands.</summary>
    private string ComposeStatus(int pending, int failed)
    {
        SyncStatus = BuildSyncStatus(pending, failed);

        return string.Join(" · ",
            new[]
            {
                // The days' headings are furniture rather than work, so they aren't counted.
                Plurals.Format(Strings.ResourceManager, nameof(Strings.StatusTasks_Other), Counted),

                // Said while the row is still there, which is the moment it's any use: a task
                // ticked off by mistake is one keystroke from coming back, and this is where the
                // app says what's going on.
                _ticked.Count > 0 ? string.Format(CultureInfo.CurrentCulture, Strings.StatusTickedOff, _shortcutText(AppCommand.Undo)) : null,

                CompletedTruncated ? Strings.StatusCompletedTruncated : null,
                SyncStatus.Describe(),
            }.Where(s => s is not null));
    }

    private SyncStatus BuildSyncStatus(int pending, int failed)
    {
        var now = _clock.UtcNow;

        // The states are mutually exclusive and ordered by what the user can do about them: a
        // rejected token needs attention whatever else is true, and a sync in flight is the most
        // recent thing that happened.
        if (ReconnectNeeded)
            return new SyncStatus(SyncState.ReconnectNeeded, null, null, pending, failed);

        // Ahead of syncing, or each retry would flash "Syncing…" over it every few seconds.
        if (_waitingForToken) return new SyncStatus(SyncState.WaitingForToken, null, null, pending, failed);

        if (_syncing)
            return new SyncStatus(SyncState.Syncing, null, null, pending, failed);

        if (_pausedUntil is { } until && until > now)
            return new SyncStatus(SyncState.Paused, null, until - now, pending, failed);

        if (IsOffline)
            return new SyncStatus(_refused ? SyncState.Refused : SyncState.Offline, null, null, pending, failed);

        return _lastSyncedAt is { } synced
            ? new SyncStatus(SyncState.Synced, now - synced, null, pending, failed)
            : new SyncStatus(SyncState.Never, null, null, pending, failed);
    }

    /// <summary>
    /// Refreshes the status line alone, leaving the rows exactly as they are — and leaving anything
    /// mid-edit in the view undisturbed, which a full publish would not.
    /// </summary>
    public void PublishStatus()
    {
        lock (_publishing)
            Status = ComposeStatus(_engine.PendingCount, _engine.FailedCount);

        StatusChanged?.Invoke();
    }

    // ---- Command palette -------------------------------------------------------------------------

    /// <summary>
    /// The palette's entries, ranked against what has been typed. Actions come before places when
    /// nothing has been typed, since an empty palette is being browsed rather than searched.
    /// </summary>
    public IReadOnlyList<PaletteEntry> Palette(string? query)
        => Fuzzy.Rank(PaletteEntries(), query);

    /// <summary>
    /// The actions the palette offers, named by the same catalogue the menus read from — so an
    /// action renamed in one place is renamed in all of them.
    /// </summary>
    private static readonly AppCommand[] PaletteActions =
    [
        AppCommand.NewTask,
        AppCommand.NewProject,
        AppCommand.NewSection,
        AppCommand.SyncNow,
        AppCommand.ToggleCompleted,
        AppCommand.ToggleSubtasks,
        AppCommand.GroupBySection,
        AppCommand.Undo,
        AppCommand.Redo,
        AppCommand.Settings,
        AppCommand.CheckForUpdates,
        AppCommand.About,
        AppCommand.Reconnect,
        AppCommand.SignOut,
    ];

    private IEnumerable<PaletteEntry> PaletteEntries()
    {
        // Only what the presenter itself knows. The palette lists an action whether or not it can
        // be run right now — typing "undo" and finding nothing there reads as a missing feature,
        // where running it and being told there is nothing to undo does not.
        var context = new CommandContext(
            ShowingCompleted: ShowingCompleted,
            CanUndo: CanUndo,
            CanRedo: CanRedo,
            ReconnectNeeded: ReconnectNeeded,
            GroupingBySection: GroupBySection,
            CanGroupBySection: CanGroupBySection,
            GroupedBy: GroupedBy,
            Groupable: GroupableColumns,
            ShowingSubtasks: ShowingSubtasks,
            CanShowSubtasks: CanShowSubtasks);

        foreach (var command in PaletteActions)
        {
            // Both halves of the same answer: what it is called, and whether it is on. The palette
            // has no tick to draw the second one with, so the row carries it and marks itself.
            var state = Presentation.Commands.StateOf(command, context);
            yield return new PaletteEntry(PaletteKind.Action, state.Label, Strings.PaletteHintAction, Command: command, Checked: state.Checked);
        }

        // Built from the sidebar rather than the model, so the palette reaches exactly what the tree
        // does — same names, same order, and nothing archived or unaddressable.
        foreach (var node in Sidebar)
        {
            var entry = node.Kind switch
            {
                SidebarKind.SmartView when node.View is { } view
                    => new PaletteEntry(PaletteKind.SmartView, node.Label, Strings.PaletteHintView, ViewSelection.Of(view)),
                SidebarKind.Project
                    => new PaletteEntry(PaletteKind.Project, node.Label, Strings.PaletteHintProject, ViewSelection.OfProject(node.Id)),
                SidebarKind.Section
                    => new PaletteEntry(PaletteKind.Section, node.Label, Strings.PaletteHintSection, ViewSelection.OfSection(node.Id)),
                SidebarKind.Label
                    => new PaletteEntry(PaletteKind.Label, node.Label, Strings.PaletteHintLabel, ViewSelection.OfLabel(node.Id)),
                SidebarKind.Filter
                    => new PaletteEntry(PaletteKind.Filter, node.Label, Strings.PaletteHintFilter, ViewSelection.OfFilter(node.Id)),
                SidebarKind.WorkspaceFilter
                    => new PaletteEntry(
                        PaletteKind.Filter,
                        node.Label,
                        string.Format(CultureInfo.CurrentCulture, Strings.PaletteHintWorkspaceFilter, node.Team),
                        ViewSelection.OfWorkspaceFilter(node.Id)),
                _ => null,
            };

            // A favourited project is in the sidebar twice; the palette lists it once.
            if (entry is not null && node.Key == SidebarKeys.For(node.Kind, node.Id))
                yield return entry;
        }
    }
}
