using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Capture;
using Termyn.Core.Logging;
using Termyn.Core.Model;
using Termyn.Core.Platform;

namespace Termyn.Core.Sync;

/// <summary>A consistent view of the model, taken while the engine is locked.</summary>
/// <param name="Closing">
/// The tasks with a close queued that the server hasn't taken yet. A recurring task among them is
/// waiting to hear its next date, and nothing else about it changes until it does
/// </param>
public sealed record ModelSnapshot(
    IReadOnlyList<TaskItem> Items,
    IReadOnlyList<Project> Projects,
    IReadOnlyList<Workspace> Workspaces,
    IReadOnlyList<Folder> Folders,
    IReadOnlyList<Section> Sections,
    IReadOnlyList<Label> Labels,
    IReadOnlyList<Filter> Filters,
    IReadOnlyList<Filter> WorkspaceFilters,
    IReadOnlyList<Reminder> Reminders,
    PlanLimits? PlanLimits,
    DateOnly Today,
    TimeZoneInfo TimeZone,
    string? UserId,
    DayOfWeek? NextWeek,
    int PendingCount,
    int FailedCount,
    IReadOnlyList<TaskItem> CompletedItems,
    IReadOnlyDictionary<string, int> CommentCounts,
    IReadOnlySet<string> Closing)
{
    /// <summary>The Inbox, which tasks fall back to when they name no project.</summary>
    public string? InboxProjectId => Projects.FirstOrDefault(p => p.IsInboxProject)?.Id;

    /// <summary>
    /// Whether the account may set reminders. Not knowing counts as not allowed — offering it and
    /// having the server refuse the save is the one thing the reminder UI must not do.
    /// </summary>
    public bool RemindersAvailable => PlanLimits?.Reminders == true;
}

/// <summary>
/// Owns the offline-first sync loop: loads the snapshot, performs incremental sync, reconciles
/// server changes (upserts, tombstones, temp-id remapping) against optimistic local writes held in
/// a durable outbox, and flushes those writes as field-level commands.
/// </summary>
/// <remarks>
/// All model and store access is serialised on a single gate, so UI-thread work and the background
/// sync worker cannot race. Only the network call happens outside the gate; readers go through
/// <see cref="Snapshot"/> or one of the narrow lookups.
/// </remarks>
public sealed class SyncEngine
{
    private const int MaxCommandsPerSync = 100;
    /// <summary>How many presses of Ctrl+Z the undo stack holds.</summary>
    /// <remarks>
    /// A hundred, from fifty, once edits went on it as well. Each is a few hundred bytes, and a
    /// morning of setting dates shouldn't push the undo of a delete off the bottom.
    /// </remarks>
    private const int MaxUndoDepth = 100;

    /// <summary>Marker for a destructive write that cannot be reversed.</summary>
    private const string UndoBarrier = "__barrier";

    /// <summary>
    /// Marks, in what it recorded before it, an edit an undo made. After a restart the undo stack is
    /// rebuilt from the queue, and without this an undo waiting there would look like any other edit
    /// and Ctrl+Z would take it back.
    /// </summary>
    private const string UndoMark = "termyn_undo";

    /// <summary>
    /// Marks, in what it recorded before it, an edit made in one press with others, naming the
    /// press. After a restart the undo stack is rebuilt from the queue, and edits made together go
    /// back on it as one: a repeat's words and the date set after them, or a batch of tasks.
    /// </summary>
    private const string PressMark = "termyn_press";

    /// <summary>
    /// Holds, in what an edit that wrote labels recorded before it, the id of each label it named
    /// that was the account's own. The label can be renamed or deleted while the edit waits, and
    /// the id is what tells undo which it was after a restart.
    /// </summary>
    private const string LabelIdsMark = "termyn_label_ids";

    /// <summary>
    /// Command argument fields that carry a resource id: a command's own target, plus every field
    /// that points at another resource. Derived from one list so a new reference field can't be
    /// added to the model and forgotten here, which leaves commands holding dead temporary ids.
    /// </summary>
    private static readonly string[] IdKeys = ["id", .. TodoistModel.ReferenceKeys];

    /// <summary>
    /// What a move changes on the task it names: where it's filed and its place there.
    /// </summary>
    private static readonly string[] MovedFields = ["project_id", "section_id", "parent_id", "child_order"];

    /// <summary>
    /// What a move changes on the sub-tasks it carries. They follow it into its project and
    /// section, and stay under the same parent in the same place.
    /// </summary>
    private static readonly string[] CarriedFields = ["project_id", "section_id"];

    private readonly object _gate = new();
    private readonly ITodoistApi _api;
    private readonly ISnapshotStore _store;
    private readonly ISecretStore _secrets;
    private readonly IClock _clock;
    private readonly int _attemptCeiling;
    private readonly List<OutboxCommand> _outbox = [];

    /// <summary>
    /// The writes waiting on each resource, oldest first, with the fields each wrote, while a round
    /// of results is settled.
    /// </summary>
    /// <remarks>
    /// Built the first time in a round that a write lands with an earlier one still waiting, so
    /// each that lands reads only the writes to what it wrote rather than the whole queue. Dropped
    /// when the round's done and whenever a write's queued, which it wouldn't hold. One settled
    /// since it was built stays in it and is passed over where it's read.
    /// </remarks>
    private Dictionary<ResourceKey, List<(OutboxCommand Write, IReadOnlyList<string> Fields)>>? _writesTo;

    /// <summary>What each queued write wrote, as <see cref="WrittenTo"/> last read it.</summary>
    private readonly ConditionalWeakTable<OutboxCommand, WrittenRead> _written = new();

    /// <summary>The ids each queued write's arguments name, as <see cref="IdsIn"/> last read them.</summary>
    private readonly ConditionalWeakTable<OutboxCommand, ArgsIds> _argsIds = new();

    /// <summary>
    /// Deletions the server reported while the resource still had an un-acked local write. Tombstones
    /// arrive once, so they are held here and applied as soon as the blocking command clears.
    /// </summary>
    private readonly List<ResourceKey> _deferredDeletes = [];

    /// <summary>
    /// Uploads to delete once Todoist has accepted the comment change that let go of them, by address.
    /// </summary>
    /// <remarks>
    /// Todoist has no command for deleting an upload, so it can't wait in the outbox, and deleting one
    /// can't be undone. Deleted any sooner, a change that was then refused would put back an
    /// attachment whose file had gone. Kept in the store too, so a restart doesn't forget one.
    /// </remarks>
    private readonly Dictionary<string, HeldUpload> _heldUploads = new(StringComparer.Ordinal);

    /// <summary>What <see cref="_heldUploads"/> is filed under in the store. Not one of Todoist's own types.</summary>
    private const string HeldUploadType = "termyn_held_upload";

    /// <summary>An upload waiting to be deleted.</summary>
    /// <param name="Write">The uuid of the comment change it's waiting on</param>
    /// <param name="Accepted">Whether Todoist has accepted that change, so the upload can go</param>
    /// <param name="Tries">How many times deleting it has failed since Termyn started</param>
    /// <param name="RetryAt">When to try again, or null when it can be tried at once</param>
    /// <remarks>
    /// The tries and the wait aren't stored, as <see cref="OutboxCommand.RetryAt"/> isn't. A restart
    /// tries again straight away, which is one try sooner than it would have been and no more.
    /// </remarks>
    private sealed record HeldUpload(string Write, bool Accepted, int Tries = 0, DateTimeOffset? RetryAt = null)
    {
        public StoredResource ToStored(string url) => new(
            HeldUploadType,
            url,
            new JsonObject { ["write"] = Write, ["accepted"] = Accepted }.ToJsonString());
    }

    /// <summary>
    /// Completed tasks fetched on demand, keyed by id. Held only for as long as the user is looking
    /// at them: incremental sync never mentions completed tasks, so there would be nothing to tell
    /// this copy when it went stale, and nothing to tombstone it when the task was deleted.
    /// </summary>
    private readonly Dictionary<string, JsonObject> _completed = new(StringComparer.Ordinal);

    /// <summary>Uuids of the writes <see cref="Undo()"/> can reverse, most recent last.</summary>
    private readonly List<string> _undoStack = [];

    /// <summary>What each undoable write did, so it can still be reversed after the server acks it.</summary>
    private readonly Dictionary<string, UndoableWrite> _undoable = [];

    /// <summary>
    /// Which batch each write on the undo stack was made in, by the write's uuid. A write made on
    /// its own is a batch of one and has no entry here.
    /// </summary>
    /// <remarks>
    /// Tasks ticked off or deleted together come back together: one Ctrl+Z for the lot, the way they
    /// went. The stack itself still holds one entry per write, since everything that finds a write
    /// on it — a reopen looking for its close, a temporary id being promoted — asks per write.
    ///
    /// Held in memory only. The stack is rebuilt from the outbox after a restart, where only edits
    /// say which press they were made in, so other writes still queued then come back one task per
    /// Ctrl+Z.
    /// </remarks>
    private readonly Dictionary<string, string> _undoBatch = new(StringComparer.Ordinal);

    /// <summary>The batch the writes being made now belong to, or null outside one.</summary>
    private string? _batch;

    /// <summary>
    /// What each <see cref="Undo()"/> took back, most recent last, so <see cref="Redo()"/> can do it
    /// again. One entry per press, its steps in the order they were first done.
    /// </summary>
    /// <remarks>
    /// Held in memory only, like the batches, and emptied by any new write: redoing a delete over
    /// an edit made since would be doing something the user never did in that order.
    /// </remarks>
    private readonly List<List<RedoStep>> _redoStack = [];

    /// <summary>
    /// Set while the writes being made are an undo or a redo, or the sync's own, so they don't
    /// empty <see cref="_redoStack"/> the way a write the user makes does.
    /// </summary>
    private bool _keepingRedo;

    /// <summary>Bumped whenever the cache is wiped, so an in-flight response can't repopulate it.</summary>
    private int _generation;

    /// <summary>See <see cref="AwaitingToken"/>.</summary>
    private bool _awaitingToken;

    /// <summary>What one write on the undo stack did.</summary>
    /// <param name="Type">The command, or <see cref="UndoBarrier"/></param>
    /// <param name="Id">What it acted on</param>
    /// <param name="PriorJson">
    /// What it acted on as it was before. For an edit, only the fields it changed, as
    /// <see cref="EditedFields.Take"/> takes them
    /// </param>
    /// <param name="WrittenJson">For an edit, the fields it changed and what it set them to. Null for anything else</param>
    private sealed record UndoableWrite(string Type, string Id, string? PriorJson, string? WrittenJson = null);

    /// <summary>One write an undo took back, to be made again: the command it was and what it named.</summary>
    /// <param name="Type">The command, such as <c>item_close</c> or <c>project_delete</c></param>
    /// <param name="Id">What it acted on, under the id it has after the undo</param>
    /// <param name="FromJson">For an edit, its fields as the undo left them</param>
    /// <param name="ToJson">For an edit, its fields as the undo found them, which is what a redo goes back to</param>
    private sealed record RedoStep(string Type, string Id, string? FromJson = null, string? ToJson = null);

    /// <param name="log">
    /// Where to write down what went wrong, or null to write nothing down. Ids and counts only —
    /// nothing here ever logs what a task says (<see cref="ILog"/>)
    /// </param>
    public SyncEngine(ITodoistApi api, ISnapshotStore store, ISecretStore secrets, IClock? clock = null, int attemptCeiling = 5, ILog? log = null)
    {
        _api = api;
        _store = store;
        _secrets = secrets;
        _clock = clock ?? new SystemClock();
        _attemptCeiling = attemptCeiling;
        _log = log;
    }

    private readonly ILog? _log;

    /// <summary>The raw model. Only touch this while holding the gate — readers want <see cref="Snapshot"/>.</summary>
    private TodoistModel Model { get; } = new();

    /// <summary>
    /// The temporary ids this engine has handed out, and what the server has since called them.
    /// </summary>
    /// <remarks>
    /// A task created here is named by us until a sync gets the server's name for it, and that name
    /// is what callers are holding in the meantime — the description box has it, the outline has
    /// it, an open dialog has it. Renaming the resource and forgetting the old name would leave
    /// every one of them pointing at nothing, and an edit arriving against one would find no such
    /// task and be dropped without a word. So the old name goes on answering.
    /// </remarks>
    private readonly Dictionary<string, string> _promoted = [];

    /// <summary>The order they were promoted in, so the oldest can go when there are too many.</summary>
    private readonly Queue<string> _promotedOrder = new();

    /// <summary>
    /// How many promotions are remembered.
    /// </summary>
    /// <remarks>
    /// Generous, because what is being held is a handful of bytes and what it buys is somebody's
    /// typing. Bounded all the same: this process lives in the tray for weeks and every task anyone
    /// creates adds one.
    /// </remarks>
    private const int MaxPromoted = 4096;

    /// <summary>The token the next incremental sync will use.</summary>
    public string SyncToken
    {
        get { lock (_gate) return Model.SyncToken; }
    }

    /// <summary>Returns a copy of a resource's raw JSON, or null if it isn't held.</summary>
    public JsonObject? RawResource(string type, string id)
    {
        lock (_gate) return Model.Get(type, id)?.DeepClone().AsObject();
    }

    /// <summary>
    /// Finds a project by name. A narrow lookup rather than a full <see cref="Snapshot"/>, because
    /// the capture preview runs this on every keystroke.
    /// </summary>
    public IReadOnlyList<Project> FindProjectsByName(string name)
    {
        lock (_gate)
            return Model.Projects()
                .Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    /// <summary>
    /// Finds the sections matching a name, optionally within one project. Section names are only
    /// unique inside a project, so the caller decides what to do when more than one comes back.
    /// </summary>
    public IReadOnlyList<Section> FindSectionsByName(string name, string? projectId)
    {
        lock (_gate)
            return Model.Sections()
                .Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                .Where(s => projectId is null || s.ProjectId == projectId)
                .ToList();
    }

    /// <summary>
    /// Today in the account's own timezone.
    /// </summary>
    /// <remarks>
    /// Its own reader rather than a field off <see cref="Snapshot"/>, which parses every task's
    /// JSON and counts the queue to build what it returns. That's the right price for a publish and
    /// far too much for a window asking which day to open a calendar on.
    /// </remarks>
    public DateOnly Today
    {
        get
        {
            lock (_gate)
                return DayIn(Projections.ToTimeZone(Model.Get(ResourceType.User, ResourceType.User)));
        }
    }

    /// <summary>
    /// What the account says about reading a typed date.
    /// </summary>
    /// <remarks>
    /// Its own reader for the same reason as <see cref="Today"/>: a date box reads what's typed on
    /// every keystroke, and a snapshot per keystroke would parse every task in the account each time.
    /// </remarks>
    public DateSettings DateSettings
    {
        get
        {
            lock (_gate)
                return Projections.ToDateSettings(Model.Get(ResourceType.User, ResourceType.User));
        }
    }

    /// <summary>The day it is in a given zone, by this engine's clock.</summary>
    /// <param name="zone">The timezone to read the day in</param>
    /// <returns>Today, as that zone has it</returns>
    private DateOnly DayIn(TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.UtcNow, zone).DateTime);

    /// <summary>Takes a consistent view of the model and queue depths.</summary>
    public ModelSnapshot Snapshot()
    {
        lock (_gate)
        {
            var user = Model.Get(ResourceType.User, ResourceType.User);
            var zone = Projections.ToTimeZone(user);

            // Projected once and shared with the completed list. Reading the items twice meant
            // parsing every task's JSON twice on every publish, and a publish happens on every
            // keystroke, every write and every sync.
            var items = Model.Items().ToList();

            return new ModelSnapshot(
                items,
                Model.Projects().ToList(),
                Model.Workspaces().ToList(),
                Model.Folders().ToList(),
                Model.Sections().ToList(),
                Model.Labels().ToList(),
                Model.Filters().ToList(),
                Model.WorkspaceFilters().ToList(),
                Model.Reminders().ToList(),
                Model.PlanLimits(),
                DayIn(zone),
                zone,
                Projections.ToUserId(user),
                Projections.ToNextWeek(user),
                _outbox.Count(c => c.State == OutboxState.Pending),
                _outbox.Count(c => c.State == OutboxState.Failed),
                CompletedItems(items),
                Model.CommentCounts(),
                PendingCloses());
        }
    }

    /// <summary>
    /// Every completed task known: the ones the model still holds — a task ticked off here stays in
    /// the model, flagged — plus the ones fetched on demand. The model's copy wins where both have
    /// one, since only it has the local writes applied.
    /// </summary>
    private List<TaskItem> CompletedItems(List<TaskItem> all)
    {
        // Nothing fetched, so the completed set is whatever the model itself is holding.
        if (_completed.Count == 0)
            return all.Where(i => i.Completed).ToList();

        var items = all.Where(i => i.Completed).ToList();

        // Every id the model holds, not just the completed ones: a fetched task the model has as
        // active was reopened since the fetch, and must not come back under its old state.
        var known = all.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var (id, json) in _completed)
            if (!known.Contains(id))
                items.Add(Projections.ToTaskItem(json));

        return items;
    }

    public int PendingCount
    {
        get { lock (_gate) return _outbox.Count(c => c.State == OutboxState.Pending); }
    }

    public int FailedCount
    {
        get { lock (_gate) return _outbox.Count(c => c.State == OutboxState.Failed); }
    }

    /// <summary>
    /// Whether a queued write is ready to go now, so whatever drives the loop knows to come straight
    /// back rather than waiting for its clock.
    /// </summary>
    /// <remarks>
    /// Not the same as <see cref="PendingCount"/> being above nought. A write the server refused for
    /// now, or didn't answer, is left a while before it goes again, and coming straight back for it
    /// was what spent all its attempts in a few seconds.
    /// </remarks>
    public bool WritesDue
    {
        get { lock (_gate) return Due().Count > 0; }
    }

    /// <summary>
    /// The queued writes that may go now, in the order they were made. Called with the lock held.
    /// </summary>
    /// <remarks>
    /// A write being left a while holds back only what builds on it: anything naming a resource it
    /// writes or creates, and in turn anything naming theirs. One sent ahead of a write it builds on
    /// would be refused for naming something that isn't there yet, or would land under the held
    /// one and be undone by it. Everything else goes, so one stubborn write can't keep every later
    /// edit to unrelated tasks waiting behind it.
    /// </remarks>
    private List<OutboxCommand> Due()
    {
        var now = _clock.UtcNow;
        var held = new HashSet<string>(StringComparer.Ordinal);
        var due = new List<OutboxCommand>();

        foreach (var c in _outbox)
        {
            if (c.State != OutboxState.Pending)
                continue;

            if ((c.RetryAt is { } at && at > now) || (held.Count > 0 && ReferencesAny(c, held)))
            {
                held.UnionWith(Writes(c));
                continue;
            }

            due.Add(c);
        }

        return due;
    }

    /// <summary>The resources a queued write changes or creates, by id.</summary>
    private IEnumerable<string> Writes(OutboxCommand cmd)
    {
        if (cmd.TempId is { } temp)
            yield return temp;

        var read = IdsIn(cmd);
        if (read.Id is { } id) yield return id;

        foreach (var (_, placed) in read.Placed)
        {
            yield return placed;
        }
    }

    public IReadOnlyList<OutboxCommand> Outbox
    {
        get { lock (_gate) return _outbox.ToList(); }
    }

    /// <summary>
    /// Whether there's something to undo. Never while <see cref="AwaitingToken"/>: undoing a change
    /// that hasn't been sent drops it from the queue, and the queue is being held as it is.
    /// </summary>
    public bool CanUndo
    {
        get { lock (_gate) return !_awaitingToken && _undoStack.Count > 0; }
    }

    /// <summary>
    /// Whether there's an undo to do again. Never while <see cref="AwaitingToken"/>, since redoing
    /// is writing, and every write is refused then.
    /// </summary>
    public bool CanRedo
    {
        get { lock (_gate) return !_awaitingToken && _redoStack.Count > 0; }
    }

    /// <summary>
    /// True while the account is held without a token that works: the server turned the last one
    /// away, or Termyn has started over a cache with no token to sync it with.
    /// </summary>
    /// <remarks>
    /// The cache and the queue are kept, read-only, until <see cref="AcceptToken"/>. Every write is
    /// refused meanwhile, so nothing more is added to what a different account's token would wipe.
    /// </remarks>
    public bool AwaitingToken
    {
        get { lock (_gate) return _awaitingToken; }
    }

    /// <summary>
    /// Rebuilds the in-memory model and outbox from the durable snapshot. Rows that cannot be parsed
    /// are skipped rather than failing the load, so one corrupt record can't stop the app starting.
    /// </summary>
    public void Load()
    {
        lock (_gate)
        {
            var snapshot = _store.Load();
            Model.Clear();
            Model.SyncToken = snapshot.SyncToken;
            _outbox.Clear();
            _deferredDeletes.Clear();
            _deferredDeletes.AddRange(snapshot.DeferredDeletes);
            _heldUploads.Clear();
            _undoStack.Clear();
            _undoable.Clear();
            _undoBatch.Clear();
            _redoStack.Clear();
            _completed.Clear();

            var unreadable = 0;
            foreach (var r in snapshot.Resources)
            {
                if (TryParse(r.Json) is { } o)
                {
                    if (r.Type == HeldUploadType)
                    {
                        _heldUploads[r.Id] = new HeldUpload(JsonRead.String(o, "write") ?? string.Empty, JsonRead.Bool(o, "accepted"));
                    }
                    else
                    {
                        Model.Upsert(r.Type, r.Id, o);
                    }
                }
                else
                    unreadable++;
            }

            // Counted rather than quoted: the row that couldn't be read is somebody's task, and the
            // log is no place for it. A sync will fetch it again.
            if (unreadable > 0)
                _log?.Warn($"{unreadable} of {snapshot.Resources.Count} cached rows couldn't be read and were skipped.");

            ForgetNamesTheStoreLacks();
            ResyncIfResourcesAreMissing();

            var unsendable = 0;
            var unread = new HashSet<string>(StringComparer.Ordinal);
            (string Press, string Batch)? chain = null;

            foreach (var c in snapshot.Outbox)
            {
                if (TryParse(c.ArgsJson) is null)
                {
                    // It stays in the store and will never be sent, so this is the only chance
                    // anybody has of knowing a change was lost. Counted, not quoted: its arguments
                    // are what the user typed.
                    unsendable++;
                    continue;
                }

                _outbox.Add(c);

                if (c.State != OutboxState.Pending)
                {
                    chain = null;
                    continue;
                }

                if (c.Type == "item_update")
                {
                    chain = RecallEdit(c, chain, unread);
                    continue;
                }

                chain = null;

                // A queued close on a recurring task carries no prior, because it changed nothing.
                // It still belongs on the stack: dropping it would let Ctrl+Z reach past and undo
                // whatever came before instead.
                if (c.Type == "item_close" && ParseArgs(c)["id"] is JsonValue closing
                    && Model.Get(ResourceType.Items, closing.ToString()) is { } closed
                    && Projections.ToTaskItem(closed).IsRecurring)
                {
                    RecordUndoBarrier(c);
                    continue;
                }

                if (c.PriorJson is null)
                    continue;

                // Undo can't reverse a cascading delete once the server has it, and leaving it off
                // the stack entirely was worse than not restoring it: Ctrl+Z reached straight past
                // the delete to whatever came before, and undid that instead.
                if (IsCascadingDelete(c.PriorJson))
                {
                    RecordUndoBarrier(c);
                    continue;
                }

                // A completion or deletion that hasn't flushed is still reversible after a restart.
                if (c.Type is "item_close" or "item_delete" && ParseArgs(c)["id"] is JsonValue id)
                    RecordUndoable(c, id.ToString(), c.PriorJson);
            }

            if (unsendable > 0)
                _log?.Warn($"{unsendable} queued changes couldn't be read and will never be sent.");

            // An account left behind by a rejected token, with no token yet to go on with it. Not
            // one whose token is there but out of reach — a Keychain still waiting to be unlocked
            // or allowed: that's the account signed in as ever, and the next sync will find it.
            _awaitingToken = !_secrets.ReadToken().Stored && HoldsAnything;
        }
    }

    /// <summary>Performs one incremental sync: flushes pending writes and reconciles the response.</summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        string token;
        string syncToken;
        int generation;
        List<OutboxCommand> pending;
        List<Command> commands;

        lock (_gate)
        {
            token = TokenOrThrow();

            if (_readBackDue) ReadBack();

            syncToken = Model.SyncToken;
            generation = _generation;
            pending = Due().Take(MaxCommandsPerSync).ToList();
            commands = pending.Select(c => new Command(c.Type, c.Uuid, c.TempId, ParseArgs(c))).ToList();

            // Once a command is on the wire, undoing it locally would diverge from the server.
            foreach (var c in pending)
                c.InFlight = true;
        }

        SyncResponse response;
        try
        {
            response = await _api.SyncAsync(token, syncToken, ResourceType.All, commands, ct);
        }
        catch (TodoistAuthException)
        {
            // The token is no longer usable, but what was being sent with it is still wanted: it
            // goes back in the queue to wait for one that is.
            lock (_gate)
            {
                foreach (var c in pending)
                    c.InFlight = false;
                ForgetRejectedToken(token);
            }
            throw;
        }
        catch
        {
            lock (_gate)
            {
                foreach (var c in pending)
                    c.InFlight = false;
            }
            throw;
        }

        lock (_gate)
        {
            foreach (var c in pending)
                c.InFlight = false;

            // The cache was wiped while this response was in flight; applying it would resurrect
            // resources the purge was meant to remove.
            if (generation != _generation)
                return;

            Settle(response, pending);
            generation = _generation;
        }

        await DeleteHeldUploadsAsync(token, generation, ct);
    }

    /// <summary>
    /// Deletes the uploads whose comment changes Todoist has accepted.
    /// </summary>
    /// <remarks>
    /// After the round's been saved, so a round the store loses can't have deleted anything. One that
    /// can't be deleted now is tried again on a later sync. Nothing's thrown for it, since the sync
    /// itself landed: a connection that's gone is for the next one to find and report. A token that's
    /// turned away here puts the account on hold, as it does anywhere else.
    /// </remarks>
    /// <param name="token">The token the sync went out with</param>
    /// <param name="generation">The cache the sync was for, so a wipe meanwhile stops it</param>
    private async Task DeleteHeldUploadsAsync(string token, int generation, CancellationToken ct)
    {
        while (true)
        {
            string url;
            HeldUpload held;
            lock (_gate)
            {
                if (generation != _generation) return;

                var now = _clock.UtcNow;
                var due = _heldUploads.FirstOrDefault(u => u.Value.Accepted && !(u.Value.RetryAt > now));
                if (due.Key is null) return;

                (url, held) = (due.Key, due.Value);
            }

            try
            {
                await _api.DeleteUploadAsync(token, url, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (TodoistAuthException)
            {
                lock (_gate)
                {
                    ForgetRejectedToken(token);
                }

                return;
            }
            catch (TodoistNetworkException ex) when (ex.Status is null or 408 or 429 or >= 500)
            {
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _heldUploads[url] = held with { Tries = held.Tries + 1, RetryAt = RetryAfter(held.Tries + 1) };
                    }
                }

                _log?.Warn("An upload taken off a comment couldn't be deleted from Todoist; it'll be tried again.", ex);
                return;
            }
            catch (TodoistNetworkException ex)
            {
                // Refused outright, which asking again won't change.
                _log?.Warn("Todoist wouldn't delete an upload taken off a comment, so it's been left there.", ex);
            }

            lock (_gate)
            {
                if (generation != _generation) return;

                LetGoOfHeldUpload(url);
            }
        }
    }

    /// <summary>Stops waiting to delete an upload.</summary>
    /// <param name="url">The upload's address</param>
    private void LetGoOfHeldUpload(string url)
    {
        _store.DeleteResource(HeldUploadType, url);
        _heldUploads.Remove(url);
    }

    /// <summary>
    /// Marks an upload as ready to delete, now the comment change that let go of it has been accepted.
    /// </summary>
    /// <param name="write">The uuid of the change that was accepted</param>
    private void AcceptHeldUpload(string write)
    {
        foreach (var (url, held) in _heldUploads.Where(u => u.Value.Write == write).ToList())
        {
            var accepted = held with { Accepted = true };
            var row = accepted.ToStored(url);
            _store.PutResource(row.Type, row.Id, row.Json);
            _heldUploads[url] = accepted;
        }
    }

    /// <summary>
    /// Keeps the uploads whose comment changes were never accepted and aren't waiting any more: the
    /// change was given up on, and the comment has its file back.
    /// </summary>
    private void KeepUploadsOfDroppedWrites()
    {
        foreach (var (url, held) in _heldUploads.Where(u => !u.Value.Accepted).ToList())
        {
            if (QueuedCommand(held.Write) is not { State: OutboxState.Pending }) LetGoOfHeldUpload(url);
        }
    }

    /// <summary>Takes in what the server said of a round: its new ids, its verdicts, and its changes.</summary>
    /// <remarks>
    /// <para>
    /// Saved in a commit or two rather than one for each write. Left to themselves, the store's
    /// writes each make their own, one for every write that lands and every one refused, and each
    /// waits on the disk. With a hundred sent, that was about 95 ms of a 125 ms round, with the gate
    /// held.
    /// </para>
    /// <para>
    /// The ids the server gave what was made here are committed first, on their own, so a task
    /// made here has its real id on disk even if the rest of the round is lost. Nothing else would
    /// tell it: a create sent again under the same uuid isn't made twice, and nothing says Todoist
    /// names it again.
    /// </para>
    /// <para>
    /// The rest is still committed when something throws partway, since what's been settled by
    /// then is in memory already. That can't always be done on disk: SQLite rolls a transaction
    /// back by itself when the disk fills or fails, and then the whole of it is lost from the store.
    /// So whatever goes wrong, memory is read back from the store afterwards, as a restart would
    /// read it. The writes that hadn't been saved as settled are queued again, under the same uuids,
    /// and the sync token the store kept brings back what the server changed.
    /// </para>
    /// </remarks>
    /// <param name="response">The server's answer</param>
    /// <param name="sent">The writes sent, in the order they went</param>
    private void Settle(SyncResponse response, List<OutboxCommand> sent)
    {
        try
        {
            if (response.TempIdMapping.Count > 0)
            {
                Committed(() => ApplyTempIds(response.TempIdMapping), sent.Count);
            }

            Committed(
                () =>
                {
                    ProcessCommandResults(response.SyncStatus, sent);
                    KeepUploadsOfDroppedWrites();
                    ApplyServerChanges(response);
                },
                sent.Count);
        }
        catch
        {
            try
            {
                ReadBack();
            }
            catch (Exception unread)
            {
                // The round's own failure is the one worth passing on. The next round reads back
                // before it sends anything.
                _log?.Warn("The store couldn't be read back after a round it didn't keep; the next round tries again.", unread);
            }

            throw;
        }
    }

    /// <summary>
    /// Makes a round's store writes in one batch and commits it, even when they throw partway.
    /// </summary>
    /// <remarks>
    /// A commit that fails is logged and passed on, unless the writes threw first: theirs is the
    /// failure worth passing on, and the commit failing after it most likely has the same cause.
    /// </remarks>
    /// <param name="writes">The writes</param>
    /// <param name="sent">How many writes the round sent, for the log</param>
    private void Committed(Action writes, int sent)
    {
        using var batch = _store.BeginBatch();

        try
        {
            writes();
        }
        catch
        {
            try
            {
                batch.Commit();
            }
            catch (Exception lost)
            {
                // Most likely the store giving out again, which is what threw in the first place.
                LostRound(sent, lost);
            }

            throw;
        }

        try
        {
            batch.Commit();
        }
        catch (Exception lost)
        {
            LostRound(sent, lost);
            throw;
        }
    }

    /// <summary>Logs a round's writes the store couldn't keep.</summary>
    /// <param name="sent">How many writes the round sent</param>
    /// <param name="error">Why the commit failed</param>
    private void LostRound(int sent, Exception error)
        => _log?.Warn($"A round of {sent} settled writes couldn't be saved; a restart sends again the ones that landed.", error);

    /// <summary>
    /// Whether memory has still to be read back from the store after a round that went wrong,
    /// because reading it straight after failed as well.
    /// </summary>
    private bool _readBackDue;

    /// <summary>Reads memory back from the store after a round that went wrong, as a restart would.</summary>
    /// <remarks>
    /// <para>
    /// Memory and the store can disagree in more ways than are worth putting right one at a time:
    /// a task named in memory but not on disk, a sync token moved past changes the store never
    /// got, a deletion made in memory that the store still has. Reading back settles all of them,
    /// and the round is then asked for again from where the store has it. Undo and redo start
    /// over, apart from what's still queued, which <see cref="Load"/> remembers again.
    /// </para>
    /// <para>
    /// A response still on its way when this happens is thrown away, as it is after a purge,
    /// since it was sent for writes that aren't the ones queued now. That holds whether or not
    /// the store can be read, because memory is out of step with it either way.
    /// </para>
    /// <para>
    /// If the store can't be read, this throws and leaves the read-back due. The next round tries
    /// again before it sends anything, and goes no further if that fails too, since what it would
    /// send is memory the store doesn't agree with.
    /// </para>
    /// </remarks>
    private void ReadBack()
    {
        _generation++;
        _readBackDue = true;
        Load();
        _readBackDue = false;
    }

    /// <summary>
    /// Forgets the account on this machine: its cached tasks, anything still waiting to be sent, and
    /// its token.
    /// </summary>
    /// <remarks>
    /// The same wipe a different account's token gets (<see cref="AcceptToken"/>), asked for on
    /// purpose. What's still queued goes with it rather than being held for later, since later
    /// could be somebody else's token.
    ///
    /// The token goes last. If the cache can't be emptied this throws with the token still stored,
    /// so the account stays signed in over data it can still sync, rather than signed out over a
    /// cache the next account would inherit.
    /// </remarks>
    public void SignOut()
    {
        lock (_gate)
        {
            PurgeLocal();
            _secrets.ClearToken();
        }
    }

    /// <summary>
    /// Whether what's held here belongs to an account, as far as the cache can say.
    /// </summary>
    /// <remarks>
    /// True when nothing is held, since there's nothing then that could be somebody else's. A
    /// cache holding tasks but no user resource can't say whose they are, so it's treated as
    /// belonging to nobody — the safe way round, because it gets wiped.
    /// </remarks>
    /// <param name="userId">The account a token belongs to, or null when the probe couldn't say</param>
    public bool IsHeldFor(string? userId)
    {
        lock (_gate)
            return IsHeldForLocked(userId);
    }

    private bool IsHeldForLocked(string? userId)
        => !HoldsAnything
           || (userId is not null && Projections.ToUserId(Model.Get(ResourceType.User, ResourceType.User)) == userId);

    /// <summary>
    /// Takes a token Todoist has accepted, and goes on with the cache if it's the same account's.
    /// </summary>
    /// <remarks>
    /// Another account's token wipes the cache first, queue and all, the same as signing out:
    /// otherwise it would be shown this account's tasks, and sent changes it never made. Ask
    /// before calling this with one (<see cref="IsHeldFor"/>), and stop the sync loop first, as
    /// for <see cref="SignOut"/>.
    ///
    /// The token is stored last. If the cache can't be emptied this throws with no token stored,
    /// so the next start still finds the account waiting rather than signed in over it.
    /// </remarks>
    /// <param name="token">The token, already accepted by the probe</param>
    /// <param name="userId">The account the probe said it belongs to</param>
    /// <returns>True when the cache was another account's and has been wiped</returns>
    public bool AcceptToken(string token, string? userId)
    {
        lock (_gate)
        {
            var wiped = !IsHeldForLocked(userId);
            if (wiped)
                PurgeLocal();

            _secrets.SetToken(token);
            _awaitingToken = false;
            return wiped;
        }
    }

    // ---- Completed tasks (on demand, never persisted) --------------------------------------------

    /// <summary>Pages a completed-items fetch takes before giving up on an unbounded history.</summary>
    private const int MaxCompletedPages = 10;

    /// <summary>What a completed-items fetch brought back.</summary>
    /// <param name="Count">Completed tasks now held.</param>
    /// <param name="Truncated">
    /// True when the account has more than the fetch was willing to page through, so the caller can
    /// say the list is the most recent rather than all of them.
    /// </param>
    public sealed record CompletedFetch(int Count, bool Truncated);

    /// <summary>
    /// Fetches recently completed tasks across the account. Results are held in memory only — they
    /// are never written to the snapshot, because nothing would ever arrive to correct or remove them.
    /// </summary>
    /// <remarks>
    /// Deliberately not narrowed to the view being looked at, even though the endpoint would take a
    /// project: the same fetch then serves every view, including the label, filter and smart views
    /// the endpoint has no way to express. Which of them are shown is decided locally, by the same
    /// predicate that decides it for active tasks.
    /// </remarks>
    public async Task<CompletedFetch> FetchCompletedAsync(CancellationToken ct = default)
    {
        string token;
        int generation;
        lock (_gate)
        {
            token = TokenOrThrow();
            generation = _generation;
        }

        var now = _clock.UtcNow;

        List<ResourceChange> fetched;
        bool truncated;
        try
        {
            (fetched, truncated) = await PagesAsync(new CompletedQuery(now - CompletedQuery.MaxWindow, now), token, ct);
        }
        catch (TodoistAuthException)
        {
            lock (_gate)
                ForgetRejectedToken(token);
            throw;
        }

        // Today and Upcoming list completed tasks by the day they were due, which a window of
        // completion dates can miss: one due tomorrow but finished months ago, or one behind the
        // page cap. A second request covers the days those views show, with a couple either side,
        // as the endpoint reads its bounds as instants and most due dates have no time of day.
        try
        {
            var (due, dueTruncated) = await PagesAsync(
                new CompletedQuery(now.AddDays(-2), now.AddDays(SmartViews.UpcomingDays + 2), ByDueDate: true),
                token,
                ct);
            fetched.AddRange(due);
            truncated |= dueTruncated;
        }
        catch (Exception ex) when (ex is TodoistNetworkException or TodoistAuthException)
        {
            // What the first request found is still worth showing: these are only the rare ones
            // it couldn't reach. A refusal here doesn't mean the token's gone, either. The first
            // request has just been answered with it, so it's this endpoint saying no, and
            // forgetting the token over it would sign the account out.
            _log?.Warn($"Couldn't fetch completed tasks by due date: {ex.Message}");
        }

        lock (_gate)
        {
            // Wiped while this was in flight: these belong to an account we no longer hold.
            if (generation != _generation)
                return new CompletedFetch(0, false);

            _completed.Clear();
            foreach (var change in fetched)
                _completed[change.Id] = change.Json;

            return new CompletedFetch(CompletedItems(Model.Items().ToList()).Count, truncated);
        }
    }

    /// <summary>
    /// Fetches every page of one completed-items query, up to <see cref="MaxCompletedPages"/>.
    /// </summary>
    /// <param name="first">The query for the first page</param>
    /// <param name="token">The token to send</param>
    /// <param name="ct">Cancels the fetch</param>
    /// <returns>What came back, and whether the last page allowed still reported more behind it</returns>
    private async Task<(List<ResourceChange> Items, bool Truncated)> PagesAsync(CompletedQuery first, string token, CancellationToken ct)
    {
        var items = new List<ResourceChange>();
        var query = first;

        for (var page = 0; page < MaxCompletedPages; page++)
        {
            var result = await _api.GetCompletedAsync(token, query, ct);
            items.AddRange(result.Items);

            if (result.NextCursor is null)
                return (items, false);

            query = query with { Cursor = result.NextCursor };
        }

        return (items, true);
    }

    /// <summary>Drops the fetched completed tasks, leaving only what the model itself holds.</summary>
    public void ClearCompleted()
    {
        lock (_gate)
            _completed.Clear();
    }

    /// <summary>
    /// Drops a deleted task from the completed fetch. A tombstone arrives once, and the fetch is the
    /// only copy that would otherwise keep showing it.
    /// </summary>
    private void Forget(string type, string id)
    {
        if (type == ResourceType.Items)
            _completed.Remove(id);
    }

    // ---- Optimistic writes (field-level) ---------------------------------------------------------

    /// <summary>Creates a task optimistically and queues an <c>item_add</c>. Returns the temp id.</summary>
    public string AddItem(JsonObject fields)
    {
        lock (_gate)
        {
            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var args = fields.DeepClone().AsObject();
            args.Remove("id"); // the server assigns the id; temp_id is our handle until it does
            PromoteReferences(args);

            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("item_add", args, tempId, null, [new StoredResource(ResourceType.Items, tempId, obj.ToJsonString())], []);
            Model.Upsert(ResourceType.Items, tempId, obj);
            return tempId;
        }
    }

    /// <summary>Applies changed fields to a task optimistically and queues an <c>item_update</c>.</summary>
    /// <returns>False when the task isn't held, with nothing queued</returns>
    public bool UpdateItem(string id, JsonObject changes)
    {
        lock (_gate)
        {
            id = Promoted(id);

            // Nothing held locally means the task is already gone; sending the edit anyway would
            // queue a command that can only fail until it poisons.
            if (Model.Get(ResourceType.Items, id) is not { } existing)
                return false;

            Edit(id, existing, changes, changes);
            return true;
        }
    }

    /// <summary>
    /// Changes some of a task's fields here, queues the <c>item_update</c> that changes them in
    /// Todoist, and remembers it for <see cref="Undo()"/>.
    /// </summary>
    /// <remarks>Call it holding the gate.</remarks>
    /// <param name="id">The task, already promoted</param>
    /// <param name="existing">The task as it stands</param>
    /// <param name="sent">The fields to send</param>
    /// <param name="shown">
    /// The same fields as the local copy takes them, which for a due date can hold more than is sent
    /// </param>
    /// <param name="undoing">Whether this is an undo putting the fields back, which isn't itself undone</param>
    private void Edit(string id, JsonObject existing, JsonObject sent, JsonObject shown, bool undoing = false)
    {
        // Asked before the write, which would be found in the queue and answer for itself.
        var unread = sent.ContainsKey("due") && DueIsUnread(id);

        var updated = existing.DeepClone().AsObject();
        foreach (var (field, value) in shown)
        {
            updated[field] = value?.DeepClone();
        }

        var args = sent.DeepClone().AsObject();
        args["id"] = id;

        var labelIds = sent.ContainsKey("labels") ? LabelIds(existing["labels"], sent["labels"]) : null;

        var prior = existing;
        if (undoing || _batch is not null || labelIds is not null)
        {
            prior = existing.DeepClone().AsObject();
            if (undoing) prior[UndoMark] = true;
            else if (_batch is not null) prior[PressMark] = _batch;
            if (labelIds is not null) prior[LabelIdsMark] = labelIds;
        }

        var cmd = Persist("item_update", args, null, prior.ToJsonString(), [new StoredResource(ResourceType.Items, id, updated.ToJsonString())], []);
        Model.Upsert(ResourceType.Items, id, updated);

        if (sent.TryGetPropertyValue("due", out var due)) NoteUnread(id, EditedFields.IsUnread(due));

        if (!undoing) RecordEdit(cmd, id, existing, unread, labelIds);
    }

    /// <summary>Completes a task via <c>item_close</c>, which advances a recurring task instead.</summary>
    /// <remarks>
    /// An ordinary task is ticked off locally straight away, and so are its open sub-tasks. The
    /// server finishes those along with it and says nothing until the next sync, so without
    /// following suit here they'd sit on the list as tasks with no parent in view.
    ///
    /// A recurring one is left exactly as it is: the server moves it to its next occurrence rather
    /// than finishing it, and working out where that lands is the recurrence guessing that belongs
    /// on the server.
    /// </remarks>
    /// <returns>
    /// The sub-tasks ticked off along with it, nearest first — or null when the task itself wasn't
    /// ticked off here, as a recurring one isn't
    /// </returns>
    public IReadOnlyList<string>? CompleteItem(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            var existing = Model.Get(ResourceType.Items, id);
            var recurring = existing is not null && Projections.ToTaskItem(existing).IsRecurring;

            // Nothing on the row changes for a recurring close, so pressing the key again is the
            // natural response to a press that looks like it did nothing — and every close the
            // server takes advances the schedule another occurrence. An ordinary task leaves the
            // list when it's closed, so there is nothing there to press twice, and guarding it too
            // would swallow a genuine re-close after an undo.
            if (recurring && HasPendingClose(id))
                return null;

            JsonObject? completed = null;
            string? prior = null;
            var upserts = new List<StoredResource>();
            var carried = new List<(string Id, JsonObject Json)>();

            if (existing is not null)
            {
                prior = existing.ToJsonString();

                if (!recurring)
                {
                    // Dated now, as the server would, so it sorts and shows as just finished
                    // until the server's own time arrives, offline for days if need be.
                    var at = _clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

                    completed = existing.DeepClone().AsObject();
                    completed["checked"] = true;
                    completed["completed_at"] = at;
                    upserts.Add(new StoredResource(ResourceType.Items, id, completed.ToJsonString()));

                    // In the priors the way a move keeps the sub-tasks it carries, so the close owns
                    // them until it lands and a refused one puts them back.
                    var priors = new JsonArray { existing.DeepClone() };

                    foreach (var child in DescendantsOf(id))
                    {
                        if (Model.Get(ResourceType.Items, child) is not { } json || Projections.ToTaskItem(json).Completed)
                            continue;

                        var ticked = json.DeepClone().AsObject();
                        ticked["checked"] = true;
                        ticked["completed_at"] = at;

                        priors.Add(json.DeepClone());
                        upserts.Add(new StoredResource(ResourceType.Items, child, ticked.ToJsonString()));
                        carried.Add((child, ticked));
                    }

                    if (carried.Count > 0)
                        prior = priors.ToJsonString();
                }
            }

            // A recurring close mutates nothing locally, so it records no prior: a prior means
            // "this command owns the resource until it lands", and owning a task it never touched
            // would drop the server's advanced occurrence when the close isn't acked that round.
            var cmd = Persist("item_close", new JsonObject { ["id"] = id }, null, recurring ? null : prior, upserts, []);

            if (completed is not null)
                Model.Upsert(ResourceType.Items, id, completed);

            foreach (var (child, json) in carried)
                Model.Upsert(ResourceType.Items, child, json);

            if (existing is null)
                return null;

            // Reversible only while it's queued. Once the server has advanced the schedule there is
            // no putting the occurrence back, and item_uncomplete would reopen a task that was
            // never closed — so Ctrl+Z stops here rather than reporting a success it didn't manage.
            if (recurring)
            {
                RecordUndoBarrier(cmd);
                return null;
            }

            RecordUndoable(cmd, id, prior);
            return carried.Select(c => c.Id).ToList();
        }
    }

    /// <summary>
    /// The sub-tasks a close ticked off along with the task it named.
    /// </summary>
    /// <remarks>
    /// Read off its priors, which hold them after the task itself. They're in the outbox's copy of
    /// the command as well as the undo stack's, so this still works for a close queued before a
    /// restart.
    /// </remarks>
    /// <param name="id">The task the close was for</param>
    /// <param name="priorJson">What the close recorded before it changed anything</param>
    /// <returns>Their ids, or none for a close that took nothing with it</returns>
    private static List<string> CarriedBy(string id, string? priorJson)
        => priorJson is not null && TryParseNode(priorJson) is JsonArray priors
            ? priors.OfType<JsonObject>()
                .Select(p => p["id"]?.ToString())
                .OfType<string>()
                .Where(p => p != id)
                .ToList()
            : [];

    /// <summary>Whether a close for this task is already queued and unsent.</summary>
    private bool HasPendingClose(string id) => PendingCloses().Contains(id);

    /// <summary>
    /// The tasks with a close queued and unsent.
    /// </summary>
    /// <remarks>
    /// A close the server has taken is gone from the outbox, and one it has finished refusing is
    /// no longer pending — so a task leaves this once the server has settled it either way. One
    /// being retried after a refusal is still on its way, and stays.
    ///
    /// Call it holding the gate: it reads the outbox, which the sync worker changes. The answer is
    /// a set made there and then, rather than a query that reads the outbox again whenever it's
    /// looked at, so it's safe to keep once the gate is let go.
    /// </remarks>
    /// <returns>The ids of the tasks, as the queued closes name them</returns>
    private HashSet<string> PendingCloses()
        => _outbox
            .Where(c => c is { State: OutboxState.Pending, Type: "item_close" })
            .Select(c => ParseArgs(c)["id"])
            .OfType<JsonValue>()
            .Select(v => v.ToString())
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The tasks whose due date was last set from words that Todoist has yet to read.
    /// </summary>
    /// <remarks>
    /// The date held for one is the date it had before, kept so the task stays in the date views,
    /// and the words are about to replace it. So it's no guide to the day the task is going to be on.
    /// </remarks>
    /// <returns>Their ids, as the model has them</returns>
    public IReadOnlySet<string> DueAwaitingTodoist()
    {
        lock (_gate)
        {
            var waiting = new HashSet<string>(StringComparer.Ordinal);

            foreach (var command in _outbox.Where(c => c is { State: OutboxState.Pending, Type: "item_update" }))
            {
                var args = ParseArgs(command);
                if (!args.ContainsKey("due") || args["id"]?.ToString() is not { } id) continue;

                // The newest is the one that counts, and a date sent after the words settles it.
                if (EditedFields.IsUnread(args["due"])) waiting.Add(id);
                else waiting.Remove(id);
            }

            return waiting;
        }
    }

    /// <summary>
    /// <see cref="DueAwaitingTodoist"/> as it stands in the batch being made, or null until
    /// something in it asks.
    /// </summary>
    private HashSet<string>? _unreadInBatch;

    /// <summary>Whether one task is among <see cref="DueAwaitingTodoist"/>.</summary>
    /// <remarks>
    /// Call it holding the gate. In a batch the whole set is worked out once and kept up to date:
    /// looked for in the queue each time, changing thousands of tasks would read the changes to all
    /// the others for every one of them.
    /// </remarks>
    /// <param name="id">The task, already promoted</param>
    /// <returns>True when the date held for it is out of date</returns>
    private bool DueIsUnread(string id)
    {
        if (_allOrNothing) return (_unreadInBatch ??= [.. DueAwaitingTodoist()]).Contains(id);

        return QueuedUnread(id);
    }

    /// <summary>Whether the newest due date queued for a task is words, found by searching the queue.</summary>
    /// <param name="id">The task, already promoted</param>
    /// <returns>True when it is, false when it isn't or none is queued</returns>
    private bool QueuedUnread(string id)
    {
        for (var i = _outbox.Count - 1; i >= 0; i--)
        {
            // Looked for as text first, since most of the queue is about other tasks.
            if (_outbox[i] is not { State: OutboxState.Pending, Type: "item_update" } c || !c.ArgsJson.Contains(id, StringComparison.Ordinal)) continue;

            var args = ParseArgs(c);
            if (args["id"]?.ToString() == id && args.TryGetPropertyValue("due", out var due)) return EditedFields.IsUnread(due);
        }

        return false;
    }

    /// <summary>Keeps <see cref="_unreadInBatch"/> up to date with a change to one task's due date.</summary>
    /// <param name="id">The task</param>
    /// <param name="unread">Whether its due date is now words Todoist has yet to read</param>
    private void NoteUnread(string id, bool unread)
    {
        if (unread) _unreadInBatch?.Add(id);
        else _unreadInBatch?.Remove(id);
    }

    /// <summary>
    /// Moves a task's due date to another day, keeping any repeat, and its time unless it's given
    /// another, and queues an <c>item_update</c>.
    /// </summary>
    /// <remarks>
    /// Built from the <c>due</c> held here rather than from a reading of it, since the parts that
    /// have to survive the move — the repeat's words, its language, a fixed timezone — are only
    /// there. <see cref="ItemFields.Rescheduled"/> says what's kept and why.
    /// </remarks>
    /// <param name="id">The task</param>
    /// <param name="day">The day it's to be due, in the account's timezone</param>
    /// <param name="time">The time it's to be due, or null to keep the one it has</param>
    /// <returns>False when the task isn't held here, so nothing was queued</returns>
    public bool RescheduleItem(string id, DateOnly day, TimeOnly? time = null)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Items, id) is not { } existing)
                return false;

            var zone = Projections.ToTimeZone(Model.Get(ResourceType.User, ResourceType.User));
            UpdateItem(id, new JsonObject { ["due"] = ItemFields.Rescheduled(existing["due"] as JsonObject, day, zone, time) });
            return true;
        }
    }

    /// <summary>
    /// Sets a task's due date from words for the server to resolve, and queues an
    /// <c>item_update</c>. Only the string goes on the wire, but the local copy keeps the date and
    /// the recurrence flag it already had: <c>due</c> is one object, and replacing it wholesale
    /// takes the task out of every date view and makes a recurring one look ordinary to the next
    /// close.
    /// </summary>
    /// <param name="recurring">
    /// Whether the words describe a repeat, as best the caller can tell. The server has the final
    /// say, but until it answers this is what the next close goes on — a task just made repeating
    /// would otherwise be ticked off, and one just taken off a repeat would be advanced.
    /// </param>
    /// <returns>False when the task isn't held here or there are no words, so nothing was queued</returns>
    public bool SetItemDueString(string id, string text, bool recurring)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Items, id) is not { } existing)
                return false;

            // Nothing for Todoist to read. Sent anyway, it'd be taken as clearing the due date,
            // while this copy kept the date it had.
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return false;

            Edit(
                id,
                existing,
                new JsonObject { ["due"] = ItemFields.DueString(trimmed) },
                new JsonObject { ["due"] = DueInWords(existing, trimmed, recurring) });
            return true;
        }
    }

    /// <summary>A task's due date as it's held while Todoist has yet to read the words it was set from.</summary>
    /// <param name="task">The task as it stands, whose date is kept until then</param>
    /// <param name="words">The words</param>
    /// <param name="recurring">Whether they describe a repeat</param>
    /// <returns>The <c>due</c> to hold</returns>
    private static JsonObject DueInWords(JsonObject task, string words, bool recurring)
    {
        // Set either way rather than only when true: a task moved off a repeat and onto a plain
        // schedule has stopped repeating, and leaving the old flag standing would have the next
        // close advance a task the server is about to finish.
        var due = task["due"] is JsonObject held ? held.DeepClone().AsObject() : [];
        due["string"] = words;
        due["is_recurring"] = recurring;
        return due;
    }

    /// <summary>Reopens a completed task and queues an <c>item_uncomplete</c>.</summary>
    /// <remarks>
    /// The task may only exist in the on-demand completed fetch, which is where a long-completed one
    /// comes from. Reopening it makes it an ordinary active task, so it moves into the model — and
    /// into the snapshot with it, since from here on incremental sync will keep it current.
    ///
    /// A task ticked off here is put back the way undo would take the tick back, sub-tasks and all:
    /// the server reopens a task's parents along with it but not what's under it, so putting back a
    /// parent ticked off by mistake would otherwise leave everything under it finished. And a close
    /// that hasn't gone yet is simply dropped, rather than sent with a reopen behind it.
    ///
    /// The close is used up by it. Left on the undo stack, Ctrl+Z would take it back a second time,
    /// and a later reopen would bring back sub-tasks that had been finished on purpose since.
    /// </remarks>
    public void ReopenItem(string id)
    {
        lock (_gate)
        {
            // Refused here rather than left to Persist: taking back a close that hasn't been sent
            // drops it from the queue without writing anything, and the queue is being held.
            if (_awaitingToken)
                throw new TodoistAuthException(Strings.TokenTurnedAway);

            id = Promoted(id);

            // A new thing done, even when it writes nothing: a close that hasn't gone is dropped
            // here without passing through Persist, which is where redo is otherwise let go.
            ForgetRedo();

            if (LastClose(id) is { } last)
            {
                ForgetUndoable(last.Uuid);

                if (TakeBack(last.Uuid, last.Write))
                    return;
            }

            Reopen(id, []);
        }
    }

    /// <summary>
    /// Reopens a task, the sub-tasks named with it, and the parents the server reopens by itself.
    /// </summary>
    /// <remarks>
    /// A sub-task the account can't reopen stays ticked off. Its role can stretch to a task assigned
    /// to it and not to somebody else's underneath, and refusing at that one would leave the task it's
    /// under already put back.
    /// </remarks>
    /// <param name="id">The task being put back</param>
    /// <param name="carried">The sub-tasks its close ticked off along with it</param>
    /// <exception cref="NotPermittedException">The account can't reopen the task itself</exception>
    private void Reopen(string id, IReadOnlyList<string> carried)
    {
        Uncomplete(id);

        foreach (var child in carried.Select(Promoted))
        {
            if (Model.Get(ResourceType.Items, child) is { } json
                && Projections.ToTaskItem(json).Completed
                && TaskPermits(child, ProjectActions.CompleteTasks))
            {
                Uncomplete(child);
            }
        }

        // Queuing nothing for these: the server does it without being asked, and an uncomplete
        // of its own would be a second reopen of a task that's already open by then. Mirrored here
        // so a sub-task put back doesn't sit on the list with no parent in view until it syncs.
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };

        for (var parent = ParentOf(id); parent is not null && seen.Add(parent); parent = ParentOf(parent))
            if (Model.Get(ResourceType.Items, parent) is { } json && Projections.ToTaskItem(json).Completed)
                Uncheck(parent);
    }

    /// <summary>The task a task sits under, or null for a top-level one or one not held.</summary>
    private string? ParentOf(string id)
        => Model.Get(ResourceType.Items, id) is { } json ? Projections.ToTaskItem(json).ParentId : null;

    /// <summary>The most recent close of this task that undo still remembers, if there is one.</summary>
    /// <param name="id">The task, already promoted</param>
    /// <returns>The close's command and what it recorded, or null</returns>
    private (string Uuid, UndoableWrite Write)? LastClose(string id)
    {
        for (var i = _undoStack.Count - 1; i >= 0; i--)
            if (_undoable.GetValueOrDefault(_undoStack[i]) is { Type: "item_close" } write && write.Id == id)
                return (_undoStack[i], write);

        return null;
    }

    /// <summary>Takes the tick off one task and queues the <c>item_uncomplete</c> that says so.</summary>
    /// <param name="id">The task to reopen, already promoted</param>
    private void Uncomplete(string id)
    {
        var existing = Model.Get(ResourceType.Items, id) ?? _completed.GetValueOrDefault(id);
        JsonObject? reopened = null;

        // Only what the model already held counts as prior state. A fetched task had none, and
        // recording one would have undo write a completed task into the snapshot.
        var prior = Model.Get(ResourceType.Items, id)?.ToJsonString();
        StoredResource[] upserts = [];

        if (existing is not null)
        {
            reopened = existing.DeepClone().AsObject();
            reopened["checked"] = false;
            reopened.Remove("completed_at");
            upserts = [new StoredResource(ResourceType.Items, id, reopened.ToJsonString())];
        }

        Persist("item_uncomplete", new JsonObject { ["id"] = id }, null, prior, upserts, []);
        if (reopened is not null)
            Model.Upsert(ResourceType.Items, id, reopened);

        // It is active now, so the completed list has no further claim on it.
        _completed.Remove(id);
    }

    /// <summary>Deletes a task optimistically and queues an <c>item_delete</c>.</summary>
    /// <remarks>
    /// The task may only exist in the on-demand completed fetch, which the model never held. The
    /// command still goes, so it has to leave the fetch too — otherwise the row stays on screen after
    /// the server has removed it, and pressing delete again queues a second command for an id that no
    /// longer exists, which retries to the ceiling and sits in the outbox as a permanent failure.
    ///
    /// Its sub-tasks go with it, as the server takes them. Left until a sync said so, they sat on
    /// the list as top-level tasks with nothing above them, and the fetched completed ones stayed
    /// on show. Those the model holds go in the command's priors, the way a project's contents go
    /// in its delete's, so putting it back puts them back too.
    /// </remarks>
    public void DeleteItem(string id)
    {
        lock (_gate)
        {
            Delete(id, ChildrenByParent());
        }
    }

    /// <summary>Deletes a task and its sub-tasks, given who's under whom.</summary>
    /// <remarks>Call it holding the gate.</remarks>
    /// <param name="id">The task</param>
    /// <param name="children">Each task's sub-tasks, from <see cref="ChildrenByParent"/></param>
    /// <returns>The ids it took off, sub-tasks included</returns>
    private List<string> Delete(string id, Dictionary<string, List<string>> children)
    {
        id = Promoted(id);

        var existing = Model.Get(ResourceType.Items, id);
        var under = DescendantsOf(id, children);
        var held = under.Where(u => Model.Get(ResourceType.Items, u) is not null).ToList();

        string? prior;
        if (existing is null || held.Count == 0)
        {
            prior = existing?.ToJsonString();
        }
        else
        {
            var entries = new JsonArray();
            foreach (var taken in held.Prepend(id))
            {
                entries.Add(new JsonObject { ["type"] = ResourceType.Items, ["resource"] = Model.Get(ResourceType.Items, taken)!.DeepClone() });
            }

            prior = entries.ToJsonString();
        }

        var removed = existing is not null ? held.Prepend(id).ToList() : [];
        var deletes = removed.Select(r => new ResourceKey(ResourceType.Items, r)).ToList();

        var cmd = Persist("item_delete", new JsonObject { ["id"] = id }, null, prior, [], deletes);

        foreach (var gone in under.Prepend(id))
        {
            Forget(ResourceType.Items, gone);
        }

        if (existing is not null)
        {
            foreach (var key in deletes)
            {
                Model.Remove(key.Type, key.Id);
            }

            RecordUndoable(cmd, id, prior);
        }

        return under.Prepend(id).ToList();
    }

    /// <summary>
    /// Each task's sub-tasks, among those the model holds and the completed ones fetched, by the
    /// parent's id.
    /// </summary>
    /// <remarks>
    /// Built once for a batch of deletes rather than for each of them: built for each, deleting
    /// the whole account read it once per task.
    ///
    /// The two ids are read straight from each task's JSON, the way the projection reads them,
    /// rather than projecting every task to get at them. After an undo or a sync none of them are
    /// projected yet, and projecting the whole account cost a third of deleting it.
    /// </remarks>
    private Dictionary<string, List<string>> ChildrenByParent()
    {
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        void Add(string? parent, string child)
        {
            if (parent is null) return;

            if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
            list.Add(child);
        }

        foreach (var json in Model.All(ResourceType.Items))
        {
            Add(JsonRead.String(json, "parent_id"), JsonRead.String(json, "id") ?? string.Empty);
        }

        foreach (var (id, json) in _completed)
        {
            Add(JsonRead.String(json, "parent_id"), id);
        }

        return children;
    }

    /// <summary>
    /// Completes several tasks as one thing done, so a single <see cref="Undo()"/> puts them all back.
    /// </summary>
    /// <remarks>
    /// Each one exactly as <see cref="CompleteItem"/> would, sub-tasks and recurring ones included.
    /// </remarks>
    /// <param name="ids">The tasks, in the order to close them</param>
    /// <returns>
    /// The sub-tasks ticked off along with each task that was ticked off here, by the id it was
    /// asked for under. A recurring task isn't among them, since it isn't ticked off here
    /// </returns>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> CompleteItems(IReadOnlyList<string> ids)
    {
        var ticked = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        Together(() =>
        {
            foreach (var id in ids)
            {
                if (CompleteItem(id) is { } under) ticked[id] = under;
            }
        });

        return ticked;
    }

    /// <summary>
    /// Deletes several tasks as one thing done, so a single <see cref="Undo()"/> brings them all back.
    /// </summary>
    /// <remarks>
    /// One that went with a task deleted before it isn't deleted again. A second delete would only
    /// be refused, since the server takes it with its parent, and sit in the outbox as a failure.
    /// </remarks>
    /// <param name="ids">The tasks, in the order to delete them</param>
    public void DeleteItems(IReadOnlyList<string> ids)
        => Together(() =>
        {
            var children = ChildrenByParent();
            var gone = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in ids)
            {
                if (!gone.Contains(Promoted(id))) gone.UnionWith(Delete(id, children));
            }
        });

    /// <summary>
    /// Makes several writes as one thing done: one transaction in the store, all of them or none,
    /// and one <see cref="Undo()"/> for whatever of them can be taken back.
    /// </summary>
    /// <remarks>
    /// For an action over several tasks that's made of writes the engine already has, such as a
    /// priority given to each. The gate is held throughout, so nothing in
    /// <paramref name="writes"/> may wait on anything that waits on the engine.
    /// </remarks>
    /// <param name="writes">The writes to make</param>
    public void Together(Action writes)
    {
        lock (_gate)
        {
            AllOrNothing(() => AsOneUndo(writes));
        }
    }

    /// <summary>
    /// Reopens several tasks, passing over any that are already open by the time they're reached.
    /// </summary>
    /// <remarks>
    /// Putting a task back puts back what its close ticked off with it, so a sub-task picked out
    /// alongside its parent can be open again before its own turn comes. Reopening it a second time
    /// would queue an uncomplete for a task that isn't complete.
    ///
    /// Parents go first, whatever order they were picked in. A sub-task reopened ahead of its
    /// parent opens the parent too, the way the server does, so the parent was passed over when its
    /// turn came: its close was never used up, and the rest of what that close took stayed finished.
    /// </remarks>
    /// <param name="ids">The tasks</param>
    public void ReopenItems(IReadOnlyList<string> ids)
    {
        lock (_gate)
        {
            AllOrNothing(() =>
            {
                foreach (var id in ids.OrderBy(i => DepthOf(Promoted(i))))
                {
                    if (Model.Get(ResourceType.Items, Promoted(id)) is { } held && !Projections.ToTaskItem(held).Completed)
                    {
                        continue;
                    }

                    ReopenItem(id);
                }
            });
        }
    }

    /// <summary>
    /// The tasks among several that aren't under another one of them.
    /// </summary>
    /// <remarks>
    /// Anything done to a task is done to what's under it, so a sub-task picked out alongside its
    /// parent is already taken care of. Doing it again queued a second command for a task the first
    /// had already finished, or a delete for one the server had already deleted with its parent.
    ///
    /// Asked here rather than of a snapshot. Only here are the completed tasks fetched from the
    /// archive known along with their parents, and only here does an id the outline still holds
    /// from before a sync answer to the name the server has given it since.
    /// </remarks>
    /// <param name="ids">The tasks, by whatever names the caller holds them under</param>
    /// <param name="covers">
    /// Whether a picked parent takes what's under it along, or null when every one does
    /// </param>
    /// <returns>Those with no picked ancestor that covers them, by the names they came under, in the order they came</returns>
    public IReadOnlyList<string> OutermostOf(IReadOnlyList<string> ids, Func<TaskItem, bool>? covers = null)
    {
        lock (_gate)
        {
            var picked = ids.Select(Promoted).ToHashSet(StringComparer.Ordinal);

            return ids.Distinct(StringComparer.Ordinal).Where(id => !UnderAnother(Promoted(id))).ToList();

            bool UnderAnother(string id)
            {
                // Bounded by what's been seen, since a parent loop in the data would go round for ever.
                var seen = new HashSet<string>(StringComparer.Ordinal) { id };
                var parent = HeldTask(id)?.ParentId;

                while (parent is not null && seen.Add(parent))
                {
                    var above = HeldTask(parent);
                    if (picked.Contains(parent) && (covers is null || above is null || covers(above))) return true;

                    parent = above?.ParentId;
                }

                return false;
            }
        }
    }

    /// <summary>A task the model holds, or failing that one fetched from the archive.</summary>
    /// <param name="id">The task, already promoted</param>
    /// <returns>The task, or null when neither has it</returns>
    private TaskItem? HeldTask(string id)
        => (Model.Get(ResourceType.Items, id) ?? _completed.GetValueOrDefault(id)) is { } json ? Projections.ToTaskItem(json) : null;

    /// <summary>
    /// How one kind of thing is reordered: what the command is called, and what it calls the array
    /// and the position inside it.
    /// </summary>
    /// <remarks>
    /// Three near-identical commands differing in four words, so the words are the data and the
    /// work is written once. It also gives the outbox something to ask: a queued reorder owns the
    /// positions it names until it lands, and a cancelled one has to put them back, and both of
    /// those had to know what a reorder looked like.
    /// </remarks>
    /// <param name="Command">The Todoist command type</param>
    /// <param name="Field">What its args call the array of things being placed</param>
    /// <param name="Order">What each entry calls its new position</param>
    /// <param name="Resource">Which resource the ids inside it belong to</param>
    private sealed record Reorder(string Command, string Field, string Order, string Resource)
    {
        public static readonly Reorder Items = new("item_reorder", "items", "child_order", ResourceType.Items);

        public static readonly Reorder Projects = new("project_reorder", "projects", "child_order", ResourceType.Projects);

        public static readonly Reorder Sections = new("section_reorder", "sections", "section_order", ResourceType.Sections);

        public static readonly IReadOnlyList<Reorder> All = [Items, Projects, Sections];

        /// <summary>The kind a queued command is, or null when it isn't a reorder at all.</summary>
        public static Reorder? For(string command) => All.FirstOrDefault(r => r.Command == command);
    }

    /// <summary>
    /// Moves a task one place up or down among its siblings — the tasks sharing its project and
    /// parent — and queues an <c>item_reorder</c>. Ordering is computed over the whole sibling set,
    /// never over a filtered view, so hidden tasks keep their positions.
    /// </summary>
    /// <param name="id">The task to move</param>
    /// <param name="offset">How far, and which way — negative is up the list</param>
    /// <param name="bySection">
    /// Whether the list it's moved in shows one section at a time, so tasks in other sections are
    /// stepped over rather than swapped with out of sight, and a task stops at its section's edge
    /// </param>
    /// <returns>False when the task is already at that end, or isn't held.</returns>
    public bool MoveItem(string id, int offset, bool bySection = false)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Placement(id) is not { } placement)
                return false;

            var (item, siblings, from) = placement;
            if (MoveTarget(siblings, from, offset, Unseen(item, bySection)) is not { } to)
                return false;

            ReorderLocked(Reorder.Items, Moved(siblings.Select(i => i.Id).ToList(), from, to));
            return true;
        }
    }

    /// <summary>Whether <see cref="MoveItem"/> would move it, so a menu can grey out what it can't do.</summary>
    public bool CanMoveItem(string id, int offset, bool bySection = false)
    {
        lock (_gate)
        {
            id = Promoted(id);

            return Placement(id) is { } p
                   && MoveTarget(p.Siblings, p.Index, offset, Unseen(p.Item, bySection)) is not null
                   && TaskPermits(id, ProjectActions.EditTasks);
        }

    }

    /// <summary>
    /// Which of a task's siblings don't sit beside it on screen, so moving or indenting it steps
    /// over them.
    /// </summary>
    /// <remarks>
    /// A completed task isn't drawn in its place anywhere. Where the list shows a section at a time,
    /// nor is one in another section: the ordering runs through the whole project, so the task above
    /// in that order can be under a different heading, or in no view of this section at all.
    /// Sub-tasks always share their parent's section, so this only ever leaves out top-level tasks.
    /// </remarks>
    /// <param name="item">The task being moved or indented</param>
    /// <param name="bySection">Whether the list shows one section at a time</param>
    /// <returns>The test for a sibling that's out of sight</returns>
    private static Func<TaskItem, bool> Unseen(TaskItem item, bool bySection)
        => bySection
            ? i => i.Completed || i.SectionId != item.SectionId
            : i => i.Completed;

    /// <summary>
    /// Moves a project one place up or down among the projects sharing its parent, and queues a
    /// <c>project_reorder</c>.
    /// </summary>
    /// <remarks>
    /// The Inbox is left out of the reckoning and can't be moved itself: Todoist keeps it at the
    /// head of the list wherever its order says it should be, so letting it take part would send
    /// the server positions it quietly ignores and leave the sidebar disagreeing with the app.
    /// </remarks>
    /// <param name="id">The project to move</param>
    /// <param name="offset">How far, and which way — negative is up the list</param>
    /// <returns>False when it's already at that end, or isn't ours to move</returns>
    public bool MoveProject(string id, int offset) => MoveStructure(Reorder.Projects, id, offset, act: true);

    /// <summary>Whether <see cref="MoveProject"/> would move it.</summary>
    public bool CanMoveProject(string id, int offset) => MoveStructure(Reorder.Projects, id, offset, act: false);

    /// <summary>
    /// Moves a section one place up or down within its project, and queues a <c>section_reorder</c>.
    /// </summary>
    /// <param name="id">The section to move</param>
    /// <param name="offset">How far, and which way — negative is up the list</param>
    /// <returns>False when it's already at that end, or isn't ours to move</returns>
    public bool MoveSection(string id, int offset) => MoveStructure(Reorder.Sections, id, offset, act: true);

    /// <summary>Whether <see cref="MoveSection"/> would move it.</summary>
    public bool CanMoveSection(string id, int offset) => MoveStructure(Reorder.Sections, id, offset, act: false);

    /// <summary>
    /// Puts a project down immediately before or after another of the projects sharing its parent,
    /// and queues a <c>project_reorder</c>.
    /// </summary>
    /// <remarks>
    /// What a drop in the sidebar asks for. Only among the projects it's already with, the way the
    /// keys move one: putting it under another project is a different command, which nothing
    /// offers yet.
    /// </remarks>
    /// <param name="id">The project being put down</param>
    /// <param name="besideId">The project it's put down next to</param>
    /// <param name="after">Whether it goes after that project rather than before it</param>
    /// <returns>False when it changes nothing, the two don't share a parent, or either isn't ours to move</returns>
    public bool PlaceProject(string id, string besideId, bool after) => PlaceStructure(Reorder.Projects, id, besideId, after, act: true);

    /// <summary>Whether <see cref="PlaceProject"/> would put it there.</summary>
    public bool CanPlaceProject(string id, string besideId, bool after) => PlaceStructure(Reorder.Projects, id, besideId, after, act: false);

    /// <summary>
    /// Puts a section down immediately before or after another in its project, and queues a
    /// <c>section_reorder</c>.
    /// </summary>
    /// <param name="id">The section being put down</param>
    /// <param name="besideId">The section it's put down next to</param>
    /// <param name="after">Whether it goes after that section rather than before it</param>
    /// <returns>False when it changes nothing, the two are in different projects, or either isn't held</returns>
    public bool PlaceSection(string id, string besideId, bool after) => PlaceStructure(Reorder.Sections, id, besideId, after, act: true);

    /// <summary>Whether <see cref="PlaceSection"/> would put it there.</summary>
    public bool CanPlaceSection(string id, string besideId, bool after) => PlaceStructure(Reorder.Sections, id, besideId, after, act: false);

    /// <summary>
    /// The placement and the question of whether there's one to make, which are the same walk.
    /// </summary>
    /// <param name="kind">Which of the two structures is being moved</param>
    /// <param name="id">The project or section being put down</param>
    /// <param name="besideId">The one it's put down next to</param>
    /// <param name="after">Whether it goes after that one rather than before it</param>
    /// <param name="act">Whether to queue the reorder, or only report that it could be made</param>
    /// <returns>Whether the placement is one that can be made</returns>
    private bool PlaceStructure(Reorder kind, string id, string besideId, bool after, bool act)
    {
        lock (_gate)
        {
            id = Promoted(id);
            besideId = Promoted(besideId);

            // The siblings of the one being moved, so the other has to be among them: the Inbox,
            // something archived, or something under another parent isn't. There are none at all
            // when the one being moved is any of those itself.
            var siblings = kind == Reorder.Projects ? ProjectSiblings(id) : SectionSiblings(id);
            if (id == besideId || !siblings.Contains(besideId))
                return false;

            var order = siblings.Where(s => s != id).ToList();
            order.Insert(order.IndexOf(besideId) + (after ? 1 : 0), id);

            if (order.SequenceEqual(siblings))
                return false;

            if (!act)
            {
                return ReorderPermitted(kind, id);
            }

            ReorderLocked(kind, order);
            return true;
        }
    }

    /// <summary>
    /// The move and the question of whether there is one to make, which are the same walk.
    /// </summary>
    /// <param name="kind">Which of the two structures is being moved</param>
    /// <param name="id">The project or section to move</param>
    /// <param name="offset">How far, and which way</param>
    /// <param name="act">Whether to queue the reorder, or only report that it could be made</param>
    /// <returns>Whether the move is one that can be made</returns>
    private bool MoveStructure(Reorder kind, string id, int offset, bool act)
    {
        lock (_gate)
        {
            id = Promoted(id);

            var siblings = kind == Reorder.Projects ? ProjectSiblings(id) : SectionSiblings(id);
            var from = siblings.IndexOf(id);
            if (from < 0)
                return false;

            if (MoveTarget(siblings, from, offset, _ => false) is not { } to)
                return false;

            if (!act)
            {
                return ReorderPermitted(kind, id);
            }

            ReorderLocked(kind, Moved(siblings, from, to));
            return true;
        }
    }

    /// <summary>
    /// The projects a given one sits among: those sharing its parent, in the order they are shown.
    /// </summary>
    /// <remarks>
    /// Archived projects are left out along with the Inbox. They aren't in the sidebar, so counting
    /// them would let a keypress swap a project with something nobody can see.
    ///
    /// So are workspace projects, for now. Todoist orders them through the workspace's folders
    /// with a command of its own, and a <c>project_reorder</c> taking them in with the account's own
    /// projects would number the two sets as one.
    /// </remarks>
    /// <param name="id">The project whose neighbours are wanted</param>
    /// <returns>Their ids in order, or empty when the project isn't one that moves</returns>
    private List<string> ProjectSiblings(string id)
    {
        var projects = Model.Projects().Where(p => !p.IsArchived && !p.IsInboxProject && p.WorkspaceId is null).ToList();

        if (projects.FirstOrDefault(p => p.Id == id) is not { } project)
            return [];

        return projects
            .Where(p => p.ParentId == project.ParentId)
            .OrderBy(p => p.ChildOrder)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => p.Id)
            .ToList();
    }

    /// <summary>The sections a given one sits among: the rest of its project's, in shown order.</summary>
    /// <param name="id">The section whose neighbours are wanted</param>
    /// <returns>Their ids in order, or empty when the section isn't held</returns>
    private List<string> SectionSiblings(string id)
    {
        var sections = Model.Sections().Where(s => !s.IsArchived).ToList();

        if (sections.FirstOrDefault(s => s.Id == id) is not { } section)
            return [];

        // Tie-broken by name, which is what the sidebar does. By id instead, two sections the
        // server hasn't ordered yet would be shown in one order and moved in another — and the row
        // that appeared to swap would be whichever the two lists disagreed about.
        return sections
            .Where(s => s.ProjectId == section.ProjectId)
            .OrderBy(s => s.SectionOrder)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => s.Id)
            .ToList();
    }

    /// <summary>The same list with one entry lifted out and put back somewhere else.</summary>
    private static List<string> Moved(List<string> ids, int from, int to)
    {
        var id = ids[from];
        ids.RemoveAt(from);
        ids.Insert(to, id);
        return ids;
    }

    /// <summary>
    /// Where a move of <paramref name="offset"/> places would land, or null when it would fall off
    /// the end. Asked by both the move and the question of whether there is one to make, so the
    /// answer and the act can't come apart.
    /// </summary>
    /// <param name="siblings">Everything at that level, in the order they are held</param>
    /// <param name="from">Where the thing being moved currently sits</param>
    /// <param name="offset">How many places, and which way</param>
    /// <param name="hidden">Which neighbours aren't on screen and so shouldn't be swapped with</param>
    private static int? MoveTarget<T>(IReadOnlyList<T> siblings, int from, int offset, Func<T, bool> hidden)
    {
        // Step over neighbours nobody can see: swapping with one would look like the keypress did
        // nothing. A completed task is the case that needs it; a project or a section has none.
        var step = Math.Sign(offset);
        var to = from;

        for (var moved = 0; moved < Math.Abs(offset); moved++)
        {
            do
            {
                to += step;
            }
            while (to >= 0 && to < siblings.Count && hidden(siblings[to]));

            if (to < 0 || to >= siblings.Count)
                return null;
        }

        return to;
    }

    /// <summary>
    /// Makes a task a child of the sibling above it, and queues an <c>item_move</c>. Todoist has no
    /// notion of indent beyond parentage, so this is a re-parent.
    /// </summary>
    /// <param name="id">The task to indent</param>
    /// <param name="bySection">
    /// Whether the list shows one section at a time, so the task goes under the one above it in its
    /// own section rather than one under another heading
    /// </param>
    /// <returns>False when there is no sibling above to adopt it.</returns>
    public bool IndentItem(string id, bool bySection = false)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Placement(id) is not { } placement)
                return false;

            return AdopterFor(placement, bySection) is { } adopter
                   && Fits(id, adopter)
                   && MoveTo(id, parentId: adopter.Id);
        }
    }

    /// <summary>
    /// How deep sub-tasks may go. Todoist takes four levels below a top-level task, so a task with
    /// no parent sits at nought and the deepest one it will hold sits at four.
    /// </summary>
    /// <remarks>
    /// Documented in the sub-tasks help article and nowhere near the page listing every other cap,
    /// so it is written down here for the next person to look. The server has no clean answer for
    /// being sent something deeper — reports of it are generic sync errors rather than a refusal
    /// naming the reason — so being turned away here is the better of the two.
    /// </remarks>
    public const int MaxDepth = 4;

    /// <summary>
    /// Whether a task and everything under it would still fit under a new parent.
    /// </summary>
    /// <remarks>
    /// The whole subtree and not the task alone: indenting takes its children down with it, so a
    /// task that would land inside the limit can still push its own grandchildren past it.
    /// </remarks>
    /// <param name="id">The task about to move</param>
    /// <param name="parent">The task it would move under</param>
    /// <returns>True when nothing would end up deeper than the limit allows</returns>
    private bool Fits(string id, TaskItem parent) => DepthOf(parent.Id) + 1 + HeightOf(id) <= MaxDepth;

    /// <summary>
    /// Whether a new sub-task can go under this task: it's held, still open, and not already as
    /// deep as Todoist nests.
    /// </summary>
    /// <remarks>
    /// The same rule <see cref="Fits"/> applies to a move, asked for a task with nothing under it,
    /// so the two can't come to disagree about where the limit is.
    /// </remarks>
    /// <param name="parentId">The task the sub-task would go under</param>
    /// <returns>True when a sub-task added there would be accepted</returns>
    public bool CanNestUnder(string parentId)
    {
        lock (_gate)
        {
            parentId = Promoted(parentId);

            return Model.Get(ResourceType.Items, parentId) is { } json
                   && !Projections.ToTaskItem(json).Completed
                   && DepthOf(parentId) + 1 <= MaxDepth;
        }
    }

    /// <summary>
    /// Whether an indent is refused for how deep it would go, rather than for want of a task above
    /// it to go under.
    /// </summary>
    /// <remarks>
    /// Only so the refusal can say which it was. The two read quite differently to whoever pressed
    /// Tab — one is "not here" and the other is "not ever" — and a message naming the wrong one
    /// sends them looking for a task above that is sitting right there.
    /// </remarks>
    /// <param name="id">The task that would be indented</param>
    /// <param name="bySection">Whether the list shows one section at a time, as for <see cref="IndentItem"/></param>
    /// <returns>True when there is somewhere to go and it is too deep to go there</returns>
    public bool IndentTooDeep(string id, bool bySection = false)
    {
        lock (_gate)
        {
            id = Promoted(id);

            return Placement(id) is { } p
                   && AdopterFor(p, bySection) is { } adopter
                   && !Fits(id, adopter);
        }
    }

    /// <summary>
    /// How far a task sits below the top level.
    /// </summary>
    /// <remarks>
    /// Walked upward, and bounded by what has already been seen: a parent cycle in the data would
    /// otherwise go round for ever, and the data is the account's rather than ours to trust.
    /// </remarks>
    /// <param name="id">The task to measure</param>
    /// <returns>Nought for a task with no parent, one for a sub-task, and so on</returns>
    private int DepthOf(string? id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var depth = 0;

        while (id is not null && seen.Add(id))
        {
            if (Model.Get(ResourceType.Items, id) is not { } json)
                break;

            id = Projections.ToTaskItem(json).ParentId;
            if (id is not null)
                depth++;
        }

        return depth;
    }

    /// <summary>
    /// How far the deepest task under this one sits below it.
    /// </summary>
    /// <param name="id">The task to measure from</param>
    /// <returns>Nought for a task with nothing under it</returns>
    private int HeightOf(string id)
    {
        var byParent = Model.Items()
            .Where(i => i.ParentId is not null)
            .GroupBy(i => i.ParentId!)
            .ToDictionary(g => g.Key, g => g.Select(i => i.Id).ToList(), StringComparer.Ordinal);

        // Walked a level at a time rather than by recursion, and each task counted once, so a cycle
        // in the parents runs out instead of running away with the stack.
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        var level = new List<string> { id };
        var height = 0;

        while (true)
        {
            var next = level
                .SelectMany(p => byParent.TryGetValue(p, out var kids) ? kids : [])
                .Where(seen.Add)
                .ToList();

            if (next.Count == 0)
                return height;

            height++;
            level = next;
        }
    }

    /// <summary>Whether <see cref="IndentItem"/> would find something above to indent under.</summary>
    public bool CanIndentItem(string id, bool bySection = false)
    {
        lock (_gate)
        {
            id = Promoted(id);

            return Placement(id) is { } p
                   && AdopterFor(p, bySection) is { } adopter
                   && Fits(id, adopter)
                   && TaskPermits(id, ProjectActions.EditTasks);
        }

    }

    /// <summary>
    /// The sibling that would take this one in, or null when there is none. Adopting a completed
    /// task would be invisible: it isn't in the outline, so the row wouldn't appear to move at all.
    /// </summary>
    /// <param name="placement">The task, its siblings and where it sits among them</param>
    /// <param name="bySection">Whether the list shows one section at a time, which hides the rest</param>
    /// <returns>The nearest sibling above it that's on screen, or null</returns>
    private static TaskItem? AdopterFor((TaskItem Item, List<TaskItem> Siblings, int Index) placement, bool bySection)
    {
        var unseen = Unseen(placement.Item, bySection);
        return placement.Index <= 0 ? null : placement.Siblings.Take(placement.Index).LastOrDefault(i => !unseen(i));
    }

    /// <summary>Whether <see cref="OutdentItem"/> has a level to promote to.</summary>
    /// <remarks>
    /// Having a parent is the whole of the question here, where the outdent itself then works out
    /// where alongside that parent to land. A model holding a task whose parent it has never seen
    /// would answer yes and then fail — rare enough, and reported the same way as before, that the
    /// alternative of tracing the landing twice isn't worth what it costs to keep in step.
    /// </remarks>
    public bool CanOutdentItem(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            return Model.Get(ResourceType.Items, id) is { } json
                   && Projections.ToTaskItem(json).ParentId is not null
                   && TaskPermits(id, ProjectActions.EditTasks);
        }
    }

    /// <summary>
    /// The description on a task, or empty when it has none — and when the model has never heard
    /// of it, which is the same answer as far as anything showing them is concerned.
    /// </summary>
    /// <remarks>
    /// Asked for one task rather than carried on every row: a description runs to thousands of
    /// characters, only the selected task's is ever on screen, and the outline projects the lot on
    /// every publish.
    /// </remarks>
    public string DescriptionOf(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            // The completed ones fetched from the archive are held apart from the live model, and
            // they are selectable in the outline like anything else — so looking only at the model
            // showed a blank where a task had a description, which reads as "this task has none".
            var json = Model.Get(ResourceType.Items, id) ?? _completed.GetValueOrDefault(id);
            return json is not null ? Projections.ToTaskItem(json).Description : string.Empty;
        }
    }

    /// <summary>
    /// The description on a project, or empty when it has none or the model doesn't hold it.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="DescriptionOf"/> rather than folded into it by trying one store
    /// and then the other. Todoist ids are only unique within a resource type, so a project and a
    /// task can share one — and a lookup that fell through from one to the other would sooner or
    /// later answer with the wrong thing's description, which reads as the right one.
    /// </remarks>
    public string ProjectDescriptionOf(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            return Model.Get(ResourceType.Projects, id) is { } json
                ? Projections.ToProject(json).Description
                : string.Empty;
        }
    }

    /// <summary>Writes the description on a project and queues a <c>project_update</c>.</summary>
    public void SetProjectDescription(string id, string description)
        => UpdateResource(ResourceType.Projects, "project_update", id, new JsonObject { ["description"] = description });

    /// <summary>Whether the live model holds this project, and so whether an edit to it would be kept.</summary>
    public bool HoldsProject(string id)
    {
        lock (_gate)
        {
            return Model.Get(ResourceType.Projects, Promoted(id)) is not null;
        }
    }

    /// <summary>
    /// Whether this is the account's Inbox, which is the one project Todoist keeps no description on.
    /// </summary>
    /// <remarks>
    /// It accepts the command and reports success, and the description is empty when you read it
    /// back — so nothing here can tell an Inbox description went nowhere by watching the sync. The
    /// only way not to lose what someone types there is to not take it in the first place.
    /// </remarks>
    public bool IsInboxProject(string id)
    {
        lock (_gate)
        {
            return Model.Get(ResourceType.Projects, Promoted(id)) is { } json
                && Projections.ToProject(json).IsInboxProject;
        }
    }

    /// <summary>Whether this project belongs to a team workspace rather than to the account.</summary>
    /// <param name="id">The project's id, temporary or not</param>
    /// <returns>False for one of the account's own, and for a project that isn't held</returns>
    public bool IsWorkspaceProject(string id)
    {
        lock (_gate)
        {
            return Model.Get(ResourceType.Projects, Promoted(id)) is { } json
                && Projections.ToProject(json).WorkspaceId is not null;
        }
    }

    /// <summary>
    /// Whether the live model holds this task, and so whether an edit to it would be kept.
    /// </summary>
    /// <remarks>
    /// False for a completed task fetched out of the archive: those are held apart from the model,
    /// and <see cref="UpdateItem"/> declines to queue against something it can't find — so an edit
    /// to one goes nowhere, and the view needs to know that before offering to make one.
    /// </remarks>
    public bool Holds(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            return Model.Get(ResourceType.Items, id) is not null;
        }

    }

    /// <summary>
    /// The id Todoist itself knows a task by, for somewhere outside the app to find it.
    /// </summary>
    /// <remarks>
    /// Null for a task made here that the server hasn't taken yet. It goes by the name we gave it
    /// until a sync brings back the server's, and anywhere else that name leads nowhere. Asked of
    /// the outbox rather than read off the shape of the id, so it's the pending create that decides
    /// rather than a naming habit.
    ///
    /// A completed task fetched out of the archive has one like any other, unlike
    /// <see cref="Holds"/>: it can't be edited from here, but Todoist still has it.
    /// </remarks>
    /// <param name="id">The task, by whatever name the caller is holding it under</param>
    /// <returns>The server's id, or null when it hasn't one or nothing here holds the task</returns>
    public string? ServerIdOf(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Items, id) is null && !_completed.ContainsKey(id))
                return null;

            return _outbox.Exists(c => c.Type == "item_add" && c.TempId == id) ? null : id;
        }
    }

    /// <summary>
    /// The id Todoist itself knows a project by, for somewhere outside the app to find it.
    /// </summary>
    /// <remarks>
    /// The same question as <see cref="ServerIdOf"/> asks of a task. A project made here goes by
    /// the name we gave it until a sync brings back the server's, and Todoist has no page for that.
    /// </remarks>
    /// <param name="id">The project, by whatever name the caller is holding it under</param>
    /// <returns>The server's id, or null when it hasn't one or nothing here holds the project</returns>
    public string? ServerProjectIdOf(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Projects, id) is null)
                return null;

            return _outbox.Exists(c => c.Type == "project_add" && c.TempId == id) ? null : id;
        }
    }

    /// <summary>A task with the siblings it is ordered among, or null when the model doesn't hold it.</summary>
    private (TaskItem Item, List<TaskItem> Siblings, int Index)? Placement(string id)
    {
        if (Model.Get(ResourceType.Items, id) is not { } json)
            return null;

        var item = Projections.ToTaskItem(json);
        var siblings = SiblingsOf(item);
        var index = siblings.FindIndex(i => i.Id == id);

        return index < 0 ? null : (item, siblings, index);
    }

    /// <summary>Promotes a sub-task to sit alongside its parent, and queues an <c>item_move</c>.</summary>
    /// <returns>False when the task is already top level.</returns>
    public bool OutdentItem(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Items, id) is not { } json)
                return false;

            var item = Projections.ToTaskItem(json);
            if (item.ParentId is not { } parentId)
                return false;

            var parent = Model.Get(ResourceType.Items, parentId) is { } parentJson
                ? Projections.ToTaskItem(parentJson)
                : null;

            // Straight after the parent, so the task comes out where it was rather than going to the
            // end of the list. Nowhere to put it beside a parent that's gone or finished, neither of
            // which has a place among its siblings, so those carry on to the move below.
            if (parent is { Completed: false } && Place(id, parentId, after: true, bySection: false, act: true))
                return true;

            // Alongside the parent means the parent's own place: under its parent if it has one,
            // otherwise its section — moving to the project would evict the task from that section.
            if (parent?.ParentId is { } grandparent)
                return MoveTo(id, parentId: grandparent);

            // A section the model hasn't seen can't be moved into, and there is no longer anything
            // to be evicted from, so the project below is the right place to land.
            if (parent?.SectionId is { } section && Model.Sections().Any(s => s.Id == section))
                return MoveTo(id, sectionId: section);

            return (parent?.ProjectId ?? item.ProjectId) is { } project && MoveTo(id, projectId: project);
        }
    }

    /// <summary>Moves a task to another project, keeping it top level there.</summary>
    /// <remarks>
    /// The project has to be one the model holds, and it's asked here under the same lock as the
    /// move. Asked beforehand by the caller, a sync could take the project away in between, and the
    /// task would be filed under something no view shows and the server can only refuse.
    ///
    /// Outdenting doesn't come this way. It moves to whatever project the task was already in,
    /// which is the task's own word for where it lives rather than a choice to be checked.
    /// </remarks>
    /// <returns>False when it's already top level in that project, or either isn't held</returns>
    public bool MoveItemToProject(string id, string projectId)
    {
        lock (_gate)
        {
            id = Promoted(id);
            projectId = Promoted(projectId);

            return Model.Get(ResourceType.Projects, projectId) is not null
                   && MoveTo(id, projectId: projectId);
        }

    }

    /// <summary>Moves a task into a section, keeping it top level there.</summary>
    /// <returns>False when it's already top level in that section, or either isn't held</returns>
    public bool MoveItemToSection(string id, string sectionId)
    {
        lock (_gate)
        {
            return MoveTo(id, sectionId: sectionId);
        }
    }

    /// <summary>Whether <see cref="MoveItemToProject"/> would move it, so a drag can show where it can't drop.</summary>
    public bool CanMoveItemToProject(string id, string projectId)
    {
        lock (_gate)
        {
            id = Promoted(id);
            projectId = Promoted(projectId);

            return Model.Get(ResourceType.Projects, projectId) is not null
                   && MoveTo(id, projectId: projectId, act: false);
        }
    }

    /// <summary>Whether <see cref="MoveItemToSection"/> would move it, so a drag can show where it can't drop.</summary>
    public bool CanMoveItemToSection(string id, string sectionId)
    {
        lock (_gate)
        {
            return MoveTo(id, sectionId: sectionId, act: false);
        }
    }

    /// <summary>
    /// Puts a task down immediately before or after another, among that task's siblings, and queues
    /// an <c>item_reorder</c> — with an <c>item_move</c> ahead of it when the two weren't siblings
    /// to start with.
    /// </summary>
    /// <remarks>
    /// What a drop between two rows of the outline asks for. Unlike <see cref="MoveItem"/> it can
    /// land at another level, so a sub-task dragged out between two top-level tasks comes out from
    /// under its parent in the same go. The move files it last where it lands and the reorder then
    /// puts it where it was dropped, and both are sent, in that order.
    ///
    /// A drop that leaves the order on screen as it was is turned away rather than sent. A completed
    /// sibling isn't drawn in its place, so which side of one a task sits is nothing anyone can see.
    /// </remarks>
    /// <param name="id">The task being put down</param>
    /// <param name="besideId">The task it's put down next to</param>
    /// <param name="after">Whether it goes after that task rather than before it</param>
    /// <param name="bySection">
    /// Whether the list it's dropped in is grouped by section, so a top-level task put beside one in
    /// another section joins that section rather than only changing places in the project's order
    /// </param>
    /// <returns>False when it changes nothing, or it'd go under itself, too deep, or beside a completed task</returns>
    public bool PlaceItem(string id, string besideId, bool after, bool bySection = false)
        => Place(id, besideId, after, bySection, act: true);

    /// <summary>Whether <see cref="PlaceItem"/> would put it there, so a drag can show where it can't drop.</summary>
    public bool CanPlaceItem(string id, string besideId, bool after, bool bySection = false)
        => Place(id, besideId, after, bySection, act: false);

    /// <summary>
    /// The placement and the question of whether there's one to make, which are the same walk.
    /// </summary>
    /// <param name="id">The task being put down</param>
    /// <param name="besideId">The task it's put down next to</param>
    /// <param name="after">Whether it goes after that task rather than before it</param>
    /// <param name="bySection">Whether a top-level task's section counts as part of where it sits</param>
    /// <param name="act">Whether to queue the change, or only report that it could be made</param>
    /// <returns>Whether the placement is one that can be made</returns>
    private bool Place(string id, string besideId, bool after, bool bySection, bool act)
    {
        lock (_gate)
        {
            id = Promoted(id);
            besideId = Promoted(besideId);

            if (id == besideId || Placement(id) is not { } moving || Placement(besideId) is not { } beside)
                return false;

            // A completed task isn't drawn among its siblings, so it has no place to be put down
            // beside, and none of its own worth moving.
            if (moving.Item.Completed || beside.Item.Completed)
                return false;

            // Siblings the way the ordering counts them, which doesn't look at sections. Neither
            // does the flat project outline, which sets a project's tasks out in that one order. A
            // list grouped by section does, though: there a task put beside one under another
            // heading has to go into that section, or it'd land back under the heading it came from.
            var stays = moving.Item.ProjectId == beside.Item.ProjectId
                        && moving.Item.ParentId == beside.Item.ParentId
                        && (!bySection || moving.Item.SectionId == beside.Item.SectionId);
            var level = stays ? default : LevelBeside(moving.Item, beside.Item);

            if (!stays && level is null)
                return false;

            var order = beside.Siblings.Select(i => i.Id).Where(s => s != id).ToList();
            order.Insert(order.IndexOf(besideId) + (after ? 1 : 0), id);

            if (stays && ShownAlike(moving.Siblings, order))
                return false;

            if (!act)
            {
                return TaskPermits(id, ProjectActions.EditTasks)
                       && ProjectPermits(beside.Item.ProjectId, ProjectActions.EditTasks);
            }

            if (level is { } to && !MoveTo(id, to.ParentId, to.SectionId, to.ProjectId))
                return false;

            ReorderLocked(Reorder.Items, order);
            return true;
        }
    }

    /// <summary>
    /// Where a task has to be moved to sit among another's siblings, or null when it can't go there.
    /// </summary>
    /// <remarks>
    /// Asked before anything is queued, so the question a drag asks on the way over and the drop
    /// itself can't disagree.
    /// </remarks>
    /// <param name="moving">The task that would move</param>
    /// <param name="beside">The task it would end up beside</param>
    /// <returns>The parent, section or project to move it to, with only one of them set, or null</returns>
    private (string? ParentId, string? SectionId, string? ProjectId)? LevelBeside(TaskItem moving, TaskItem beside)
    {
        // Beside one of its own sub-tasks would be under itself.
        if (DescendantsOf(moving.Id).Contains(beside.Id))
            return null;

        if (beside.ParentId is { } parentId)
        {
            return Model.Get(ResourceType.Items, parentId) is { } json && Fits(moving.Id, Projections.ToTaskItem(json))
                ? (parentId, null, null)
                : null;
        }

        // Into the section the other one's in, so the task is still in that section's view after
        // the drop. One the model hasn't seen can't be moved into, so the project is where it lands
        // instead, the way an outdent does.
        if (beside.SectionId is { } sectionId && Model.Sections().Any(s => s.Id == sectionId))
            return (null, sectionId, null);

        var inbox = Model.Projects().FirstOrDefault(p => p.IsInboxProject)?.Id;
        var projectId = beside.ProjectId ?? inbox;

        // A task captured before the Inbox was known has no project yet and is in the Inbox all the
        // same, so a move there is turned away as already being there.
        var already = moving.ParentId is null && moving.SectionId is null && (moving.ProjectId ?? inbox) == projectId;

        return projectId is null || already ? null : (null, null, projectId);
    }

    /// <summary>
    /// Whether two orders of the same siblings look the same on screen, where completed ones aren't
    /// drawn in their places.
    /// </summary>
    /// <param name="siblings">The siblings in the order they're held now</param>
    /// <param name="order">Their ids in the order a placement would leave them</param>
    /// <returns>True when the tasks still to do come out in the same order either way</returns>
    private static bool ShownAlike(List<TaskItem> siblings, List<string> order)
    {
        var done = siblings.Where(i => i.Completed).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

        return siblings.Where(i => !i.Completed).Select(i => i.Id).SequenceEqual(order.Where(id => !done.Contains(id)));
    }

    /// <summary>
    /// Makes a task the last sub-task of another, and queues an <c>item_move</c>.
    /// </summary>
    /// <remarks>
    /// What dropping one row onto another asks for. <see cref="IndentItem"/> only ever goes under
    /// the sibling above; this goes under whichever task it's dropped on.
    ///
    /// A task already under that parent is turned away rather than sent: the server would take it
    /// and file the task last, which is a reorder nobody asked for.
    /// </remarks>
    /// <param name="id">The task being put down</param>
    /// <param name="parentId">The task it's put down on</param>
    /// <returns>False when it's already there, or it'd go under itself, too deep, or under a completed task</returns>
    public bool NestItem(string id, string parentId) => Nest(id, parentId, act: true);

    /// <summary>Whether <see cref="NestItem"/> would put it there, so a drag can show where it can't drop.</summary>
    public bool CanNestItem(string id, string parentId) => Nest(id, parentId, act: false);

    /// <summary>
    /// The nesting and the question of whether there's one to make, which are the same walk.
    /// </summary>
    /// <param name="id">The task being put down</param>
    /// <param name="parentId">The task it's put down on</param>
    /// <param name="act">Whether to queue the move, or only report that it could be made</param>
    /// <returns>Whether the nesting is one that can be made</returns>
    private bool Nest(string id, string parentId, bool act)
    {
        lock (_gate)
        {
            id = Promoted(id);
            parentId = Promoted(parentId);

            if (id == parentId
                || Model.Get(ResourceType.Items, id) is not { } json
                || Model.Get(ResourceType.Items, parentId) is not { } parentJson)
                return false;

            var item = Projections.ToTaskItem(json);
            var parent = Projections.ToTaskItem(parentJson);

            if (item.Completed || parent.Completed || item.ParentId == parentId)
                return false;

            if (DescendantsOf(id).Contains(parentId) || !Fits(id, parent))
                return false;

            return MoveTo(id, parentId: parentId, act: act);
        }
    }

    /// <summary>
    /// Re-homes a task and queues an <c>item_move</c>. Todoist takes exactly one destination, and
    /// in each case puts the task last where it lands — the local copy is updated to match, so the
    /// row doesn't sit somewhere it won't stay.
    /// </summary>
    /// <remarks>
    /// Its sub-tasks go with it. The server moves them itself and says nothing about it until the
    /// next sync, so without following suit here they'd sit in the old project as tasks with no
    /// parent in view — and the parent would turn up in the new one with nothing under it.
    ///
    /// A move into the project or section a task is already top level in gets turned away rather
    /// than sent. The server would take it and file the task last, which is a reorder nobody asked
    /// for.
    ///
    /// Asked with <paramref name="act"/> false, it says whether the move would be made and changes
    /// nothing, so a question asked ahead of the move is answered by the same checks.
    /// </remarks>
    private bool MoveTo(string id, string? parentId = null, string? sectionId = null, string? projectId = null, bool act = true)
    {
        // Where it is going is as likely to have been renamed as the thing going there — indenting
        // under a task added a moment ago, or moving into a project made in the same session.
        id = Promoted(id);
        parentId = parentId is null ? null : Promoted(parentId);
        sectionId = sectionId is null ? null : Promoted(sectionId);
        projectId = projectId is null ? null : Promoted(projectId);

        if (Model.Get(ResourceType.Items, id) is not { } existing)
            return false;

        var current = Projections.ToTaskItem(existing);
        var moved = existing.DeepClone().AsObject();
        var args = new JsonObject { ["id"] = id };

        if (parentId is not null)
        {
            if (Model.Get(ResourceType.Items, parentId) is not { } parentJson)
                return false;

            // A sub-task lives wherever its parent lives.
            var parent = Projections.ToTaskItem(parentJson);
            args["parent_id"] = parentId;
            moved["parent_id"] = parentId;
            moved["project_id"] = parent.ProjectId;
            moved["section_id"] = parent.SectionId;
        }
        else if (sectionId is not null)
        {
            // The destination project is read off the section, so an unknown section would file the
            // task under no project at all — out of every view, and counted against the wrong
            // siblings when ordering it.
            if (Model.Sections().FirstOrDefault(s => s.Id == sectionId) is not { } section)
                return false;

            if (current.ParentId is null && current.SectionId == sectionId)
                return false;

            args["section_id"] = sectionId;
            moved["parent_id"] = null;
            moved["section_id"] = sectionId;
            moved["project_id"] = section.ProjectId;
        }
        else if (projectId is not null)
        {
            // A task with no project is in the Inbox — one captured without naming a project has
            // none until the server gives it the Inbox's — so that's where it already is.
            var inProject = current.ProjectId ?? Model.Projects().FirstOrDefault(p => p.IsInboxProject)?.Id;

            if (current.ParentId is null && current.SectionId is null && inProject == projectId)
                return false;

            args["project_id"] = projectId;
            moved["parent_id"] = null;
            moved["section_id"] = null; // the server drops the section when moving to a project
            moved["project_id"] = projectId;
        }
        else
        {
            return false;
        }

        var landed = Projections.ToTaskItem(moved);

        if (!act)
        {
            return TaskPermits(id, ProjectActions.EditTasks)
                   && ProjectPermits(landed.ProjectId, ProjectActions.EditTasks);
        }

        moved["child_order"] = NextOrderAt(landed, id);

        // An array even when it's only the one task, the way a reorder keeps its priors: a rollback
        // reads either shape, and one shape is less to get wrong than two.
        var priors = new JsonArray { existing.DeepClone() };
        var upserts = new List<StoredResource> { new(ResourceType.Items, id, moved.ToJsonString()) };
        var carried = new List<(string Id, JsonObject Json)>();

        // Nothing to carry when the task stays in the project and section it was in, which is nearly
        // every indent and outdent — and not walking the account for each of those is worth the check.
        var relocated = landed.ProjectId != current.ProjectId || landed.SectionId != current.SectionId;

        foreach (var child in relocated ? DescendantsOf(id) : [])
        {
            if (Model.Get(ResourceType.Items, child) is not { } json)
                continue;

            var task = Projections.ToTaskItem(json);
            if (task.ProjectId == landed.ProjectId && task.SectionId == landed.SectionId)
                continue;

            var follows = json.DeepClone().AsObject();
            follows["project_id"] = landed.ProjectId;
            follows["section_id"] = landed.SectionId;

            priors.Add(json.DeepClone());
            upserts.Add(new StoredResource(ResourceType.Items, child, follows.ToJsonString()));
            carried.Add((child, follows));
        }

        Persist("item_move", args, null, priors.ToJsonString(), upserts, []);
        Model.Upsert(ResourceType.Items, id, moved);

        foreach (var (child, json) in carried)
            Model.Upsert(ResourceType.Items, child, json);

        return true;
    }

    /// <summary>
    /// Every task filed under this one, however deep.
    /// </summary>
    /// <remarks>
    /// Walked a level at a time with each task counted once, the same as <see cref="HeightOf"/>, so
    /// a parent cycle in the data runs out rather than round.
    /// </remarks>
    /// <param name="id">The task to start from, which isn't itself included</param>
    /// <returns>The ids under it, nearest first</returns>
    private List<string> DescendantsOf(string id)
    {
        var byParent = Model.Items()
            .Where(i => i.ParentId is not null)
            .GroupBy(i => i.ParentId!)
            .ToDictionary(g => g.Key, g => g.Select(i => i.Id).ToList(), StringComparer.Ordinal);

        return DescendantsOf(id, byParent);
    }

    /// <summary>Every task filed under this one, however deep, given who's under whom.</summary>
    /// <param name="id">The task to start from, which isn't itself included</param>
    /// <param name="byParent">Each task's sub-tasks, by the parent's id</param>
    /// <returns>The ids under it, nearest first</returns>
    private static List<string> DescendantsOf(string id, Dictionary<string, List<string>> byParent)
    {
        // Most tasks have nothing under them, and a batch delete asks once for each.
        if (!byParent.ContainsKey(id)) return [];

        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        var found = new List<string>();
        var level = new List<string> { id };

        while (level.Count > 0)
        {
            level = level
                .SelectMany(p => byParent.TryGetValue(p, out var kids) ? kids : [])
                .Where(seen.Add)
                .ToList();

            found.AddRange(level);
        }

        return found;
    }

    /// <summary>The position a task takes when the server files it last among its new siblings.</summary>
    private int NextOrderAt(TaskItem destination, string movingId)
    {
        var siblings = Model.Items()
            .Where(i => i.Id != movingId && i.ProjectId == destination.ProjectId && i.ParentId == destination.ParentId)
            .ToList();

        return siblings.Count == 0 ? 1 : siblings.Max(i => i.ChildOrder) + 1;
    }

    private List<TaskItem> SiblingsOf(TaskItem item)
        => Model.Items()
            .Where(i => i.ProjectId == item.ProjectId && i.ParentId == item.ParentId)
            .OrderBy(i => i.ChildOrder)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>Creates a project optimistically and queues a <c>project_add</c>.</summary>
    public string AddProject(string name, string? parentId = null)
    {
        lock (_gate)
        {
            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var args = new JsonObject { ["name"] = name };
            if (parentId is not null)
                args["parent_id"] = parentId;

            PromoteReferences(args);

            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("project_add", args, tempId, null, [new StoredResource(ResourceType.Projects, tempId, obj.ToJsonString())], []);
            Model.Upsert(ResourceType.Projects, tempId, obj);
            return tempId;
        }
    }

    public void RenameProject(string id, string name)
        => UpdateResource(ResourceType.Projects, "project_update", id, new JsonObject { ["name"] = name });

    /// <summary>Renames a team's folder and queues a <c>folder_update</c>.</summary>
    /// <remarks>
    /// Todoist doesn't say which roles in a workspace may, so none is refused here. A rename it turns
    /// down puts the old name back.
    /// </remarks>
    /// <param name="id">The folder</param>
    /// <param name="name">Its new name</param>
    public void RenameFolder(string id, string name)
    {
        lock (_gate)
        {
            if (Model.Get(ResourceType.Folders, Promoted(id)) is not { } folder) return;

            // The workspace goes with it, since Todoist won't take the command without.
            UpdateResource(ResourceType.Folders, "folder_update", id, new JsonObject
            {
                ["name"] = name,
                ["workspace_id"] = JsonRead.String(folder, "workspace_id"),
            });
        }
    }

    public void SetProjectFavorite(string id, bool favorite)
        => UpdateResource(ResourceType.Projects, "project_update", id, new JsonObject { ["is_favorite"] = favorite });

    /// <summary>
    /// Deletes a project and everything filed under it — sub-projects included, as the server does —
    /// and queues a <c>project_delete</c>.
    /// </summary>
    public void DeleteProject(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Projects, id) is null)
                return;

            // Descendants too, or the children survive locally as projects nothing can reach.
            var doomed = ProjectTree.WithDescendants(Model.Projects(), [id]);

            var deletes = new List<ResourceKey>();
            foreach (var project in doomed)
                deletes.Add(new ResourceKey(ResourceType.Projects, project));
            deletes.AddRange(Model.Sections().Where(s => s.ProjectId is { } p && doomed.Contains(p)).Select(s => new ResourceKey(ResourceType.Sections, s.Id)));
            deletes.AddRange(Model.Items().Where(i => i.ProjectId is { } p && doomed.Contains(p)).Select(i => new ResourceKey(ResourceType.Items, i.Id)));

            RemoveAll("project_delete", id, deletes);
        }
    }

    /// <summary>Creates a section within a project and queues a <c>section_add</c>.</summary>
    public string AddSection(string name, string projectId)
    {
        lock (_gate)
        {
            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var args = new JsonObject { ["name"] = name, ["project_id"] = projectId };
            PromoteReferences(args);

            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("section_add", args, tempId, null, [new StoredResource(ResourceType.Sections, tempId, obj.ToJsonString())], []);
            Model.Upsert(ResourceType.Sections, tempId, obj);
            return tempId;
        }
    }

    public void RenameSection(string id, string name)
        => UpdateResource(ResourceType.Sections, "section_update", id, new JsonObject { ["name"] = name });

    /// <summary>Deletes a section and the tasks in it, and queues a <c>section_delete</c>.</summary>
    public void DeleteSection(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Sections, id) is null)
                return;

            var deletes = new List<ResourceKey> { new(ResourceType.Sections, id) };
            deletes.AddRange(Model.Items().Where(i => i.SectionId == id).Select(i => new ResourceKey(ResourceType.Items, i.Id)));

            RemoveAll("section_delete", id, deletes);
        }
    }

    // ---- What the account may do -------------------------------------------------------------------

    /// <summary>What the account may do to every one of some tasks.</summary>
    /// <remarks>
    /// A completed task out of the archive is asked about like any other, since it can be reopened.
    /// One that isn't held at all rules nothing out.
    /// </remarks>
    /// <param name="ids">The tasks, by any names they've gone by</param>
    /// <returns>What it may do to all of them, which is everything when there are none</returns>
    public ProjectActions ActionsOnTasks(IReadOnlyList<string> ids)
    {
        lock (_gate)
        {
            return ids.Aggregate(ProjectActions.All, (allowed, id) => allowed & OnTask(Promoted(id)).Allowed);
        }
    }

    /// <summary>What the account may do in a project.</summary>
    /// <param name="id">The project, by any name it's gone by, or null for the Inbox</param>
    /// <returns>Everything it may do, which is everything there is for a project that isn't held</returns>
    public ProjectActions ActionsInProject(string? id)
    {
        lock (_gate)
        {
            return InProject(id).Allowed;
        }
    }

    /// <summary>What the account may do in the project a section belongs to.</summary>
    /// <param name="id">The section, by any name it's gone by</param>
    /// <returns>Everything it may do</returns>
    public ProjectActions ActionsInSection(string id)
    {
        lock (_gate)
        {
            return InProject(ProjectOfSection(id)).Allowed;
        }
    }

    /// <summary>Why something can't be done to some tasks, when it can't.</summary>
    /// <param name="ids">The tasks, by any names they've gone by</param>
    /// <param name="needed">What it'd take</param>
    /// <returns>The reason, naming the first project that refuses, or null when it can be done to all of them</returns>
    public string? RefusalForTasks(IReadOnlyList<string> ids, ProjectActions needed)
    {
        lock (_gate)
        {
            return ids.Select(id => RefusalOf(OnTask(Promoted(id)), needed)).FirstOrDefault(why => why is not null);
        }
    }

    /// <summary>Why something can't be done in a project, when it can't.</summary>
    /// <param name="id">The project, by any name it's gone by, or null for the Inbox</param>
    /// <param name="needed">What it'd take</param>
    /// <returns>The reason, or null when it can be done</returns>
    public string? RefusalInProject(string? id, ProjectActions needed)
    {
        lock (_gate)
        {
            return RefusalOf(InProject(id), needed);
        }
    }

    /// <summary>Why something can't be done in the project a section belongs to, when it can't.</summary>
    /// <param name="id">The section, by any name it's gone by</param>
    /// <param name="needed">What it'd take</param>
    /// <returns>The reason, or null when it can be done</returns>
    public string? RefusalInSection(string id, ProjectActions needed)
    {
        lock (_gate)
        {
            return RefusalOf(InProject(ProjectOfSection(id)), needed);
        }
    }

    /// <summary>Why a task or project can't be commented on, when it's the project that won't have it.</summary>
    /// <param name="ownerId">The task or project, by any name it's gone by</param>
    /// <returns>The reason, or null when the project allows it</returns>
    public string? CommentRefusal(string ownerId)
    {
        lock (_gate)
        {
            return RefusalOf(InProject(ProjectOfOwner(Promoted(ownerId))), ProjectActions.Comment);
        }
    }

    /// <summary>
    /// Why a comment can't be changed, deleted or have its file taken off, when that's because
    /// somebody else posted it.
    /// </summary>
    /// <remarks>
    /// Todoist only lets a comment be deleted by whoever posted it. Left to the server to refuse, the
    /// change would be on screen as though it had been made, and then undone.
    ///
    /// One that names nobody hasn't synced yet, so it's the account's own. One that names somebody
    /// while the cache can't say whose account this is counts as somebody else's: a cache like that
    /// is synced afresh, which settles it, and a file deleted meanwhile couldn't be got back.
    /// </remarks>
    /// <param name="comment">The comment</param>
    /// <returns>The reason, or null when it's the account's own</returns>
    public string? CommentChangeRefusal(Comment comment)
    {
        lock (_gate)
        {
            var me = Projections.ToUserId(Model.Get(ResourceType.User, ResourceType.User));
            return comment.PostedUid is { } poster && poster != me ? Strings.RefusedOthersComment : null;
        }
    }

    /// <summary>A project, and what the account may do in it.</summary>
    /// <param name="id">The project, or null for the Inbox</param>
    private (Project? Project, ProjectActions Allowed) InProject(string? id)
    {
        if (id is null || Model.Get(ResourceType.Projects, Promoted(id)) is not { } json)
        {
            return (null, ProjectActions.All);
        }

        var project = Projections.ToProject(json);
        var workspace = project.WorkspaceId is { } workspaceId ? Model.Get(ResourceType.Workspaces, workspaceId) : null;

        return (project, ProjectAccess.Of(project, workspace is null ? null : JsonRead.String(workspace, "role")));
    }

    /// <summary>A task's project, and what the account may do to that task.</summary>
    /// <param name="id">The task, already promoted</param>
    private (Project? Project, ProjectActions Allowed) OnTask(string id)
    {
        if ((Model.Get(ResourceType.Items, id) ?? _completed.GetValueOrDefault(id)) is not { } json)
        {
            return (null, ProjectActions.All);
        }

        var (project, allowed) = InProject(JsonRead.String(json, "project_id"));
        if (allowed.HasFlag(ProjectActions.CompleteTasks)) return (project, allowed);

        var me = Projections.ToUserId(Model.Get(ResourceType.User, ResourceType.User));

        return (project, ProjectAccess.OnTask(allowed, me is not null && Projections.ToTaskItem(json).ResponsibleUid == me));
    }

    /// <summary>The project a section belongs to, or null when the section isn't held.</summary>
    /// <param name="id">The section, by any name it's gone by</param>
    private string? ProjectOfSection(string id)
        => Model.Get(ResourceType.Sections, Promoted(id)) is { } json ? JsonRead.String(json, "project_id") : null;

    private bool ProjectPermits(string? id, ProjectActions needed) => InProject(id).Allowed.HasFlag(needed);

    private bool TaskPermits(string id, ProjectActions needed) => OnTask(id).Allowed.HasFlag(needed);

    /// <summary>Whether a project or section can be moved among those beside it.</summary>
    /// <remarks>
    /// Only a section is asked about. The projects that can be moved are the account's own, and
    /// putting those in order is about the account's list rather than anything in one of them.
    /// </remarks>
    private bool ReorderPermitted(Reorder kind, string id)
        => kind != Reorder.Sections || ProjectPermits(ProjectOfSection(id), ProjectActions.EditTasks);

    /// <summary>Why a project won't have something done in it, when it won't.</summary>
    /// <param name="at">The project, and what it allows</param>
    /// <param name="needed">What it'd take</param>
    /// <returns>The reason, or null when it's allowed</returns>
    private static string? RefusalOf((Project? Project, ProjectActions Allowed) at, ProjectActions needed)
    {
        if (at.Project is not { } project || at.Allowed.HasFlag(needed)) return null;

        var why = project.IsFrozen ? Strings.RefusedFrozen : needed switch
        {
            ProjectActions.CompleteTasks => Strings.RefusedComplete,
            ProjectActions.Comment => Strings.RefusedComment,
            ProjectActions.Rename or ProjectActions.EditProject => Strings.RefusedProject,
            ProjectActions.Delete => Strings.RefusedDeleteProject,
            _ => Strings.RefusedTasks,
        };

        return string.Format(CultureInfo.CurrentCulture, why, project.Name);
    }

    /// <summary>Refuses to go on when a project doesn't allow something.</summary>
    /// <param name="projectId">The project, or null for the Inbox</param>
    /// <param name="needed">What it'd take</param>
    /// <exception cref="NotPermittedException">It isn't allowed</exception>
    private void Require(string? projectId, ProjectActions needed) => Require(InProject(projectId), needed);

    private static void Require((Project? Project, ProjectActions Allowed) at, ProjectActions needed)
    {
        if (RefusalOf(at, needed) is { } why) throw new NotPermittedException(why);
    }

    /// <summary>
    /// Refuses a command the account isn't allowed to send, going by the project of whatever it's about.
    /// </summary>
    /// <remarks>
    /// The commands left out are the ones no project has a say in, such as a label's, and starring a
    /// project, which is the account's own business.
    /// </remarks>
    /// <param name="type">The command's type</param>
    /// <param name="args">What it'd be sent with</param>
    /// <exception cref="NotPermittedException">It isn't allowed</exception>
    private void RequireAllowed(string type, JsonObject args)
    {
        switch (type)
        {
            case "item_add" or "section_add":
                Require(DestinationOf(args), ProjectActions.EditTasks);
                break;

            case "item_update" or "item_delete":
                Require(OnTask(Named("id")), ProjectActions.EditTasks);
                break;

            case "item_close" or "item_uncomplete":
                Require(OnTask(Named("id")), ProjectActions.CompleteTasks);
                break;

            case "item_move":
                Require(OnTask(Named("id")), ProjectActions.EditTasks);
                Require(DestinationOf(args), ProjectActions.EditTasks);
                break;

            // Every one in a reorder is a sibling of the rest, so they share a project.
            case "item_reorder" when FirstPlaced(args, Reorder.Items) is { } task:
                Require(OnTask(task), ProjectActions.EditTasks);
                break;

            case "section_reorder" when FirstPlaced(args, Reorder.Sections) is { } section:
                Require(ProjectOfSection(section), ProjectActions.EditTasks);
                break;

            case "section_update" or "section_delete":
                Require(ProjectOfSection(Named("id")), ProjectActions.EditTasks);
                break;

            case "project_update":
                if (args.ContainsKey("name")) Require(Named("id"), ProjectActions.Rename);
                if (args.ContainsKey("description")) Require(Named("id"), ProjectActions.EditProject);
                break;

            case "project_delete":
                Require(Named("id"), ProjectActions.Delete);
                break;

            case "note_add":
                Require(CommentedProject(args), ProjectActions.Comment);
                break;

            case "note_update" or "note_delete":
                if ((Model.Get(ResourceType.Notes, Named("id")) ?? Model.Get(ResourceType.ProjectNotes, Named("id"))) is { } comment)
                {
                    Require(CommentedProject(comment), ProjectActions.Comment);
                    if (CommentChangeRefusal(Projections.ToComment(comment)) is { } why) throw new NotPermittedException(why);
                }

                break;

            case "reminder_add":
                Require(OnTask(Named("item_id")), ProjectActions.Remind);
                break;

            case "reminder_delete":
                if (Model.Get(ResourceType.Reminders, Named("id")) is { } reminder && JsonRead.String(reminder, "item_id") is { } reminded)
                {
                    Require(OnTask(Promoted(reminded)), ProjectActions.Remind);
                }

                break;
        }

        string Named(string field) => JsonRead.String(args, field) ?? string.Empty;
    }

    /// <summary>The project a comment is on, or the one its task is in.</summary>
    /// <param name="comment">The comment, or what one would be sent with</param>
    /// <returns>The project's id, or null for a task in the Inbox</returns>
    private string? CommentedProject(JsonObject comment)
        => JsonRead.String(comment, "item_id") is { } task
            ? Model.Get(ResourceType.Items, Promoted(task)) is { } json ? JsonRead.String(json, "project_id") : null
            : JsonRead.String(comment, "project_id");

    /// <summary>The project an add or a move puts something in, from whichever place it names.</summary>
    /// <param name="args">What the command would be sent with</param>
    /// <returns>The project's id, or null for the Inbox</returns>
    private string? DestinationOf(JsonObject args)
    {
        // A sub-task lives where its parent does, and a section's tasks where the section does,
        // whatever else is named along with them.
        if (JsonRead.String(args, "parent_id") is { } parent && Model.Get(ResourceType.Items, Promoted(parent)) is { } json)
        {
            return JsonRead.String(json, "project_id");
        }

        if (JsonRead.String(args, "section_id") is { } section && ProjectOfSection(section) is { } project)
        {
            return project;
        }

        return JsonRead.String(args, "project_id");
    }

    /// <summary>The first thing a reorder places, or null when it places nothing.</summary>
    private static string? FirstPlaced(JsonObject args, Reorder kind)
        => args[kind.Field] is JsonArray { Count: > 0 } placed && placed[0] is JsonObject first ? JsonRead.String(first, "id") : null;

    // ---- Reminders ---------------------------------------------------------------------------------

    /// <summary>
    /// Adds a reminder a set number of minutes before the task falls due, and queues a
    /// <c>reminder_add</c>.
    /// </summary>
    public string? AddRelativeReminder(string itemId, int minutesBefore)
        => AddReminder(itemId, new JsonObject
        {
            ["item_id"] = itemId,
            ["type"] = "relative",
            ["minute_offset"] = minutesBefore,
        });

    /// <summary>Adds a reminder for a moment of its own, and queues a <c>reminder_add</c>.</summary>
    public string? AddAbsoluteReminder(string itemId, DateOnly date, TimeOnly time)
        => AddReminder(itemId, new JsonObject
        {
            ["item_id"] = itemId,
            ["type"] = "absolute",
            ["due"] = ItemFields.Due(date, time),
        });

    /// <summary>
    /// Adds a reminder that repeats on a schedule, and queues a <c>reminder_add</c>.
    /// </summary>
    /// <remarks>
    /// An absolute reminder whose due date is words rather than a moment, which the server reads the
    /// way it reads a task's repeat and answers with the next time it fires. Until then the copy held
    /// here has no date at all, only the schedule, which is what it's shown by. The words are English,
    /// the only language a capture reads a reminder in.
    /// </remarks>
    /// <param name="itemId">The task it's on</param>
    /// <param name="schedule">When it repeats, in words the server reads, such as "every sat 9am"</param>
    /// <returns>The new reminder's temporary id, or null when the task isn't one we hold</returns>
    public string? AddRecurringReminder(string itemId, string schedule)
        => AddReminder(itemId, new JsonObject
        {
            ["item_id"] = itemId,
            ["type"] = "absolute",
            ["due"] = new JsonObject
            {
                ["string"] = schedule,
                ["lang"] = "en",
                ["is_recurring"] = true,
            },
        });

    /// <returns>The new reminder's temporary id, or null when the task isn't one we hold.</returns>
    private string? AddReminder(string itemId, JsonObject args)
    {
        lock (_gate)
        {
            // The task this hangs off may have been named by us and renamed by the server since the
            // caller took its id — and here that id is in the arguments as well as in the lookup,
            // so both have to be put right or the server is sent a reminder for a task it has never
            // heard of.
            itemId = Promoted(itemId);
            args["item_id"] = itemId;

            // A reminder on a task we don't have can only fail until it poisons the outbox.
            if (Model.Get(ResourceType.Items, itemId) is null)
                return null;

            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("reminder_add", args, tempId, null, [new StoredResource(ResourceType.Reminders, tempId, obj.ToJsonString())], []);
            Model.Upsert(ResourceType.Reminders, tempId, obj);
            return tempId;
        }
    }

    /// <summary>Removes a reminder, and queues a <c>reminder_delete</c>.</summary>
    /// <returns>False when it's already gone, with nothing queued</returns>
    public bool DeleteReminder(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Reminders, id) is null)
                return false;

            // Through the shared path so the prior takes the form Load recognises as a barrier.
            // Recording one here alone would only hold until the app restarted.
            RemoveAll("reminder_delete", id, [new ResourceKey(ResourceType.Reminders, id)]);
            return true;
        }
    }

    // ---- Comments ----------------------------------------------------------------------------------

    /// <summary>
    /// The comments on a task or a project, oldest first.
    /// </summary>
    /// <remarks>
    /// Ordered by when they were posted, which is the order a conversation reads in. One queued here
    /// and not yet acked has no posted time at all, and sorts last — which is where it belongs, being
    /// the most recent thing said.
    /// </remarks>
    /// <param name="ownerId">The task or project whose comments are wanted</param>
    /// <returns>Its comments, or an empty list when it has none or isn't held</returns>
    public IReadOnlyList<Comment> CommentsFor(string? ownerId)
    {
        if (string.IsNullOrEmpty(ownerId))
            return [];

        lock (_gate)
        {
            var id = Promoted(ownerId);
            return Model.Comments()
                .Where(c => c.OwnerId == id)
                .OrderBy(c => c.PostedAt is null ? 1 : 0)
                .ThenBy(c => c.PostedAt, StringComparer.Ordinal)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <summary>
    /// Whether a comment can be filed against this id — whether it names a task or a project the
    /// account still holds, and may comment on. A completed task out of the archive is held apart
    /// from the model, so it isn't one of those.
    /// </summary>
    public bool CanComment(string? ownerId)
    {
        if (string.IsNullOrEmpty(ownerId))
            return false;

        lock (_gate)
        {
            var id = Promoted(ownerId);
            return OwnerFieldFor(id) is not null && ProjectPermits(ProjectOfOwner(id), ProjectActions.Comment);
        }
    }

    /// <summary>
    /// The plan that limits a file put on this task or project: its workspace's in a workspace
    /// project, whatever the account's own allows, and the account's anywhere else.
    /// </summary>
    /// <param name="ownerId">The task or project the file's going on</param>
    /// <returns>The limits, null when Todoist hasn't said, and whether they're a workspace's</returns>
    public (PlanLimits? Limits, bool FromWorkspace) UploadLimitsFor(string? ownerId)
    {
        lock (_gate)
        {
            if (ownerId is null || WorkspaceProjectOf(Promoted(ownerId))?.WorkspaceId is not { } workspaceId)
            {
                return (Model.PlanLimits(), false);
            }

            var workspace = Model.Get(ResourceType.Workspaces, workspaceId);
            return (workspace is null ? null : Projections.ToWorkspace(workspace).Limits, true);
        }
    }

    /// <summary>Adds a comment to a task or a project and queues a <c>note_add</c>.</summary>
    /// <param name="ownerId">The task or project to comment on</param>
    /// <param name="content">The comment, as markdown</param>
    /// <returns>The new comment's temporary id, or null when the owner isn't held</returns>
    public string? AddComment(string ownerId, string content)
    {
        lock (_gate)
        {
            var id = Promoted(ownerId);

            if (OwnerFieldFor(id) is not { } owner)
                return null;

            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var args = new JsonObject { [owner.Key] = id, ["content"] = content };
            PromoteReferences(args);

            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("note_add", args, tempId, null, [new StoredResource(owner.Type, tempId, obj.ToJsonString())], []);
            Model.Upsert(owner.Type, tempId, obj);
            return tempId;
        }
    }

    /// <summary>
    /// Adds a comment carrying a file, uploading it first.
    /// </summary>
    /// <remarks>
    /// The one write in Termyn that isn't purely a queued command, and the one that needs a
    /// connection. The upload has to finish before the <c>note_add</c> can be queued, because the
    /// command needs the <c>file_url</c> the upload returns — so there is nothing to write down
    /// until the network has answered.
    ///
    /// Nothing is queued if the upload fails. A comment queued without its file would sync as a
    /// comment that quietly lost its attachment, which is worse than one that didn't happen.
    /// </remarks>
    /// <param name="ownerId">The task or project to comment on</param>
    /// <param name="content">The comment, as markdown. May be empty for a file on its own</param>
    /// <param name="file">The file's bytes</param>
    /// <param name="fileName">What to call it on the account</param>
    /// <returns>The new comment's temporary id</returns>
    /// <exception cref="TodoistNetworkException">Todoist was unreachable, timed out, or returned an error status.</exception>
    /// <exception cref="TodoistAuthException">The token was rejected (401), there's none, or it can't be read just now.</exception>
    /// <exception cref="NotPermittedException">
    /// The account can't comment there. Nothing was uploaded, unless that changed while the file was on
    /// its way, and then the upload's been deleted if Todoist could be reached
    /// </exception>
    public async Task<string?> AddCommentWithFileAsync(string ownerId, string content, Stream file, string fileName, CancellationToken ct = default)
    {
        string token;
        string? projectId;
        lock (_gate)
        {
            if (OwnerFieldFor(Promoted(ownerId)) is null)
                return null;

            // Before the upload rather than when the comment's queued, which is after it: a file
            // sent up for a comment that can't be posted would be left on the account with nothing
            // pointing at it.
            Require(ProjectOfOwner(Promoted(ownerId)), ProjectActions.Comment);

            token = TokenOrThrow();
            projectId = WorkspaceProjectOf(Promoted(ownerId))?.Id;
        }

        // Outside the gate, as every network call is: this one can take a minute on a large file,
        // and holding the model shut for it would stop the UI reading anything at all.
        JsonObject attachment;
        try
        {
            attachment = await _api.UploadAsync(token, file, fileName, projectId, ct);
        }
        catch (TodoistAuthException)
        {
            lock (_gate)
                ForgetRejectedToken(token);
            throw;
        }

        // Called off while the answer was on its way back: the window going, or the account being
        // let go of. The file is on Todoist, but nothing's posted, which is what calling it off asks
        // for, and nothing lands on whatever account the engine is holding by the time this runs.
        ct.ThrowIfCancellationRequested();

        try
        {
            return PostUploaded(ownerId, content, attachment);
        }
        catch (NotPermittedException)
        {
            // A sync during the upload brought word that the account can't comment there any more.
            await LetGoOfUploadAsync(attachment, ct);
            throw;
        }
    }

    /// <summary>Queues the comment a file was uploaded for.</summary>
    /// <param name="ownerId">The task or project to comment on</param>
    /// <param name="content">The comment, as markdown</param>
    /// <param name="attachment">What the upload answered with</param>
    /// <returns>The new comment's temporary id, or null when what it was going on has gone</returns>
    /// <exception cref="NotPermittedException">The account can't comment there any more</exception>
    private string? PostUploaded(string ownerId, string content, JsonObject attachment)
    {
        lock (_gate)
        {
            var id = Promoted(ownerId);

            // Checked again on the way back in. The upload took time, and the task it was going on
            // may have been deleted — here or on the web — while it was in flight.
            if (OwnerFieldFor(id) is not { } owner)
                return null;

            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var args = new JsonObject
            {
                [owner.Key] = id,
                ["content"] = content,
                ["file_attachment"] = attachment.DeepClone(),
            };
            PromoteReferences(args);

            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("note_add", args, tempId, null, [new StoredResource(owner.Type, tempId, obj.ToJsonString())], []);
            Model.Upsert(owner.Type, tempId, obj);
            return tempId;
        }
    }

    /// <summary>
    /// Deletes an upload whose comment turned out not to be allowed, so it isn't left on the account
    /// with nothing pointing at it.
    /// </summary>
    /// <remarks>
    /// Tried once and left at that. What the user needs to hear is that the comment was refused, and
    /// a connection that's also gone isn't something they can act on.
    /// </remarks>
    /// <param name="attachment">What the upload answered with</param>
    private async Task LetGoOfUploadAsync(JsonObject attachment, CancellationToken ct)
    {
        if (JsonRead.String(attachment, "file_url") is not { } url) return;

        try
        {
            await DeleteUploadAsync(url, ct);
        }
        catch (Exception ex) when (ex is TodoistNetworkException or TodoistAuthException or OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Takes the file off a comment, leaving what was said, and has the upload deleted once Todoist has
    /// accepted that.
    /// </summary>
    /// <remarks>
    /// The comment's change goes through the outbox like any other write, and works offline. The
    /// upload's delete can't be undone, which is why the caller confirms first and why it waits: see
    /// <see cref="_heldUploads"/>.
    /// </remarks>
    /// <param name="commentId">The comment</param>
    /// <returns>False when there was no file to take off</returns>
    /// <exception cref="NotPermittedException">The comment isn't the account's to change</exception>
    public bool DetachFile(string commentId)
    {
        lock (_gate)
        {
            var id = Promoted(commentId);
            if (CommentTypeOf(id) is not { } type || Model.Get(type, id)?["file_attachment"] is not JsonObject file)
            {
                return false;
            }

            // Null rather than removed: the field has to reach the server as cleared, and a command
            // that simply omits it is a command that changes nothing.
            UpdateResource(type, "note_update", id, new JsonObject { ["file_attachment"] = null }, JsonRead.String(file, "file_url"));
            return true;
        }
    }

    /// <summary>
    /// Deletes an uploaded file from the account.
    /// </summary>
    /// <remarks>
    /// Straight to the server, because Todoist has no command for it and so the outbox has nowhere
    /// to put it. It fails when there's no connection, rather than waiting for one, and it isn't
    /// reversible when it succeeds. For an upload no comment ever had; one being taken off a comment
    /// goes through <see cref="DetachFile"/>, which waits for the comment's change first.
    /// </remarks>
    /// <exception cref="TodoistNetworkException">Todoist was unreachable, timed out, or returned an error status.</exception>
    /// <exception cref="TodoistAuthException">The token was rejected, there's none, or it can't be read just now.</exception>
    public async Task DeleteUploadAsync(string fileUrl, CancellationToken ct = default)
    {
        string token;
        lock (_gate)
        {
            token = TokenOrThrow();
        }

        try
        {
            await _api.DeleteUploadAsync(token, fileUrl, ct);
        }
        catch (TodoistAuthException)
        {
            lock (_gate)
                ForgetRejectedToken(token);
            throw;
        }
    }

    /// <summary>Rewrites a comment and queues a <c>note_update</c>.</summary>
    public void EditComment(string id, string content)
    {
        lock (_gate)
        {
            var promoted = Promoted(id);
            if (CommentTypeOf(promoted) is not { } type)
                return;

            UpdateResource(type, "note_update", promoted, new JsonObject { ["content"] = content });
        }
    }

    /// <summary>
    /// Deletes a comment and queues a <c>note_delete</c>.
    /// </summary>
    /// <remarks>
    /// A barrier for undo, as every delete is: Todoist has no undelete, so once the server has this
    /// there is nothing to reverse it with.
    /// </remarks>
    public void DeleteComment(string id)
    {
        lock (_gate)
        {
            var promoted = Promoted(id);
            if (CommentTypeOf(promoted) is not { } type)
                return;

            RemoveAll("note_delete", promoted, [new ResourceKey(type, promoted)]);
        }
    }

    /// <summary>
    /// Which field names a comment's owner, and which resource type such a comment is filed under.
    /// </summary>
    /// <returns>The pair, or null when nothing held answers to this id</returns>
    private (string Key, string Type)? OwnerFieldFor(string ownerId)
    {
        if (Model.Get(ResourceType.Items, ownerId) is not null)
            return ("item_id", ResourceType.Notes);

        if (Model.Get(ResourceType.Projects, ownerId) is not null)
            return ("project_id", ResourceType.ProjectNotes);

        return null;
    }

    /// <summary>The workspace project a comment's owner is in, or is.</summary>
    /// <param name="ownerId">The task or project, by its current id</param>
    /// <returns>The project, or null when it's one of the account's own or isn't held</returns>
    private Project? WorkspaceProjectOf(string ownerId)
    {
        return ProjectOfOwner(ownerId) is { } projectId
            && Model.Get(ResourceType.Projects, Promoted(projectId)) is { } json
            && Projections.ToProject(json) is { WorkspaceId: not null } project
                ? project
                : null;
    }

    /// <summary>The project a comment's owner is in, or is.</summary>
    /// <param name="ownerId">The task or project, by its current id</param>
    /// <returns>The project's id, or null for a task that names none</returns>
    private string? ProjectOfOwner(string ownerId)
        => Model.Get(ResourceType.Items, ownerId) is { } item ? JsonRead.String(item, "project_id") : ownerId;

    /// <summary>Where a comment is filed, or null when the id isn't one.</summary>
    private string? CommentTypeOf(string id)
        => Model.Find(id) is { } found && ResourceType.IsComments(found.Type) ? found.Type : null;

    // ---- Labels ------------------------------------------------------------------------------------

    /// <summary>
    /// Replaces the labels on a task and queues an <c>item_update</c>. Tasks carry labels by name,
    /// so this is the whole set rather than a delta — Todoist has no add-one-label command.
    /// </summary>
    public void SetItemLabels(string id, IReadOnlyList<string> labels)
    {
        var array = new JsonArray();
        foreach (var label in labels.Distinct(StringComparer.OrdinalIgnoreCase))
            array.Add(label);

        UpdateItem(id, new JsonObject { ["labels"] = array });
    }

    /// <summary>Creates a label optimistically and queues a <c>label_add</c>.</summary>
    public string AddLabel(string name)
    {
        lock (_gate)
        {
            var tempId = "t-" + Guid.NewGuid().ToString("N");
            var args = new JsonObject { ["name"] = name };

            var obj = args.DeepClone().AsObject();
            obj["id"] = tempId;

            Persist("label_add", args, tempId, null, [new StoredResource(ResourceType.Labels, tempId, obj.ToJsonString())], []);
            Model.Upsert(ResourceType.Labels, tempId, obj);
            return tempId;
        }
    }

    /// <summary>
    /// Renames a label and queues a <c>label_update</c>. The tasks wearing it are left alone here:
    /// they hold the label by name, and only the server knows whether the rename carried across to
    /// them. Whatever it reports on the next sync is the truth, and inventing it locally would risk
    /// showing labels that don't exist on the account.
    /// </summary>
    public void RenameLabel(string id, string name)
        => UpdateResource(ResourceType.Labels, "label_update", id, new JsonObject { ["name"] = name });

    /// <summary>The ids of the account's own labels among some lists of label names.</summary>
    /// <param name="lists">The lists</param>
    /// <returns>Each name held as a label, with its id, or null when there are none</returns>
    private JsonObject? LabelIds(params JsonNode?[] lists)
    {
        JsonObject? ids = null;

        foreach (var name in lists.OfType<JsonArray>().SelectMany(l => l.OfType<JsonValue>()).Select(v => v.ToString()))
        {
            if (ids?.ContainsKey(name) != true && HeldLabelId(name) is { } id) (ids ??= [])[name] = id;
        }

        return ids;
    }

    /// <summary>The id of the account's own label of a name.</summary>
    /// <param name="name">The name</param>
    /// <returns>The id, or null when no label of the account's has it</returns>
    private string? HeldLabelId(string name)
    {
        foreach (var raw in Model.All(ResourceType.Labels))
        {
            var label = Projections.ToLabel(raw);
            if (string.Equals(label.Name, name, StringComparison.OrdinalIgnoreCase)) return label.Id;
        }

        return null;
    }

    /// <summary>A task's labels as undo keeps them: each of the account's own with its id.</summary>
    /// <remarks>
    /// A task names its labels, and a name can change after an edit: the label renamed, here or
    /// elsewhere, or deleted. Todoist makes a label for a name it doesn't know, so an undo that put
    /// back the old name would make the label again under it.
    /// </remarks>
    /// <param name="labels">The names, or labels already kept this way</param>
    /// <param name="idOf">Finds the id of a label by its name</param>
    /// <returns>The labels, each one the account's own as its name and id, the rest as names</returns>
    private static JsonNode? Identified(JsonNode? labels, Func<string, string?> idOf)
    {
        if (labels is not JsonArray names) return labels?.DeepClone();

        var kept = new JsonArray();
        foreach (var entry in names)
        {
            kept.Add(entry is JsonValue value && idOf(value.ToString()) is { } id
                ? new JsonObject { ["name"] = value.ToString(), ["id"] = id }
                : entry?.DeepClone());
        }

        return kept;
    }

    /// <summary>Some fields for undo to keep, with their labels kept as <see cref="Identified"/> keeps them.</summary>
    /// <param name="fields">The fields, which this changes</param>
    /// <returns>The same fields</returns>
    private JsonObject Identify(JsonObject fields)
    {
        if (fields.TryGetPropertyValue("labels", out var labels)) fields["labels"] = Identified(labels, HeldLabelId);
        return fields;
    }

    /// <summary>Labels undo kept, as they're called now.</summary>
    /// <param name="labels">The labels, as <see cref="Identified"/> keeps them</param>
    /// <returns>
    /// Their names now. One whose label has gone is left out, unless a label of its name has been
    /// made since
    /// </returns>
    private JsonNode? CurrentLabels(JsonNode? labels)
    {
        if (labels is not JsonArray kept) return labels?.DeepClone();

        var names = new JsonArray();
        foreach (var entry in kept)
        {
            if (entry is not JsonObject label)
            {
                names.Add(entry?.DeepClone());
            }
            else if (label["id"]?.ToString() is { } id && Model.Get(ResourceType.Labels, Promoted(id)) is { } held)
            {
                names.Add(Projections.ToLabel(held).Name);
            }
            else if (label["name"]?.ToString() is { } name && HeldLabelId(name) is not null)
            {
                names.Add(name);
            }
        }

        return names;
    }

    public void SetLabelFavorite(string id, bool favorite)
        => UpdateResource(ResourceType.Labels, "label_update", id, new JsonObject { ["is_favorite"] = favorite });

    /// <summary>
    /// Deletes a label and queues a <c>label_delete</c>. Todoist takes the label off every task as
    /// well, so the tasks that wore it are updated locally to match — otherwise they would keep
    /// showing a label the account no longer has.
    /// </summary>
    public void DeleteLabel(string id)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(ResourceType.Labels, id) is not { } label)
                return;

            var name = Projections.ToLabel(label).Name;
            var priors = new JsonArray
            {
                new JsonObject { ["type"] = ResourceType.Labels, ["resource"] = label.DeepClone() },
            };

            // The tasks change too, so their prior state belongs on the command: reverting has to
            // put the label back on them, not just recreate the label itself.
            var upserts = new List<StoredResource>();
            foreach (var raw in Model.All(ResourceType.Items).ToList())
            {
                var item = Projections.ToTaskItem(raw);
                if (!item.Labels.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;

                priors.Add(new JsonObject { ["type"] = ResourceType.Items, ["resource"] = raw.DeepClone() });

                var stripped = raw.DeepClone().AsObject();
                var kept = new JsonArray();
                foreach (var remaining in item.Labels.Where(l => !string.Equals(l, name, StringComparison.OrdinalIgnoreCase)))
                    kept.Add(remaining);
                stripped["labels"] = kept;

                upserts.Add(new StoredResource(ResourceType.Items, item.Id, stripped.ToJsonString()));
            }

            // cascade "all" is Todoist's default; sending it makes the intent explicit in the outbox.
            var args = new JsonObject { ["id"] = id, ["cascade"] = "all" };
            var cmd = Persist("label_delete", args, null, priors.ToJsonString(), upserts, [new ResourceKey(ResourceType.Labels, id)]);

            foreach (var upsert in upserts)
                Model.Upsert(upsert.Type, upsert.Id, JsonNode.Parse(upsert.Json)!.AsObject());
            Model.Remove(ResourceType.Labels, id);

            // Reversible only while it's still queued. Once the server has it there is no undelete,
            // so Ctrl+Z stops here rather than reaching past to something else.
            RecordUndoBarrier(cmd);
        }
    }

    /// <summary>
    /// Queues a delete that removes several resources at once, keeping every one of them as the
    /// command's prior state so reverting restores the contents and not just the container.
    /// </summary>
    private void RemoveAll(string commandType, string id, IReadOnlyList<ResourceKey> deletes)
    {
        var priors = new JsonArray();
        foreach (var key in deletes)
        {
            if (Model.Get(key.Type, key.Id) is { } resource)
                priors.Add(new JsonObject { ["type"] = key.Type, ["resource"] = resource.DeepClone() });
        }

        var cmd = Persist(commandType, new JsonObject { ["id"] = id }, null, priors.ToJsonString(), [], deletes);
        foreach (var key in deletes)
            Model.Remove(key.Type, key.Id);

        // Destructive, and not something Undo can reverse once the server has it: Todoist has no
        // undelete. Mark the point so Ctrl+Z reports that rather than reaching past it.
        RecordUndoBarrier(cmd);
    }

    /// <summary>Applies changed fields to a non-task resource and queues its update command.</summary>
    /// <param name="upload">An upload to delete once the change is accepted, or null for none</param>
    private void UpdateResource(string type, string commandType, string id, JsonObject changes, string? upload = null)
    {
        lock (_gate)
        {
            id = Promoted(id);

            if (Model.Get(type, id) is not { } existing)
                return;

            var prior = existing.ToJsonString();
            var updated = existing.DeepClone().AsObject();
            foreach (var kv in changes)
                updated[kv.Key] = kv.Value?.DeepClone();

            var args = changes.DeepClone().AsObject();
            args["id"] = id;

            Persist(commandType, args, null, prior, [new StoredResource(type, id, updated.ToJsonString())], [], upload: upload);
            Model.Upsert(type, id, updated);
        }
    }

    /// <summary>Applies a new order to the given tasks, numbering them consecutively.</summary>
    public void ReorderItems(IReadOnlyList<string> orderedIds)
    {
        lock (_gate)
            ReorderLocked(Reorder.Items, orderedIds);
    }

    private void ReorderLocked(Reorder kind, IReadOnlyList<string> orderedIds)
    {
        var entries = new JsonArray();
        var upserts = new List<StoredResource>();
        var updated = new List<(string Id, JsonObject Json)>();
        var priors = new JsonArray();

        var order = 0;
        foreach (var id in orderedIds.Distinct(StringComparer.Ordinal))
        {
            // Skip ids we no longer hold: sending them would fail forever in the outbox.
            if (Model.Get(kind.Resource, id) is not { } existing)
                continue;

            order++;

            // Only the ones whose position actually changed need sending. Without this a one-place
            // move rewrites and re-persists every sibling there is.
            if (JsonRead.Int(existing, kind.Order) == order)
                continue;

            entries.Add(new JsonObject { ["id"] = id, [kind.Order] = order });
            priors.Add(existing.DeepClone());

            var clone = existing.DeepClone().AsObject();
            clone[kind.Order] = order;
            upserts.Add(new StoredResource(kind.Resource, id, clone.ToJsonString()));
            updated.Add((id, clone));
        }

        if (entries.Count == 0)
            return;

        Persist(kind.Command, new JsonObject { [kind.Field] = entries }, null, priors.ToJsonString(), upserts, []);
        foreach (var (id, json) in updated)
            Model.Upsert(kind.Resource, id, json);
    }

    /// <summary>
    /// Reverses the most recent completion, deletion or edit. If its command hasn't been sent it is
    /// simply dropped and the resource restored; if it has, the opposite command is issued.
    /// </summary>
    /// <remarks>
    /// An edit is one to a task's name, priority, due date, deadline or labels, and only what it
    /// changed goes back: anything else done to the task since stays.
    ///
    /// Writes made together, such as several tasks ticked off at once, are taken back together.
    /// Within a batch, whatever can be reversed is, and the rest is consumed with it. What was taken
    /// back can be done again with <see cref="Redo()"/>, until the next write.
    /// </remarks>
    /// <returns><c>false</c> when there is nothing left to undo, or the task it applied to is gone</returns>
    public bool Undo() => Undo(out _);

    /// <summary>
    /// Reverses the most recent completion, deletion or edit, saying why if the account can't take
    /// some of it back.
    /// </summary>
    /// <remarks>
    /// The account could make the change, and its role has been lowered since, or the project frozen.
    /// What it can't take back is consumed with the rest of the batch: left on the stack, it'd be
    /// refused again on every press, with everything done before it out of reach.
    /// </remarks>
    /// <param name="refusal">
    /// Why some or all of it was left as it is, or null when nothing was refused. Some of it can still
    /// have been taken back
    /// </param>
    /// <returns><c>false</c> when nothing was taken back</returns>
    /// <seealso cref="Undo()"/>
    public bool Undo(out string? refusal)
    {
        string? why = null;
        refusal = null;

        lock (_gate)
        {
            if (_awaitingToken)
                return false;

            // All of it or none, in one transaction, the way the batch it takes back was made. The
            // reopens and remakes it queues are the undo's, not new writes, so redo survives them.
            var undone = false;
            AllOrNothing(() => KeepingRedo(() => undone = UndoNewest(ref why)));

            refusal = why;
            return undone;
        }
    }

    /// <summary>
    /// Does again what the most recent <see cref="Undo()"/> took back: ticks off what it reopened,
    /// deletes what it brought back and makes again the edits it reversed, all of a batch at once.
    /// </summary>
    /// <remarks>
    /// Made as the writes they were in the first place, so they go on the undo stack again, as one
    /// press, and Ctrl+Z after a redo takes them back once more. A task deleted the first time and
    /// made again by the undo is deleted under the id it has now, sub-tasks and all.
    ///
    /// What's no longer there to do it to — deleted on another device, say, or reopened and ticked
    /// off by hand since — is passed over, and a press that finds nothing at all left to do goes on
    /// to the one before it, the way an undo does.
    /// </remarks>
    /// <returns><c>false</c> when there is nothing left to redo</returns>
    public bool Redo() => Redo(out _, out _);

    /// <summary>
    /// Does again what the most recent <see cref="Undo()"/> took back, saying what it ticked off, and
    /// why if the account can't do some of it again.
    /// </summary>
    /// <param name="ticked">
    /// The sub-tasks ticked off along with each task the redo ticked off here, by its id, as
    /// <see cref="CompleteItems"/> gives them. Empty for a redo that ticked nothing off
    /// </param>
    /// <param name="refusal">Why some or all of it wasn't done again, as for <see cref="Undo(out string?)"/></param>
    /// <returns><c>false</c> when nothing was done again</returns>
    /// <seealso cref="Redo()"/>
    public bool Redo(out IReadOnlyDictionary<string, IReadOnlyList<string>> ticked, out string? refusal)
    {
        var closed = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        ticked = closed;
        string? why = null;
        refusal = null;

        lock (_gate)
        {
            if (_awaitingToken)
                return false;

            var redone = false;
            AllOrNothing(() => KeepingRedo(() => AsOneUndo(() => redone = RedoNewest(closed, ref why))));

            refusal = why;
            return redone;
        }
    }

    /// <summary>
    /// Makes one of the writes an undo or a redo is made of, going on without it if the account isn't
    /// allowed to.
    /// </summary>
    /// <remarks>
    /// Safe to go on from, since a write is refused before anything's changed. A store that gives out
    /// still takes the whole press back with it.
    /// </remarks>
    /// <param name="write">Makes the write, and says whether there was anything to do</param>
    /// <param name="refusal">Given the reason, if it's the first to be refused</param>
    /// <returns>What <paramref name="write"/> said, or false when it was refused</returns>
    private static bool UnlessRefused(Func<bool> write, ref string? refusal)
    {
        try
        {
            return write();
        }
        catch (NotPermittedException refused)
        {
            refusal ??= refused.Message;
            return false;
        }
    }

    /// <summary>Does again the newest press on the redo stack that still has something to do.</summary>
    /// <remarks>Call it holding the gate.</remarks>
    /// <param name="ticked">Where to note each task ticked off, with what went with it</param>
    /// <param name="refusal">Given the reason, if the account can't do some of it again</param>
    /// <returns>False when nothing was done again</returns>
    private bool RedoNewest(Dictionary<string, IReadOnlyList<string>> ticked, ref string? refusal)
    {
        while (_redoStack.Count > 0)
        {
            var steps = _redoStack[^1];
            _redoStack.RemoveAt(_redoStack.Count - 1);

            // Built once for the batch, as a batch of deletes builds it, and a task that went with
            // a parent deleted before it isn't deleted again.
            Dictionary<string, List<string>>? children = null;
            var gone = new HashSet<string>(StringComparer.Ordinal);
            var redone = false;

            foreach (var step in steps)
            {
                redone |= UnlessRefused(() => Again(step), ref refusal);
            }

            if (redone) return true;

            // Not on to the press before it, as when there's nothing left to do: this one had
            // something, and the user should hear why it wasn't done.
            if (refusal is not null) return false;

            bool Again(RedoStep step)
            {
                var id = Promoted(step.Id);

                switch (step.Type)
                {
                    // Checked here, since both would queue a command for a task that isn't held.
                    case "item_close"
                        when Model.Get(ResourceType.Items, id) is { } open && !Projections.ToTaskItem(open).Completed:
                        if (CompleteItem(id) is { } under) ticked[id] = under;
                        return true;

                    case "item_delete" when !gone.Contains(id) && Model.Get(ResourceType.Items, id) is not null:
                        gone.UnionWith(Delete(id, children ??= ChildrenByParent()));
                        return true;

                    case "project_delete" when Model.Get(ResourceType.Projects, id) is not null:
                        DeleteProject(id);
                        return true;

                    case "section_delete" when Model.Get(ResourceType.Sections, id) is not null:
                        DeleteSection(id);
                        return true;

                    case "label_delete" when Model.Get(ResourceType.Labels, id) is not null:
                        DeleteLabel(id);
                        return true;

                    case "item_update" when step is { FromJson: { } from, ToJson: { } to }:
                        return PutFields(id, Fields(from), Fields(to), undoing: false);

                    default:
                        return false;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Lets go of what there was to redo, for something new the user has done. Not for an undo's
    /// own writes, a redo's, or the sync's, which <see cref="KeepingRedo"/> marks.
    /// </summary>
    /// <remarks>
    /// A new thing done is a new course, and what was undone before it isn't on it any more.
    /// <see cref="Persist"/> calls it for every write it takes; anything else the user does that
    /// changes the account without passing through there has to call it too.
    /// </remarks>
    private void ForgetRedo()
    {
        if (!_keepingRedo) _redoStack.Clear();
    }

    /// <summary>
    /// Makes writes that leave the redo stack as it is: an undo's, a redo's, or the sync's own.
    /// </summary>
    /// <remarks>Call it holding the gate. Nested, the outer one decides.</remarks>
    /// <param name="writes">The writes to make</param>
    private void KeepingRedo(Action writes)
    {
        if (_keepingRedo)
        {
            writes();
            return;
        }

        _keepingRedo = true;
        try
        {
            writes();
        }
        finally
        {
            _keepingRedo = false;
        }
    }

    /// <summary>
    /// Takes back the newest batch on the undo stack, or the newest that can still be taken back.
    /// </summary>
    /// <remarks>Call it holding the gate.</remarks>
    /// <param name="refusal">Given the reason, if the account can't take some of it back</param>
    /// <returns>False when there was nothing left to undo, or the task it applied to is gone</returns>
    private bool UndoNewest(ref string? refusal)
    {
        // Keep going past entries that can no longer be reversed — the task was deleted on
        // another device, say — rather than reporting "nothing to undo" with history left.
        while (_undoStack.Count > 0)
        {
            var batch = BatchOf(_undoStack[^1]);
            var undone = false;
            var barred = false;
            var steps = new List<RedoStep>();
            var made = new Dictionary<string, string>(StringComparer.Ordinal);
            var edits = new List<(string Uuid, UndoableWrite Write)>();

            // Newest first, the order the same writes made one at a time would be undone in.
            while (_undoStack.Count > 0 && BatchOf(_undoStack[^1]) == batch)
            {
                // Taken off here rather than by forgetting it, which only looks on the stack for
                // a write it still remembers. Should the two ever fall out of step, a write left
                // on top would be found again on every pass, with the gate held.
                var uuid = _undoStack[^1];
                _undoStack.RemoveAt(_undoStack.Count - 1);
                _undoable.Remove(uuid, out var record);
                _undoBatch.Remove(uuid);

                // Kept until they're all off the stack. A batch can have written to a task twice,
                // and the two are taken back as one.
                if (record?.WrittenJson is not null)
                {
                    edits.Add((uuid, record));
                    continue;
                }

                undone |= UnlessRefused(
                    () =>
                    {
                        var came = UndoOne(uuid, record, steps, made);
                        barred |= came == Reversal.Barred;
                        return came == Reversal.Undone;
                    },
                    ref refusal);
            }

            FollowRemade(made);

            // Every task's queued edits are dropped before any is put back. Dropping one reads the
            // writes queued after it, and putting back queues more, so a task at a time read
            // every one queued for the tasks before it: over a minute for five thousand.
            var queued = edits.Count > 0 ? QueuedEdits.Of(_outbox) : null;
            var dropping = edits.GroupBy(e => Promoted(e.Write.Id)).Select(task => DropEdits(task.Key, task.ToList(), queued!)).OfType<EditsTaken>().ToList();

            foreach (var taken in dropping)
            {
                undone |= PutBackEdits(taken, steps, ref refusal);
            }

            if (undone)
            {
                // Taken back newest first, so done again the other way round: the order they went.
                steps.Reverse();
                _redoStack.Add(steps);
                return true;
            }

            // A destructive write we can't reverse. Consume it and stop, rather than reaching
            // past it and silently undoing something the user wasn't thinking about. The same for
            // one the account isn't allowed to.
            if (barred || refusal is not null) return false;
        }

        return false;
    }

    /// <summary>What came of trying to reverse one write.</summary>
    private enum Reversal
    {
        /// <summary>Taken back.</summary>
        Undone,

        /// <summary>Nothing left to take back — the task was deleted on another device, say.</summary>
        Gone,

        /// <summary>A write the server has that can't be reversed, which undo mustn't reach past.</summary>
        Barred,
    }

    /// <summary>
    /// Reverses one write that's just come off the undo stack.
    /// </summary>
    /// <param name="uuid">The write's command</param>
    /// <param name="record">What the write recorded, or null when nothing was remembered of it</param>
    /// <param name="steps">Where to note what a redo would do again, when it's taken back</param>
    /// <param name="made">Where to note the new id of each task made again, by its old one</param>
    /// <returns>What came of it</returns>
    private Reversal UndoOne(string uuid, UndoableWrite? record, List<RedoStep> steps, Dictionary<string, string> made)
    {
        // Its undo entry has already been taken off the stack, so the close itself is all that's
        // left to deal with.
        if (record?.Type == "item_close")
        {
            if (!TakeBack(uuid, record)) return Reversal.Gone;

            steps.Add(new RedoStep("item_close", Promoted(record.Id)));
            return Reversal.Undone;
        }

        if (QueuedCommand(uuid) is { InFlight: false } queued)
        {
            // Read off the command rather than the record, whose id is the command's own for a
            // barrier: what a redo deletes or ticks off is what the command named.
            if (ParseArgs(queued)["id"] is JsonValue target)
                steps.Add(new RedoStep(queued.Type, Promoted(target.ToString())));

            RevertLocked(queued);
            return Reversal.Undone;
        }

        if (record is null) return Reversal.Gone;

        if (record.Type == UndoBarrier) return Reversal.Barred;

        // Todoist cannot undelete, so the task is recreated from the state we last held.
        if (record.PriorJson is { } json && TryParseNode(json) is { } node && PriorEntries(node).ToList() is [var first, ..] entries)
        {
            var prior = first["resource"] as JsonObject ?? first;
            var fields = ItemFields.ForRecreate(prior);
            if (fields["content"] is null) return Reversal.Gone;

            var copy = AddItem(fields);
            made[JsonRead.String(prior, "id") ?? record.Id] = copy;

            Remake(entries.Skip(1).Select(e => e["resource"] as JsonObject).OfType<JsonObject>(), made);

            // The copy is what a redo deletes, and its sub-tasks go with it as they went before.
            steps.Add(new RedoStep("item_delete", copy));
            return Reversal.Undone;
        }

        return Reversal.Gone;
    }

    /// <summary>
    /// Points the edits still on the undo stack at the copies of the tasks they were made to.
    /// </summary>
    /// <remarks>
    /// A task brought back from a delete the server has is a new one with a new id. Left on the old
    /// id, an edit made before the delete would be passed over as made to a task that's gone.
    /// </remarks>
    /// <param name="made">The new id of each task made again, by its old one</param>
    private void FollowRemade(Dictionary<string, string> made)
    {
        if (made.Count == 0) return;

        foreach (var (uuid, write) in _undoable.ToList())
        {
            if (write.WrittenJson is null || !made.TryGetValue(Promoted(write.Id), out var copy)) continue;

            _undoable[uuid] = write with { Id = copy };
        }
    }

    /// <summary>What taking back one press's edits to one task has to put back, once the queued ones are dropped.</summary>
    /// <param name="Id">The task</param>
    /// <param name="From">The fields as the edits left them, which labels are worked out from</param>
    /// <param name="To">The fields as they were before the oldest of the edits</param>
    /// <param name="Was">The fields as they were before the undo, which a redo goes back to</param>
    /// <param name="Dropped">Whether any of the edits was dropped from the queue</param>
    private sealed record EditsTaken(string Id, JsonObject From, JsonObject To, JsonObject Was, bool Dropped);

    /// <summary>
    /// Starts taking back the edits one press of undo reaches on one task, by dropping those that
    /// haven't gone from the queue, which puts back what they wrote.
    /// </summary>
    /// <remarks>
    /// The rest are with the server, and <see cref="PutBackEdits"/> queues an edit that sets their
    /// fields to what they were before the oldest of them. One for the lot, rather than one each: a
    /// repeat with a start is set by two writes, and putting back what the second found would have
    /// Todoist read the first one's words again on the way.
    /// </remarks>
    /// <param name="id">The task, already promoted</param>
    /// <param name="edits">The edits, newest first, already off the undo stack</param>
    /// <param name="queued">The edits in the queue as the press found it</param>
    /// <returns>What's left to put back, or null when the task isn't held any more</returns>
    private EditsTaken? DropEdits(string id, List<(string Uuid, UndoableWrite Write)> edits, QueuedEdits queued)
    {
        if (Model.Get(ResourceType.Items, id) is not { } found) return null;

        var from = new JsonObject();
        var to = new JsonObject();

        foreach (var (_, write) in edits)
        {
            foreach (var (field, value) in Fields(write.WrittenJson!))
            {
                if (!from.ContainsKey(field)) from[field] = value?.DeepClone();
            }

            // Older ones over newer, so what's left is what each field was before any of them.
            foreach (var (field, value) in Fields(write.PriorJson!))
            {
                to[field] = value?.DeepClone();
            }
        }

        var fields = to.Select(f => f.Key).ToList();
        var was = Identify(EditedFields.Take(found, fields, fields.Contains("due") && DueIsUnread(id)));

        var dropped = new HashSet<OutboxCommand>();
        foreach (var (uuid, _) in edits)
        {
            if (!queued.ByUuid.TryGetValue(uuid, out var cmd) || !CanDrop(cmd, id)) continue;

            RevertLocked(cmd);
            dropped.Add(cmd);
        }

        if (dropped.Count > 0 && to.TryGetPropertyValue("due", out var due))
        {
            // Dropping them all leaves the due date as it was before the oldest. Dropping some and
            // not others leaves it as the newest still queued wrote it, or as Todoist has it.
            NoteUnread(
                id,
                dropped.Count == edits.Count
                    ? EditedFields.IsUnread(due)
                    : queued.DueByTask.GetValueOrDefault(id)?.LastOrDefault(d => !dropped.Contains(d.Command)).Unread ?? false);
        }

        return new EditsTaken(id, from, to, was, dropped.Count > 0);
    }

    /// <summary>
    /// Finishes taking back one press's edits to one task, by queuing an edit for whatever dropping
    /// them didn't put back.
    /// </summary>
    /// <param name="taken">What <see cref="DropEdits"/> left</param>
    /// <param name="steps">Where to note what a redo would do again</param>
    /// <param name="refusal">Given the reason, if the account can't put back what dropping them didn't</param>
    /// <returns>False when nothing was taken back: it was already as it was, or was refused</returns>
    private bool PutBackEdits(EditsTaken taken, List<RedoStep> steps, ref string? refusal)
    {
        // Still asked when everything was dropped. What dropping puts back is what the queue held
        // as the server's, and that can be a later write's value if it landed while one of these
        // was refused for now.
        var undone = UnlessRefused(() => PutFields(taken.Id, taken.From, taken.To, undoing: true), ref refusal) || taken.Dropped;

        if (!undone || Model.Get(ResourceType.Items, taken.Id) is not { } left) return false;

        var fields = taken.To.Select(f => f.Key);
        steps.Add(new RedoStep("item_update", taken.Id, Identify(EditedFields.Take(left, fields, unread: false)).ToJsonString(), taken.Was.ToJsonString()));
        return true;
    }

    /// <summary>The task edits waiting in the queue, found once for a press of undo.</summary>
    /// <remarks>
    /// Each task's edits are looked up here rather than in the queue. Taking back a large batch half
    /// on its way, searching the queue for each of them read it thousands of times.
    /// </remarks>
    private sealed class QueuedEdits
    {
        /// <summary>Each one, by its command's uuid.</summary>
        public Dictionary<string, OutboxCommand> ByUuid { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Those that write a due date, by the task, oldest first, each with whether it's words
        /// Todoist has yet to read.
        /// </summary>
        public Dictionary<string, List<(OutboxCommand Command, bool Unread)>> DueByTask { get; } = new(StringComparer.Ordinal);

        /// <summary>Finds them.</summary>
        /// <param name="outbox">The queue</param>
        /// <returns>The edits in it that haven't been ruled on</returns>
        public static QueuedEdits Of(IEnumerable<OutboxCommand> outbox)
        {
            var queued = new QueuedEdits();

            foreach (var cmd in outbox)
            {
                if (cmd is not { State: OutboxState.Pending, Type: "item_update" }) continue;

                queued.ByUuid[cmd.Uuid] = cmd;

                var args = ParseArgs(cmd);
                if (args["id"]?.ToString() is not { } id || !args.TryGetPropertyValue("due", out var due)) continue;

                if (!queued.DueByTask.TryGetValue(id, out var dues)) queued.DueByTask[id] = dues = [];
                dues.Add((cmd, EditedFields.IsUnread(due)));
            }

            return queued;
        }
    }

    /// <summary>
    /// Whether undo can take an edit back by dropping it from the queue.
    /// </summary>
    /// <remarks>
    /// Not once it's on the wire. Nor with a later one queued that writes the same field, which
    /// would go on to set it however the task looks here: one that changed nothing at the time, so
    /// undo never knew of it, or an earlier undo's. Nor when it wrote something undo doesn't put
    /// back, which would go with it.
    /// </remarks>
    /// <param name="cmd">The edit</param>
    /// <param name="id">The task it's to</param>
    private bool CanDrop(OutboxCommand cmd, string id)
    {
        if (cmd.InFlight || cmd.State != OutboxState.Pending) return false;

        var fields = ParseArgs(cmd).Select(a => a.Key).Where(k => k != "id").ToList();
        if (!fields.All(EditedFields.IsUndoable)) return false;

        for (var i = _outbox.Count - 1; i >= 0 && _outbox[i] != cmd; i--)
        {
            if (_outbox[i] is not { State: OutboxState.Pending, Type: "item_update" } later || !later.ArgsJson.Contains(id, StringComparison.Ordinal)) continue;

            var args = ParseArgs(later);
            if (args["id"]?.ToString() == id && fields.Any(args.ContainsKey)) return false;
        }

        return true;
    }

    /// <summary>
    /// Queues whatever edit takes some of a task's fields from one side of a change to the other,
    /// for an undo or a redo of it.
    /// </summary>
    /// <remarks>Call it holding the gate.</remarks>
    /// <param name="id">The task, already promoted</param>
    /// <param name="from">The fields on the side being left, which only labels are worked out from</param>
    /// <param name="to">The fields on the side being gone to</param>
    /// <param name="undoing">Whether it's an undo, rather than a redo that can be undone in turn</param>
    /// <returns>False when the task isn't held, or has those values already</returns>
    private bool PutFields(string id, JsonObject from, JsonObject to, bool undoing)
    {
        if (Model.Get(ResourceType.Items, id) is not { } task) return false;

        var now = EditedFields.Take(task, to.Select(f => f.Key), to.ContainsKey("due") && DueIsUnread(id));
        var sent = new JsonObject();
        var shown = new JsonObject();

        foreach (var (field, value) in to)
        {
            var goal = field == "labels" ? EditedFields.Labels(now[field], CurrentLabels(from[field]), CurrentLabels(value)) : value;
            if (EditedFields.Same(field, now[field], goal)) continue;

            sent[field] = EditedFields.ToSend(field, goal);
            shown[field] = field == "due" && goal is JsonObject due && EditedFields.IsUnread(due)
                ? DueInWords(task, due["string"]!.ToString(), JsonRead.Bool(due, "is_recurring"))
                : goal?.DeepClone();
        }

        if (sent.Count == 0) return false;

        if (sent.ContainsKey("due") && EditedFields.WordsFirst(now["due"], to["due"]) is { } words)
        {
            Edit(id, task, new JsonObject { ["due"] = words }, new JsonObject { ["due"] = shown["due"]?.DeepClone() }, undoing);
            task = Model.Get(ResourceType.Items, id)!;
        }

        Edit(id, task, sent, shown, undoing);
        return true;
    }

    /// <summary>The fields an undo or redo record holds.</summary>
    private static JsonObject Fields(string json) => TryParse(json) ?? [];

    /// <summary>
    /// Makes again the sub-tasks a delete the server has took with their parent, each under the
    /// copy of the task it was under.
    /// </summary>
    /// <remarks>
    /// Nearest first, as the delete recorded them, so each one's parent has been made before it.
    /// A completed one isn't made again, nor anything under it: it would come back to do, the way
    /// the parent itself comes back however it stood, and it was done.
    /// </remarks>
    /// <param name="taken">What each sub-task held when it was deleted</param>
    /// <param name="made">The new id of each task made again so far, by its old one</param>
    private void Remake(IEnumerable<JsonObject> taken, Dictionary<string, string> made)
    {
        foreach (var sub in taken)
        {
            if (JsonRead.Bool(sub, "checked")) continue;
            if (JsonRead.String(sub, "id") is not { } id) continue;
            if (JsonRead.String(sub, "parent_id") is not { } parent || !made.TryGetValue(parent, out var copy)) continue;

            var fields = ItemFields.ForRecreate(sub);
            if (fields["content"] is null) continue;

            fields["parent_id"] = copy;
            made[id] = AddItem(fields);
        }
    }

    /// <summary>
    /// Reverses a close: drops it if it hasn't gone, or asks the server to reopen what it finished
    /// if it has.
    /// </summary>
    /// <remarks>
    /// One that hasn't gone is undone by taking the tick off where each task stands now, rather
    /// than by putting back everything it was before the close. The general revert restores a
    /// command's whole prior resource, which is right for dropping a queued write — the local copy
    /// goes back to server truth. It's wrong for this one, because what's being undone is a
    /// completion and not the afternoon: a description, priority or due date edited after ticking
    /// the task off is a later intention that has nothing to do with the tick, and restoring the
    /// snapshot took it with it. Silently, and only for someone who edits a completed task, which
    /// is why it went unnoticed.
    /// </remarks>
    /// <param name="uuid">The close's command</param>
    /// <param name="close">What the close recorded</param>
    /// <returns>False when the task isn't held any more, so there's nothing to reverse</returns>
    private bool TakeBack(string uuid, UndoableWrite close)
    {
        var id = Promoted(close.Id);

        if (QueuedCommand(uuid) is { InFlight: false } queued)
        {
            RemoveCommand(queued);
            Uncheck(id);

            foreach (var child in CarriedBy(close.Id, close.PriorJson))
                Uncheck(Promoted(child));

            return true;
        }

        // Already applied server-side; only meaningful if the task is still there.
        if (Model.Get(ResourceType.Items, id) is null)
            return false;

        Reopen(id, CarriedBy(close.Id, close.PriorJson));
        return true;
    }

    /// <summary>
    /// Drops a queued command and restores the resource to the last state the server gave us, so
    /// the local copy returns to server truth rather than keeping a half-applied edit.
    /// </summary>
    /// <remarks>Does nothing once the command is on the wire: the server is applying it regardless.</remarks>
    public void Revert(string uuid)
    {
        lock (_gate)
        {
            if (QueuedCommand(uuid) is { InFlight: false } cmd)
                RevertLocked(cmd);
        }
    }

    /// <summary>
    /// Takes the tick off a task where it currently stands, queuing nothing.
    /// </summary>
    /// <remarks>
    /// Not <see cref="ReopenItem"/>: that queues an <c>item_uncomplete</c>, which is right when the
    /// server has been told the task is done and has to be told otherwise. Here the close never
    /// left, so there is nothing to take back — only a local tick to remove.
    /// </remarks>
    private void Uncheck(string id)
    {
        if (Model.Get(ResourceType.Items, id) is not { } current)
            return;

        var active = current.DeepClone().AsObject();
        active["checked"] = false;

        _store.PutResource(ResourceType.Items, id, active.ToJsonString());
        Model.Upsert(ResourceType.Items, id, active);
    }

    private void RevertLocked(OutboxCommand cmd)
    {
        // Letting a create go takes away what it made, and with it everything queued on top, as a
        // refused one used to be cancelled.
        if (IsCreate(cmd))
        {
            CascadeCancel(cmd);
            return;
        }

        // A failed one was rolled back when it failed, and letting it go is only taking it off the
        // count. Rolled back again, it'd put its prior back over whatever's happened since — a
        // later write that landed, typically the same change made again — and the server would
        // never say otherwise.
        if (cmd.State != OutboxState.Failed)
            RestorePriors(cmd);

        Unqueue(cmd);
        _store.DeleteCommands([cmd.Uuid]);
        ForgetUndoable(cmd.Uuid);
    }

    /// <summary>
    /// Puts every resource a command touched back to the state the server last gave us, so the
    /// local copy returns to server truth instead of keeping a write that isn't going to happen.
    /// </summary>
    private void RestorePriors(OutboxCommand cmd)
    {
        if (cmd.PriorJson is not { } prior || TryParseNode(prior) is not { } node)
            return;

        // A close changes one thing on each task it touches, so rolling one back takes the tick off
        // where each task stands now. Put back whole, a sub-task added offline would come back
        // under the id it had before the server named it — a second copy of it — or come back
        // after its add was refused and it was dropped, for good, since the server knows nothing
        // of it to say otherwise. And an edit made since the close would go with it.
        if (cmd.Type == "item_close")
        {
            foreach (var entry in PriorEntries(node))
                if (entry["id"] is JsonValue closed && !JsonRead.Bool(entry, "checked"))
                    Uncheck(Promoted(closed.ToString()));

            return;
        }

        // A move changes where the tasks it touches are filed and nothing else, so rolling one back
        // puts that back on each task as it stands now, for the same reasons. A reorder's priors are
        // whole resources as well, and all it changes is a position.
        if (cmd.Type == "item_move" || Reorder.For(cmd.Type) is not null)
        {
            PutBackWritten(cmd);
            return;
        }

        // The name a label delete took off the tasks that wore it.
        var takenLabel = cmd.Type == "label_delete"
                         && PriorEntries(node).FirstOrDefault(e => e["type"]?.ToString() == ResourceType.Labels)?["resource"] is JsonObject label
            ? Projections.ToLabel(label).Name
            : null;

        foreach (var restored in node is JsonArray array ? array.OfType<JsonNode>() : [node])
        {
            if (restored is not JsonObject entry)
                continue;

            // A cascading delete records what type each removed resource was, since one command
            // can span projects, sections and tasks.
            var (type, resource) = entry["resource"] is JsonObject inner
                ? (entry["type"]?.ToString() ?? ResourceTypeFor(cmd), inner)
                : (ResourceTypeFor(cmd), entry);

            if (resource["id"] is not JsonValue idValue)
                continue;

            var id = idValue.ToString();

            // What a label's called may have changed since an edit that wrote labels was made.
            if (resource[LabelIdsMark] is JsonObject labelIds)
            {
                var named = resource["labels"];
                resource = resource.DeepClone().AsObject();
                resource.Remove(LabelIdsMark);
                if (named is JsonArray) resource["labels"] = CurrentLabels(Identified(named, name => labelIds[name]?.ToString()));
            }

            // A label delete records each task wearing the label whole, but all it does to one is
            // take the label off, so that's all that goes back. The label itself was removed, so it
            // still goes back whole below.
            if (takenLabel is not null && type == ResourceType.Items)
            {
                PutLabelBack(id, resource, takenLabel);
                continue;
            }

            // An update puts back only what it wrote. Its prior is the whole resource as it stood
            // when the command was queued, and restoring all of it takes away every change made
            // since — including ones nothing here has any quarrel with. A close queued before an
            // edit is the case that made this visible: the edit's prior carries the tick, so a
            // failed edit re-completed a task whose completion the user had already undone, and
            // left the client disagreeing with the server about whether it was done.
            //
            // Only where the resource is still here. Gone, there is nothing to rewind and the whole
            // prior goes back as it always did, which is what puts a resource back after a delete.
            var copy = WritesNamedFields(cmd) && Model.Get(type, id) is { } current
                ? Rewound(current, resource, ParseArgs(cmd).Select(a => a.Key))
                : resource.DeepClone().AsObject();

            copy.Remove(UndoMark);
            copy.Remove(PressMark);

            _store.PutResource(type, id, copy.ToJsonString());
            Model.Upsert(type, id, copy);

            // An edit queued after this one to the same field recorded what this one put there,
            // which the server never took, so it's given what this one found instead.
            if (WritesNamedFields(cmd))
                PassOn(new ResourceKey(type, id), resource, ParseArgs(cmd).Select(a => a.Key), NearestLaterWrites(cmd));
        }
    }

    /// <summary>
    /// The entries a command's priors hold, whether it recorded an array or a single resource.
    /// </summary>
    private static IEnumerable<JsonObject> PriorEntries(JsonNode node)
        => node is JsonArray array ? array.OfType<JsonObject>() : node is JsonObject single ? [single] : [];

    /// <summary>
    /// Puts back what a move or a reorder wrote, on each resource as it stands now.
    /// </summary>
    /// <remarks>
    /// Their priors are whole resources, but each changes only a field or two on them. Written back
    /// whole, a prior undoes every edit made since.
    ///
    /// One that isn't held any more is another matter. Added here and dropped with its refused add,
    /// it stays gone: the server never had it, and nothing it sends would ever take it away again.
    /// A real one goes back whole, since the server still has it where it was. Moved into a project
    /// that's been deleted since, it went with the project here, but the move never happened
    /// there, so the delete didn't take it. Unless a delete of it is queued, which is about to.
    /// </remarks>
    /// <param name="cmd">The move or reorder</param>
    private void PutBackWritten(OutboxCommand cmd)
    {
        var later = NearestLaterWrites(cmd);

        foreach (var (key, prior, fields) in WrittenFields(cmd))
        {
            PassOn(key, prior, fields, later);

            JsonObject restored;

            if (Model.Get(key.Type, key.Id) is { } current)
                restored = Rewound(current, prior, fields);
            else if (!IsTemporary(key.Id) && !DeleteQueued(key))
                restored = prior.DeepClone().AsObject();
            else
                continue;

            _store.PutResource(key.Type, key.Id, restored.ToJsonString());
            Model.Upsert(key.Type, key.Id, restored);
        }
    }

    /// <summary>Whether an id is one this engine made up, which the server has never seen.</summary>
    private static bool IsTemporary(string id) => id.StartsWith("t-", StringComparison.Ordinal);

    /// <summary>Whether a delete of this resource is queued and hasn't been ruled on yet.</summary>
    private bool DeleteQueued(ResourceKey key)
        => _outbox.Any(c => c.State == OutboxState.Pending
                            && c.Type.EndsWith("_delete", StringComparison.Ordinal)
                            && ResourceTypeFor(c) == key.Type
                            && ParseArgs(c)["id"]?.ToString() == key.Id);

    /// <summary>
    /// Puts a deleted label back on a task that wore it, where the task stands now.
    /// </summary>
    /// <remarks>
    /// Only where the task's labels are still as the delete left them, and then the prior's labels
    /// are exactly those with this one back in its place. Anything else changed since stays. The
    /// server sending the task since means it still has the label on, and it's already back. A
    /// list set here since is what the server holds, as an edit writes the whole list, so it's
    /// left as it is. A task that isn't held any more stays gone.
    /// </remarks>
    /// <param name="id">The task's id</param>
    /// <param name="prior">The task as it stood when the delete was queued</param>
    /// <param name="name">The label's name</param>
    private void PutLabelBack(string id, JsonObject prior, string name)
    {
        if (Model.Get(ResourceType.Items, id) is not { } current)
            return;

        var left = Projections.ToTaskItem(prior).Labels.Where(l => !string.Equals(l, name, StringComparison.OrdinalIgnoreCase));
        if (!Projections.ToTaskItem(current).Labels.SequenceEqual(left, StringComparer.OrdinalIgnoreCase))
            return;

        var restored = Rewound(current, prior, ["labels"]);

        _store.PutResource(ResourceType.Items, id, restored.ToJsonString());
        Model.Upsert(ResourceType.Items, id, restored);
    }

    /// <summary>
    /// What a command wrote that a rollback puts back field by field: each resource it changed, the
    /// resource as it was before, and which of its fields the command wrote.
    /// </summary>
    /// <remarks>
    /// A move writes where the task it names is filed and its place there. The sub-tasks it
    /// carries only follow it into its project and section. A reorder writes a position, and an
    /// update the fields it's sent with.
    /// </remarks>
    /// <returns>Nothing for a command that isn't rolled back field by field</returns>
    private IEnumerable<(ResourceKey Key, JsonObject Prior, IReadOnlyList<string> Fields)> WrittenFields(OutboxCommand cmd)
    {
        if (cmd.PriorJson is null || TryParseNode(cmd.PriorJson) is not { } node)
            yield break;

        if (cmd.Type == "item_move")
        {
            var named = ParseArgs(cmd)["id"]?.ToString();

            foreach (var entry in PriorEntries(node))
                if (entry["id"] is JsonValue id)
                    yield return (new ResourceKey(ResourceType.Items, id.ToString()), entry, id.ToString() == named ? MovedFields : CarriedFields);
        }
        else if (Reorder.For(cmd.Type) is { } kind)
        {
            foreach (var entry in PriorEntries(node))
                if (entry["id"] is JsonValue id)
                    yield return (new ResourceKey(kind.Resource, id.ToString()), entry, [kind.Order]);
        }
        else if (WritesNamedFields(cmd) && node is JsonObject prior && ParseArgs(cmd) is var args && args["id"] is JsonValue id)
        {
            yield return (new ResourceKey(ResourceTypeFor(cmd), id.ToString()), prior, args.Select(a => a.Key).Where(k => k != "id").ToList());
        }
    }

    /// <summary>
    /// The queued writes after a command, by each resource and field they'd put back if they were
    /// rolled back.
    /// </summary>
    /// <remarks>
    /// By the order the store gave them rather than by place in the outbox, so it still holds for
    /// a command that has already been taken out of it.
    /// </remarks>
    /// <param name="cmd">The command they're counted from</param>
    /// <returns>For each resource and field, the nearest queued write after it to write it</returns>
    private Dictionary<(ResourceKey Key, string Field), OutboxCommand> NearestLaterWrites(OutboxCommand cmd)
    {
        var nearest = new Dictionary<(ResourceKey Key, string Field), OutboxCommand>();

        // Farthest first, so what's left against each field is the nearest.
        foreach (var write in Later(cmd))
            foreach (var (key, fields) in WrittenTo(write))
                foreach (var field in fields)
                    nearest[(key, field)] = write;

        return nearest;
    }

    /// <summary>The queued writes made after a command, newest first.</summary>
    /// <remarks>
    /// Read back from the newest end of the queue only as far as the command. The queue is in the
    /// order the store numbered its writes, so nothing before that point is later. Read whole, an
    /// undo dropping thousands of queued edits read the whole queue for each one.
    /// </remarks>
    /// <param name="cmd">The command, which may already have been taken out of the queue</param>
    /// <returns>The writes, pending and later than it</returns>
    private List<OutboxCommand> Later(OutboxCommand cmd)
    {
        var later = new List<OutboxCommand>();

        for (var i = _outbox.Count - 1; i >= 0 && _outbox[i].Seq > cmd.Seq; i--)
        {
            if (_outbox[i].State == OutboxState.Pending) later.Add(_outbox[i]);
        }

        return later;
    }

    /// <summary>
    /// Writes a resource's values for some fields into the priors of the queued writes that take
    /// them.
    /// </summary>
    /// <remarks>
    /// A queued write's prior is what the server had before it, and it's read until the write
    /// resolves, so it has to follow what happens to the writes around it. That goes two ways.
    ///
    /// A write that's rolled back gives its prior to the nearest later write of each field. That
    /// one's prior holds what this one put there, which the server never took. Left alone, rolling
    /// it back as well would put this one's value back — so two refused moves of a task would leave
    /// it where the first sent it, and nothing from the server would ever say otherwise. The later
    /// write hands it on in turn. The field's still put back here as well: if the later write
    /// lands, the server's copy of the resource comes back with it and says where it ended up,
    /// which the client can't always work out for itself, since a task moved under a parent goes
    /// wherever the parent really is.
    ///
    /// A write that lands gives what it left to the nearest earlier write of each field that's
    /// still waiting. That one's prior is what the server had before either of them, and it isn't
    /// any more. Left alone, a failure of the earlier write would put it back over the one that
    /// landed, while the earlier write holds the resource so the server's copy can't say otherwise.
    /// </remarks>
    /// <param name="key">The resource</param>
    /// <param name="values">The resource with the values to give, a field left off it meaning the field wasn't there</param>
    /// <param name="fields">The fields to give</param>
    /// <param name="takers">The queued write taking each field, from <see cref="NearestLaterWrites"/> or <see cref="NearestWritesTo"/></param>
    private void PassOn(ResourceKey key, JsonObject values, IEnumerable<string> fields, Dictionary<(ResourceKey Key, string Field), OutboxCommand> takers)
    {
        var byWrite = fields
            .Where(f => takers.ContainsKey((key, f)))
            .GroupBy(f => takers[(key, f)]);

        foreach (var taken in byWrite)
        {
            var owner = taken.Key;

            if (owner.PriorJson is null || TryParseNode(owner.PriorJson) is not { } node)
                continue;

            foreach (var entry in PriorEntries(node).Where(e => e["id"]?.ToString() == key.Id))
            {
                foreach (var field in taken)
                {
                    if (values.TryGetPropertyValue(field, out var was))
                        entry[field] = was?.DeepClone();
                    else
                        entry.Remove(field);
                }
            }

            owner.PriorJson = node.ToJsonString();
            _store.UpdateCommand(owner);
        }
    }

    /// <summary>
    /// Gives what a write that's landed left to the queued writes before it that wrote the same
    /// fields.
    /// </summary>
    /// <remarks>
    /// What it left is what the nearest later write of each field recorded as its prior when it was
    /// queued, or with nothing after it, the field as it stands. A field of a resource that isn't
    /// held and that nothing after it wrote is left alone, as there's nothing to say what it is.
    /// </remarks>
    /// <param name="landed">The write the server has just taken</param>
    private void PassBack(OutboxCommand landed)
    {
        // Writes are sent in order, so nearly always everything before this one has been ruled on
        // and there's nothing waiting to give anything to. The queue's in order too, so only the
        // part of it before this one is read.
        if (!_outbox.TakeWhile(c => c.Seq < landed.Seq).Any(c => c.State == OutboxState.Pending))
            return;

        _writesTo ??= WritesByResource();

        foreach (var (key, fields) in WrittenTo(landed))
        {
            if (!_writesTo.TryGetValue(key, out var writes))
                continue;

            var earlier = NearestWritesTo(landed, key, writes, after: false);
            if (earlier.Count == 0)
                continue;

            var later = NearestWritesTo(landed, key, writes, after: true);
            var left = new JsonObject();
            var known = new List<string>();

            foreach (var field in fields.Where(f => earlier.ContainsKey((key, f))))
            {
                var from = later.TryGetValue((key, field), out var next) ? PriorEntry(next, key) : Model.Get(key.Type, key.Id);
                if (from is null)
                    continue;

                if (from.TryGetPropertyValue(field, out var value))
                    left[field] = value?.DeepClone();

                known.Add(field);
            }

            PassOn(key, left, known, earlier);
        }
    }

    /// <summary>The queued writes still waiting, by each resource they wrote, oldest first.</summary>
    private Dictionary<ResourceKey, List<(OutboxCommand Write, IReadOnlyList<string> Fields)>> WritesByResource()
    {
        var writes = new Dictionary<ResourceKey, List<(OutboxCommand Write, IReadOnlyList<string> Fields)>>();

        foreach (var write in _outbox)
        {
            if (write.State != OutboxState.Pending)
                continue;

            foreach (var (key, fields) in WrittenTo(write))
            {
                if (!writes.TryGetValue(key, out var onKey)) writes[key] = onKey = [];
                onKey.Add((write, fields));
            }
        }

        return writes;
    }

    /// <summary>The resources a queued write wrote and the fields it wrote on each, as <see cref="WrittenFields"/> reads them.</summary>
    /// <remarks>
    /// Read once and kept until its prior or its arguments change. The whole queue is indexed again
    /// in each round where a write lands behind one that's waiting, and most of it hasn't changed.
    /// </remarks>
    /// <param name="cmd">The queued write</param>
    private IReadOnlyList<(ResourceKey Key, IReadOnlyList<string> Fields)> WrittenTo(OutboxCommand cmd)
    {
        if (_written.TryGetValue(cmd, out var read) && ReferenceEquals(read.Prior, cmd.PriorJson) && ReferenceEquals(read.Args, cmd.ArgsJson))
            return read.Writes;

        var writes = WrittenFields(cmd).Select(w => (w.Key, w.Fields)).ToList();
        _written.AddOrUpdate(cmd, new WrittenRead(cmd.PriorJson, cmd.ArgsJson, writes));
        return writes;
    }

    /// <summary>What <see cref="WrittenTo"/> read of a queued write, and the text it read it from.</summary>
    /// <param name="Prior">The write's prior when it was read</param>
    /// <param name="Args">The write's arguments when it was read</param>
    /// <param name="Writes">Each resource it wrote, with the fields</param>
    private sealed record WrittenRead(string? Prior, string Args, IReadOnlyList<(ResourceKey Key, IReadOnlyList<string> Fields)> Writes);

    /// <summary>
    /// The queued writes to one side of a command that wrote one resource, by each field they'd put
    /// back if they were rolled back.
    /// </summary>
    /// <remarks>
    /// Read from the writes to that resource alone rather than the whole queue. Only those still
    /// waiting and still queued count, since the list can be older than the round's latest
    /// verdicts.
    /// </remarks>
    /// <param name="cmd">The command they're counted from</param>
    /// <param name="key">The resource</param>
    /// <param name="writes">The writes to it, oldest first, from <see cref="WritesByResource"/></param>
    /// <param name="after">True for the writes queued after it, false for the ones before</param>
    /// <returns>For each of the resource's fields, the nearest queued write on that side to write it</returns>
    private Dictionary<(ResourceKey Key, string Field), OutboxCommand> NearestWritesTo(
        OutboxCommand cmd, ResourceKey key, List<(OutboxCommand Write, IReadOnlyList<string> Fields)> writes, bool after)
    {
        var nearest = new Dictionary<(ResourceKey Key, string Field), OutboxCommand>();

        // Farthest first, so what's left against each field is the nearest.
        for (var i = 0; i < writes.Count; i++)
        {
            var (write, fields) = writes[after ? writes.Count - 1 - i : i];

            if (after ? write.Seq <= cmd.Seq : write.Seq >= cmd.Seq)
                break;

            if (write.State != OutboxState.Pending || !IsQueued(write))
                continue;

            foreach (var field in fields)
                nearest[(key, field)] = write;
        }

        return nearest;
    }

    /// <summary>Orders queued writes as the store numbered them.</summary>
    private static readonly Comparer<OutboxCommand> BySeq = Comparer<OutboxCommand>.Create((a, b) => a.Seq.CompareTo(b.Seq));

    /// <summary>Whether a command is still in the outbox, found by its number since the queue's in that order.</summary>
    /// <param name="cmd">The command</param>
    private bool IsQueued(OutboxCommand cmd)
        => _outbox.BinarySearch(cmd, BySeq) is var at and >= 0 && ReferenceEquals(_outbox[at], cmd);

    /// <summary>What a queued command recorded of one resource before it changed anything.</summary>
    /// <param name="cmd">The queued command</param>
    /// <param name="key">The resource</param>
    /// <returns>The resource as recorded, or null when the command recorded nothing of it</returns>
    private static JsonObject? PriorEntry(OutboxCommand cmd, ResourceKey key)
        => cmd.PriorJson is { } json && TryParseNode(json) is { } node
            ? PriorEntries(node).FirstOrDefault(e => e["id"]?.ToString() == key.Id)
            : null;

    /// <summary>
    /// Whether a command's arguments name the fields it writes, so a rollback can put back those
    /// and leave the rest alone.
    /// </summary>
    /// <remarks>
    /// True of the updates and of nothing else. A close or a move carries only an id and would
    /// rewind nothing at all; a delete has no resource left to rewind into; a reorder writes an
    /// order across a whole set of siblings rather than fields on one of them.
    /// </remarks>
    private static bool WritesNamedFields(OutboxCommand cmd)
        => cmd.Type.EndsWith("_update", StringComparison.Ordinal);

    /// <summary>
    /// The resource as it stands now, with the fields a command named put back to what they were.
    /// </summary>
    /// <param name="current">The resource as it is</param>
    /// <param name="prior">The resource as it stood when the command was queued</param>
    /// <param name="fields">The fields the command wrote</param>
    private static JsonObject Rewound(JsonObject current, JsonObject prior, IEnumerable<string> fields)
    {
        var rewound = current.DeepClone().AsObject();

        foreach (var field in fields)
        {
            // Names the resource rather than changing it.
            if (field == "id")
                continue;

            // Absent from the prior means the command added it, so putting it back means taking it
            // off again rather than writing a null over it.
            //
            // Asked by key rather than by value: the account writes an explicit null for a task
            // with no due date, no parent and no section, and reading the value alone can't tell
            // that from a key that was never there. Restoring one as the other would be the same
            // mistake in the opposite direction.
            if (prior.TryGetPropertyValue(field, out var was))
                rewound[field] = was?.DeepClone();
            else
                rewound.Remove(field);
        }

        return rewound;
    }

    // ---- Reconciliation --------------------------------------------------------------------------

    /// <summary>
    /// What a resource is called now, given what it may once have been called.
    /// </summary>
    /// <remarks>
    /// Every public method that takes an id starts here, because an id this engine handed out has
    /// to go on working after the server renames the thing behind it. Anything it doesn't recognise
    /// comes back untouched — a real id, or one for a task that has genuinely gone.
    /// </remarks>
    /// <param name="id">An id a caller is holding, which may be one we minted</param>
    /// <returns>The id the model knows the resource by</returns>
    private string Promoted(string id) => _promoted.GetValueOrDefault(id, id);

    /// <summary>
    /// What a resource is called now, for a caller that has to recognise it rather than act on it.
    /// </summary>
    /// <remarks>
    /// The methods that do something take care of this themselves. This is for the window, which
    /// has to be able to tell "the task you were on has been renamed" from "the task you were on
    /// has gone" — they look identical from the outside and want opposite responses.
    /// </remarks>
    /// <param name="id">An id a caller is holding</param>
    /// <returns>The id the resource is known by now, or the same one when nothing renamed it</returns>
    public string Resolve(string id)
    {
        lock (_gate)
            return Promoted(id);
    }

    /// <summary>
    /// Puts every reference in some command arguments onto the name its target goes by now.
    /// </summary>
    /// <remarks>
    /// The ids a caller holds aren't only the ones it acts on: creating a task names the project it
    /// goes in, and creating a section names the project it belongs to. Either can be something
    /// made here minutes ago and renamed by the server since — and the arguments are cloned into
    /// the local resource, so a stale one is written down twice and sent once.
    ///
    /// Done against the model's own list of reference keys rather than a list of our own, so a
    /// field added there is covered here without anyone remembering to come back.
    /// </remarks>
    private void PromoteReferences(JsonObject args)
    {
        foreach (var key in TodoistModel.ReferenceKeys)
        {
            if (args[key] is JsonValue value && Promoted(value.ToString()) is var now && now != value.ToString())
                args[key] = now;
        }
    }

    /// <summary>Notes what the server has named something, dropping the oldest to stay bounded.</summary>
    private void Remember(string temp, string real)
    {
        if (!_promoted.TryAdd(temp, real))
            return;

        _promotedOrder.Enqueue(temp);

        while (_promotedOrder.Count > MaxPromoted)
            _promoted.Remove(_promotedOrder.Dequeue());
    }

    /// <summary>
    /// Forgets what the server named something when the store has it under its temporary id still.
    /// </summary>
    /// <remarks>
    /// That's a rename the store didn't keep, read back after a round it lost. The alias would send
    /// an edit aimed at the temporary id to a real one that isn't held, and it'd be dropped. Without
    /// it, the edit goes to the task as the store has it, under the id its queued writes still use.
    /// </remarks>
    private void ForgetNamesTheStoreLacks()
    {
        var unsaved = _promoted
            .Where(p => Model.Find(p.Value) is null && Model.Find(p.Key) is not null)
            .Select(p => p.Key)
            .ToList();

        if (unsaved.Count == 0)
            return;

        foreach (var temp in unsaved)
            _promoted.Remove(temp);

        var kept = _promotedOrder.Where(_promoted.ContainsKey).ToList();
        _promotedOrder.Clear();
        foreach (var temp in kept)
            _promotedOrder.Enqueue(temp);
    }

    /// <summary>Puts the ids the server gave what was made here in place of the temporary ones, everywhere they're held.</summary>
    /// <param name="mapping">Each temporary id, against the real one</param>
    private void ApplyTempIds(IReadOnlyDictionary<string, string> mapping)
    {
        foreach (var (temp, real) in mapping)
        {
            Remember(temp, real);

            if (Model.Find(temp) is { } found)
            {
                Model.Rename(found.Type, temp, real);
                _store.RenameResource(found.Type, temp, real);

                // The store moves the row but keeps the JSON as it was written, which still has
                // the old id in it. The server's copy usually lands over it in the same round, but
                // not while a queued write holds it — and after a restart it'd call itself by a
                // name nothing knows, so an edit to it would find no such task.
                if (Model.Get(found.Type, real) is { } renamed)
                    _store.PutResource(found.Type, real, renamed.ToJsonString());
            }

            foreach (var (type, id, obj) in Model.RewriteReferences(temp, real).ToList())
                _store.PutResource(type, id, obj.ToJsonString());

            foreach (var cmd in _outbox)
            {
                var args = ParseArgs(cmd);
                var changed = false;

                foreach (var key in IdKeys)
                {
                    if (args.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.ToString() == temp)
                    {
                        args[key] = real;
                        changed = true;
                    }
                }

                // A reorder holds its ids in an array; missing these would send the server a temp
                // id. All three arrays, since a project or a section can be added and then moved
                // before the server has named it, the same as a task.
                foreach (var kind in Reorder.All)
                {
                    if (args[kind.Field] is not JsonArray placed)
                        continue;

                    foreach (var entry in placed)
                    {
                        if (entry is JsonObject o && o["id"] is JsonValue entryId && entryId.ToString() == temp)
                        {
                            o["id"] = real;
                            changed = true;
                        }
                    }
                }

                if (changed)
                    cmd.ArgsJson = args.ToJsonString();

                // What a command recorded before it changed anything is what a rollback puts back,
                // and it's read long after this: a failure rounds later, or after a restart, when
                // nothing remembers what the server named anything. Left with the old name, a
                // rollback would find nothing under it, or write a second copy beside the real one.
                if (Renamed(cmd.PriorJson, temp, real) is { } prior)
                {
                    cmd.PriorJson = prior;
                    changed = true;
                }

                if (changed)
                    _store.UpdateCommand(cmd);
            }

            // Undo records hold the id as it was at write time; without this an undo after the
            // server assigns the real id targets a temp id that no longer exists anywhere.
            foreach (var uuid in _undoable.Keys.ToList())
            {
                if (_undoable[uuid].Id == temp)
                    _undoable[uuid] = _undoable[uuid] with { Id = real };
            }

            // Redo's too, and for the same reason: a task an undo made again is named by the
            // server later, and the name it was made under is only remembered for so long. Each
            // press is swapped for a copy rather than changed where it stands, so a batch that's
            // taken back puts the one it copied back as it was.
            for (var i = 0; i < _redoStack.Count; i++)
            {
                if (_redoStack[i].Any(step => step.Id == temp))
                    _redoStack[i] = _redoStack[i].Select(step => step.Id == temp ? step with { Id = real } : step).ToList();
            }
        }
    }

    /// <summary>
    /// Recorded resources with a temporary id replaced by the one the server gave it, wherever
    /// they name it: as their own id, or as the parent, section, project or task they're under.
    /// </summary>
    /// <param name="json">What a command recorded, as it was stored</param>
    /// <param name="temp">The id we made up</param>
    /// <param name="real">The id the server gave it</param>
    /// <returns>The JSON with the new id in place, or null when it doesn't name the old one</returns>
    private static string? Renamed(string? json, string temp, string real)
    {
        // Every command's priors are looked at for every promotion, and hardly any of them name
        // the task that was promoted. Made-up ids are unique enough for the text to settle it.
        if (json is null || !json.Contains(temp, StringComparison.Ordinal) || TryParseNode(json) is not { } node)
            return null;

        RenameIn(node, temp, real);
        return node.ToJsonString();
    }

    /// <summary>
    /// Replaces a temporary id with the server's wherever a node names it, however deep.
    /// </summary>
    /// <remarks>
    /// Deep rather than only at the top of each entry, because a cascading delete wraps each
    /// resource it took with the type it was.
    /// </remarks>
    private static void RenameIn(JsonNode? node, string temp, string real)
    {
        if (node is JsonArray array)
        {
            foreach (var element in array)
                RenameIn(element, temp, real);
        }
        else if (node is JsonObject obj)
        {
            foreach (var key in IdKeys)
                if (obj[key] is JsonValue value && value.ToString() == temp)
                    obj[key] = real;

            foreach (var (_, child) in obj)
                if (child is JsonObject or JsonArray)
                    RenameIn(child, temp, real);
        }
    }

    /// <summary>Settles each write sent in a round, and drops what was worked out for the round once it's done.</summary>
    /// <param name="syncStatus">The server's verdict on each, by uuid</param>
    /// <param name="sent">The writes sent, in the order they went</param>
    private void ProcessCommandResults(IReadOnlyDictionary<string, CommandResult> syncStatus, List<OutboxCommand> sent)
    {
        try
        {
            SettleCommands(syncStatus, sent);
        }
        finally
        {
            _writesTo = null;
        }
    }

    /// <summary>Settles each write sent in a round on what the server said of it.</summary>
    /// <param name="syncStatus">The server's verdict on each, by uuid</param>
    /// <param name="sent">The writes sent, in the order they went</param>
    private void SettleCommands(IReadOnlyDictionary<string, CommandResult> syncStatus, List<OutboxCommand> sent)
    {
        // Task reorders that landed, and tasks whose moves were turned away and kept to try again,
        // so a reorder that has lost its move can be sent again behind it.
        var reordered = new List<OutboxCommand>();
        var unmoved = new HashSet<string>(StringComparer.Ordinal);

        foreach (var cmd in sent)
        {
            // Already settled by an earlier one this round: failed along with a create it built on.
            if (!_outbox.Contains(cmd) || cmd.State != OutboxState.Pending)
                continue;

            if (!syncStatus.TryGetValue(cmd.Uuid, out var result))
            {
                // No verdict: keep it pending, but count the rounds so a command the server never
                // reports on cannot block its resource forever, and leave it a while before asking
                // again, so the rounds are spread out rather than spent in seconds.
                cmd.NoVerdictRounds++;
                if (cmd.NoVerdictRounds >= _attemptCeiling)
                {
                    Fail(cmd, Strings.NoResultForChange);
                }
                else
                {
                    cmd.RetryAt = RetryAfter(cmd.NoVerdictRounds);
                    _store.UpdateCommand(cmd);
                }
                continue;
            }

            cmd.NoVerdictRounds = 0;
            cmd.RetryAt = null;

            if (result.Ok)
            {
                if (Reorder.For(cmd.Type) == Reorder.Items)
                    reordered.Add(cmd);

                PassBack(cmd);
                AcceptHeldUpload(cmd.Uuid);
                RemoveCommand(cmd);
                continue;
            }

            cmd.Attempts++;
            cmd.LastError = result.Error ?? result.ErrorCode;

            // What kind of change it was and what the server said about it. Never its arguments:
            // those carry what the user typed.
            _log?.Warn($"Todoist refused {cmd.Type} (uuid {cmd.Uuid}, attempt {cmd.Attempts}, status {result.HttpCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}): {cmd.LastError}");

            var transient = Transient(result);

            // A refused create is given up on straight away, as it always was: asking again for
            // something the server has said no to gains nothing. Failed now rather than cancelled,
            // though. Cancelled, it took what the user had typed with it. Not one refused for now,
            // which is tried again like anything else.
            if ((IsCreate(cmd) && !transient) || cmd.Attempts >= _attemptCeiling)
            {
                Fail(cmd, cmd.LastError);
                continue;
            }

            // Refused for now: left a while, longer each time, so the attempts aren't all spent in
            // the seconds a busy server takes to recover. Any other refusal goes again next round.
            if (transient)
                cmd.RetryAt = RetryAfter(cmd.Attempts);

            _store.UpdateCommand(cmd);

            if (cmd.Type == "item_move" && ParseArgs(cmd)["id"] is JsonValue moving)
                unmoved.Add(moving.ToString());
        }

        Resend(reordered, unmoved);
    }

    /// <summary>
    /// Whether a refusal is the server asking to be tried again later rather than saying no.
    /// </summary>
    /// <remarks>
    /// A 429 or a 5xx. Any other refusal, a 4xx or one that gave no status, keeps the path it always
    /// had: tried again next round until the ceiling.
    /// </remarks>
    private static bool Transient(CommandResult result) => result.HttpCode is 429 or >= 500;

    /// <summary>How long a write that has been refused for now, or not answered, is left before it goes again.</summary>
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);

    /// <summary>The longest a write is left between tries, however many it has had.</summary>
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When a write refused for now may next go: <see cref="FirstRetry"/>, doubling with each try.
    /// </summary>
    /// <param name="tries">How many times in a row it has been refused for now, or gone unanswered</param>
    private DateTimeOffset RetryAfter(int tries)
    {
        var wait = FirstRetry * Math.Pow(2, Math.Clamp(tries - 1, 0, 16));
        return _clock.UtcNow + (wait > LongestRetry ? LongestRetry : wait);
    }

    /// <summary>
    /// Queues again each task reorder that landed while the move of one of its tasks was turned
    /// away and kept to try again.
    /// </summary>
    /// <remarks>
    /// A task put down at another level is a move and then a reorder, and the server answers the two
    /// separately. With the move refused, the reorder that landed placed the task where the server
    /// doesn't have it, and the move, when it lands, files it last. Sent again after the move, the
    /// reorder puts it back where it was put down.
    ///
    /// Not for a move that's been given up: that task is going nowhere, and its priors have been put
    /// back.
    /// </remarks>
    /// <param name="reordered">The task reorders that landed this round</param>
    /// <param name="unmoved">The tasks whose moves were refused this round and will be tried again</param>
    private void Resend(List<OutboxCommand> reordered, HashSet<string> unmoved)
    {
        if (unmoved.Count == 0)
            return;

        foreach (var reorder in reordered)
        {
            var args = ParseArgs(reorder);
            // The sync sending a write again, not the user making one: redo stays as it was.
            if (NestedIds(args).Any(unmoved.Contains))
                KeepingRedo(() => Persist(reorder.Type, args, null, reorder.PriorJson, [], [], resending: true));
        }
    }

    /// <summary>
    /// Gives up on a command and rolls the local copy back to what the server last told us.
    /// </summary>
    /// <remarks>
    /// The write is never going to land, and nothing else would undo it: the server has no reason to
    /// resend a resource that never changed there, and the sync token has long since moved past it.
    /// A delete is the one that hurts — the resource stays gone locally while the account still has
    /// it, and a label quietly missing from a dozen tasks is not something anyone would spot.
    /// The command stays in the outbox, failed, so the count still tells the user something went
    /// wrong. Creates are left alone, refused or never ruled on: dropping the local copy would throw
    /// away what the user typed, and one never ruled on may well have been applied. It stays on
    /// screen and in the list of failures until it's dismissed, which is when it goes
    /// (<see cref="RevertLocked"/>). What was queued on top of it fails with it.
    /// </remarks>
    private void Fail(OutboxCommand cmd, string? error)
    {
        cmd.State = OutboxState.Failed;
        cmd.LastError = error;

        _log?.Warn($"Gave up on {cmd.Type} (uuid {cmd.Uuid}) after {cmd.Attempts} attempts: {error}");

        if (!IsCreate(cmd))
            RestorePriors(cmd);

        _store.UpdateCommand(cmd);

        // Nothing left to reverse, and the barrier it may have recorded should no longer stop Undo.
        ForgetUndoable(cmd.Uuid);

        if (IsCreate(cmd))
            FailBuiltOn(cmd);
    }

    /// <summary>
    /// Fails everything still queued that names what a failed create made, and anything that names
    /// those in turn.
    /// </summary>
    /// <remarks>
    /// They can't land: the server never gave the thing they name a real id. Left pending they'd be
    /// refused to the ceiling one by one, and an edit to the new task rolled back on the way would
    /// take its typing off a task that's being kept.
    ///
    /// Kept rather than undone, as the create is. A move, close or reorder is put back all the same,
    /// as a cancelled one is (<see cref="CascadeCancel"/>), since it can reach things the server does
    /// have — a real task moved into a project that was never made.
    /// </remarks>
    /// <param name="create">The create that failed</param>
    private void FailBuiltOn(OutboxCommand create)
    {
        var dead = new HashSet<string>(StringComparer.Ordinal);
        if (create.TempId is { } root)
            dead.Add(root);

        var failed = new List<OutboxCommand>();
        bool grew;
        do
        {
            grew = false;
            foreach (var c in _outbox)
            {
                if (c.State != OutboxState.Pending || failed.Contains(c) || !ReferencesAny(c, dead))
                    continue;

                failed.Add(c);
                if (IsCreate(c) && c.TempId is { } temp)
                    dead.Add(temp);
                grew = true;
            }
        }
        while (grew);

        // Latest first, for the reason CascadeCancel gives.
        foreach (var c in failed.OrderByDescending(c => c.Seq))
        {
            c.State = OutboxState.Failed;
            c.LastError ??= create.LastError;

            _log?.Warn($"Gave up on {c.Type} (uuid {c.Uuid}) with the {create.Type} it builds on (uuid {create.Uuid}).");

            if (c.Type is "item_move" or "item_close" || Reorder.For(c.Type) is not null)
                RestorePriors(c);

            _store.UpdateCommand(c);
            ForgetUndoable(c.Uuid);
        }
    }

    private void ApplyServerChanges(SyncResponse response)
    {
        var pendingKeys = PendingResourceKeys();
        var reorderedKeys = PendingReorderKeys();
        var upserts = new List<StoredResource>();
        var deletes = new List<ResourceKey>();

        foreach (var change in response.Changes)
        {
            var key = new ResourceKey(change.ResourceType, change.Id);
            var held = pendingKeys.Contains(key) || reorderedKeys.ContainsKey(key);

            // Hold the deletion until the local write that covers this resource resolves; a queued
            // command must not be left naming a task the server has already removed.
            if (change.IsDeleted && held)
            {
                if (!_deferredDeletes.Contains(key))
                    _deferredDeletes.Add(key);
                continue;
            }

            // An un-acked write of our own owns what it wrote until it lands. The server's copy still
            // matters, because the token moves past it either way: it goes into the write's prior,
            // so a write that fails puts back what the server has now rather than what it had then,
            // and whatever the write didn't touch is taken as it comes.
            if (held)
            {
                if (TakeServerCopy(key, change.Json) is { } merged)
                {
                    Model.Upsert(change.ResourceType, change.Id, merged);
                    upserts.Add(new StoredResource(change.ResourceType, change.Id, merged.ToJsonString()));
                }

                continue;
            }

            if (change.IsDeleted)
            {
                Forget(change.ResourceType, change.Id);
                if (Model.Remove(change.ResourceType, change.Id))
                    deletes.Add(new ResourceKey(change.ResourceType, change.Id));
            }
            else
            {
                var clone = change.Json.DeepClone().AsObject();
                Model.Upsert(change.ResourceType, change.Id, clone);
                upserts.Add(new StoredResource(change.ResourceType, change.Id, clone.ToJsonString()));
            }
        }

        // A full sync is the whole live set and carries no tombstones, so anything held locally
        // that it doesn't mention is gone — and this response is the only chance to notice, because
        // the token moves past those deletions either way. Resources a queued command owns are left
        // alone: a create the server hasn't seen yet is missing for a reason of our own making.
        if (response.FullSync)
        {
            var live = response.Changes.Select(c => new ResourceKey(c.ResourceType, c.Id)).ToHashSet();

            // Deliberately not pruning the on-demand completed fetch here. A full sync returns the
            // live set, and a task completed weeks ago is not in it — so treating absence as deletion
            // emptied the whole list on any full sync, which reads as "you have completed nothing".
            // A completed task that really is deleted arrives as a tombstone, which Forget handles.
            foreach (var type in ResourceType.All)
            {
                foreach (var id in Model.Keys(type))
                {
                    var stale = new ResourceKey(type, id);
                    if (live.Contains(stale) || pendingKeys.Contains(stale) || reorderedKeys.ContainsKey(stale))
                        continue;

                    if (Model.Remove(type, id))
                        deletes.Add(stale);
                }
            }
        }

        for (var i = _deferredDeletes.Count - 1; i >= 0; i--)
        {
            var deferred = _deferredDeletes[i];
            if (pendingKeys.Contains(deferred) || reorderedKeys.ContainsKey(deferred))
                continue;
            _deferredDeletes.RemoveAt(i);
            Forget(deferred.Type, deferred.Id);
            if (Model.Remove(deferred.Type, deferred.Id))
                deletes.Add(deferred);
        }

        // The token moves past these tombstones, so the server will never resend them: they have to
        // survive a restart, and go in with the token so a crash can't land between the two.
        var token = response.SyncToken ?? Model.SyncToken;
        Model.SyncToken = token;
        _store.SaveSync(upserts, deletes, token, _deferredDeletes);
    }

    /// <summary>
    /// Takes the server's copy of a resource that queued writes own: into their priors, and onto
    /// the local copy wherever none of them wrote.
    /// </summary>
    /// <remarks>
    /// Dropped, as it was, the server's change was lost for good once the token moved past it, and a
    /// write that then failed rolled back to the state before it, stale since. Now each write's prior
    /// gets the server's values for every field nothing queued before it wrote, which keeps the
    /// chain <see cref="PassOn"/> relies on: the earliest write of a field holds the server's value,
    /// and each later one what the write before it put there.
    ///
    /// The local copy keeps every field a queued write wrote, so what the user did stays on screen,
    /// and takes the rest from the server, the way a pending reorder always took all but its
    /// position. Not when a queued write owns the whole resource, a delete say: there's no local copy
    /// to put it on, and its prior is what comes back if the delete fails.
    /// </remarks>
    /// <param name="key">The resource</param>
    /// <param name="server">The server's copy of it</param>
    /// <returns>What the local copy becomes, or null to leave it as it is</returns>
    private JsonObject? TakeServerCopy(ResourceKey key, JsonObject server)
    {
        var written = new HashSet<string>(StringComparer.Ordinal);
        var whole = false;
        var onlyReorders = true;

        foreach (var cmd in _outbox.Where(c => c.State == OutboxState.Pending).OrderBy(c => c.Seq))
        {
            if (!Owns(cmd, key, out var fields))
                continue;

            if (!whole)
                FoldIntoPrior(cmd, key, server, written, fields);

            if (fields is null)
                whole = true;
            else
                written.UnionWith(fields);

            onlyReorders &= Reorder.For(cmd.Type) is not null;
        }

        if (whole)
            return null;

        // Not held here and owned only by a reorder, which never needed a local copy to take the
        // server's: as before, it's taken whole. Owned by anything else, it stays as it was.
        if (Model.Get(key.Type, key.Id) is not { } current)
            return onlyReorders ? server.DeepClone().AsObject() : null;

        var merged = server.DeepClone().AsObject();
        foreach (var field in written)
            if (current.TryGetPropertyValue(field, out var mine))
                merged[field] = mine?.DeepClone();

        return merged;
    }

    /// <summary>
    /// Whether a queued write owns a resource until it lands, and which of its fields.
    /// </summary>
    /// <remarks>
    /// The same writes <see cref="PendingResourceKeys"/> and <see cref="PendingReorderKeys"/> name.
    /// A create isn't among them: the server never sends anything under the id it was given here.
    /// </remarks>
    /// <param name="cmd">A pending write</param>
    /// <param name="key">The resource</param>
    /// <param name="fields">The fields it wrote, or null when it owns the whole resource</param>
    private bool Owns(OutboxCommand cmd, ResourceKey key, out IReadOnlyList<string>? fields)
    {
        fields = null;

        if (cmd.TempId is not null)
            return false;

        var args = ParseArgs(cmd);

        if (Reorder.For(cmd.Type) is { } kind)
        {
            fields = [kind.Order];
            return kind.Resource == key.Type && NestedIds(args).Contains(key.Id);
        }

        if (cmd.PriorJson is null || args["id"] is not JsonValue id || ResourceTypeFor(cmd) != key.Type)
            return false;

        var named = id.ToString() == key.Id;
        if (!named && !(cmd.Type is "item_move" or "item_close" && CarriedBy(id.ToString(), cmd.PriorJson).Contains(key.Id)))
            return false;

        fields = cmd.Type switch
        {
            "item_move" => named ? MovedFields : CarriedFields,
            "item_close" or "item_uncomplete" => ["checked"],
            _ when WritesNamedFields(cmd) => args.Select(a => a.Key).Where(k => k != "id").ToList(),
            _ => null,
        };
        return true;
    }

    /// <summary>
    /// Writes the server's copy of a resource into what a queued write recorded of it, leaving the
    /// fields an earlier queued write wrote.
    /// </summary>
    /// <param name="cmd">The queued write</param>
    /// <param name="key">The resource</param>
    /// <param name="server">The server's copy of it</param>
    /// <param name="writtenBefore">The fields written by queued writes before this one</param>
    /// <param name="fields">The fields this one wrote, or null for the whole resource</param>
    private void FoldIntoPrior(OutboxCommand cmd, ResourceKey key, JsonObject server, HashSet<string> writtenBefore, IReadOnlyList<string>? fields)
    {
        if (cmd.PriorJson is null || TryParseNode(cmd.PriorJson) is not { } node)
            return;

        var changed = false;

        foreach (var entry in PriorEntries(node))
        {
            // A cascading delete wraps each resource with its type, since one can span several.
            var prior = entry["resource"] is JsonObject inner
                ? entry["type"]?.ToString() == key.Type ? inner : null
                : entry;

            if (prior?["id"]?.ToString() != key.Id)
                continue;

            foreach (var (field, value) in server)
                if (!writtenBefore.Contains(field))
                    prior[field] = value?.DeepClone();

            // One this write wrote that the server doesn't have was added by the write, and rolling
            // it back takes it off again (Rewound).
            foreach (var field in fields ?? [])
                if (!writtenBefore.Contains(field) && !server.ContainsKey(field))
                    prior.Remove(field);

            changed = true;
        }

        if (!changed)
            return;

        cmd.PriorJson = node.ToJsonString();
        _store.UpdateCommand(cmd);

        if (!_undoable.TryGetValue(cmd.Uuid, out var undo) || undo.PriorJson is null) return;

        // A delete that's landed is undone by making the task again from what was recorded, and
        // that should be the task as the server last had it too. An edit is undone by putting back
        // the fields it changed, so it takes the server's values for those.
        if (undo.WrittenJson is null)
        {
            _undoable[cmd.Uuid] = undo with { PriorJson = cmd.PriorJson };
            return;
        }

        var was = Fields(undo.PriorJson);
        foreach (var field in was.Select(f => f.Key).Where(f => !writtenBefore.Contains(f)).ToList())
        {
            was[field] = field == "labels" ? Identified(server[field], HeldLabelId) : server[field]?.DeepClone();
        }

        _undoable[cmd.Uuid] = undo with { PriorJson = was.ToJsonString() };
    }

    private void CascadeCancel(OutboxCommand createCommand)
    {
        // Cancel the create, everything that referenced it, and — transitively — anything that
        // referenced those, so a whole offline-built subtree rolls back in one go.
        var doomedIds = new HashSet<string>();
        if (createCommand.TempId is { } rootTemp)
            doomedIds.Add(rootTemp);

        var doomed = new List<OutboxCommand> { createCommand };
        bool grew;
        do
        {
            grew = false;
            foreach (var c in _outbox)
            {
                if (doomed.Contains(c) || !ReferencesAny(c, doomedIds))
                    continue;
                doomed.Add(c);
                if (IsCreate(c) && c.TempId is { } temp)
                    doomedIds.Add(temp);
                grew = true;
            }
        }
        while (grew);

        foreach (var d in doomed)
        {
            if (IsCreate(d) && d.TempId is { } temp)
                RemoveObject(temp);
            _outbox.Remove(d);
            ForgetUndoable(d.Uuid);
        }

        // A cancelled move, reorder or close leaves the tasks it touched where it put them, and the
        // server will never be told about it — a task indented under one whose add was refused is
        // left under a parent that isn't there, and one ticked off with it stays ticked. So they're
        // put back the way a refused one's are. After the removals, so nothing's written to a task
        // that's going anyway. Not one that has failed: that was put back when it did.
        //
        // Latest first, so a task two of them moved goes back where the earlier one found it. The
        // later one's priors have it where the earlier one put it, which can be under a task that's
        // just gone.
        foreach (var d in doomed.OrderByDescending(c => c.Seq))
            if (d.State == OutboxState.Pending && (d.Type is "item_move" or "item_close" || Reorder.For(d.Type) is not null))
                RestorePriors(d);

        _store.DeleteCommands(doomed.Select(c => c.Uuid).ToList());

        // A command can have recorded one of them without naming it. A project or section delete
        // records everything it took, and a label delete every task wearing the label, so neither
        // is cancelled here. Left in, rolling one back would put back something the server never
        // had, and nothing would ever say to take it away. Saved, so a restart doesn't bring the
        // entry back with it.
        foreach (var c in _outbox)
        {
            if (c.PriorJson is { } priors && PriorsWithout(priors, doomedIds) is { } kept)
            {
                c.PriorJson = kept;
                _store.UpdateCommand(c);
            }
        }
    }

    /// <summary>
    /// A command's priors without the entries for resources whose creates were refused.
    /// </summary>
    /// <remarks>
    /// Only an array of them loses anything. A command whose one prior is such a resource names
    /// it, so it was cancelled along with it.
    /// </remarks>
    /// <param name="priorJson">What the command recorded before it changed anything</param>
    /// <param name="dropped">The temporary ids of the refused creates</param>
    /// <returns>The priors without them, or null when none of them were there</returns>
    private static string? PriorsWithout(string priorJson, HashSet<string> dropped)
    {
        // Looked for as text first, the same as when renaming them.
        if (!dropped.Any(id => priorJson.Contains(id, StringComparison.Ordinal)) || TryParseNode(priorJson) is not JsonArray entries)
            return null;

        // A cascading delete holds each resource one level down.
        var removed = entries.RemoveAll(e => e is JsonObject entry
            && (entry["resource"] as JsonObject ?? entry)["id"] is JsonValue id
            && dropped.Contains(id.ToString()));

        return removed > 0 ? entries.ToJsonString() : null;
    }

    /// <summary>
    /// Resources a queued command owns until it resolves. Keyed by type as well as id: Todoist ids
    /// are only unique within a resource type, so a pending label edit would otherwise shadow the
    /// server's change to a task of the same id — and that change is gone for good, because the
    /// sync token advances past it either way.
    /// </summary>
    private HashSet<ResourceKey> PendingResourceKeys()
    {
        var keys = new HashSet<ResourceKey>();
        foreach (var c in _outbox.Where(c => c.State == OutboxState.Pending))
        {
            if (c.TempId is not null)
            {
                keys.Add(new ResourceKey(ResourceTypeFor(c), c.TempId));
                continue;
            }

            // Only a command that actually mutated a local copy has something to protect. A command
            // aimed at a resource we never held must not shadow the server's version of it, which
            // would be dropped for good once the sync token advances past that change.
            if (c.PriorJson is null || IdsIn(c).Id is not { } id) continue;

            keys.Add(new ResourceKey(ResourceTypeFor(c), id));

            // A move carries the sub-tasks with it, and they're in its priors because it changed
            // them. Left unowned, the server's word on one arrives before it has moved them and
            // pulls the sub-task back to where it was. A close ticks off the sub-tasks under it,
            // and holds them for the same reason.
            if (c.Type is "item_move" or "item_close" && TryParseNode(c.PriorJson) is JsonArray priors)
            {
                foreach (var prior in priors)
                    if (prior is JsonObject o && o["id"] is JsonValue carried)
                        keys.Add(new ResourceKey(ResourceTypeFor(c), carried.ToString()));
            }
        }
        return keys;
    }

    /// <summary>
    /// What a queued reorder has placed, and which field holds the position it placed it in.
    /// </summary>
    /// <remarks>
    /// The position is ours until the command lands, but nothing else about the resource is, so
    /// these are tracked apart from resources with a genuine pending edit.
    ///
    /// The field comes back with the key because it isn't the same field for all three: a section
    /// keeps its place in <c>section_order</c>. Held as one name, a pending section reorder would
    /// protect a <c>child_order</c> it doesn't have and lose the order it does.
    /// </remarks>
    /// <returns>Each placed resource, against the name of the field holding its position</returns>
    private Dictionary<ResourceKey, string> PendingReorderKeys()
    {
        var held = new Dictionary<ResourceKey, string>();

        foreach (var c in _outbox.Where(c => c.State == OutboxState.Pending))
        {
            foreach (var (order, id) in IdsIn(c).Placed)
            {
                held[new ResourceKey(ResourceTypeFor(c), id)] = order;
            }
        }

        return held;
    }

    /// <summary>
    /// Ids a reorder carries in its array, whichever of the three arrays that is.
    /// </summary>
    /// <remarks>
    /// All three field names are looked for rather than the one belonging to this command's type.
    /// Nothing else queued uses any of them, and asking by type would mean the caller knowing which
    /// kind of reorder it had before it could find out whether it had one at all.
    /// </remarks>
    /// <param name="args">A queued command's arguments</param>
    /// <returns>The ids it places, or nothing when it places none</returns>
    private static IEnumerable<string> NestedIds(JsonObject args)
    {
        foreach (var kind in Reorder.All)
        {
            if (args[kind.Field] is not JsonArray placed)
                continue;

            foreach (var entry in placed)
                if (entry is JsonObject o && o["id"] is JsonValue id)
                    yield return id.ToString();
        }
    }

    /// <summary>
    /// Forces one full sync when the cache predates a resource type the client now asks for.
    /// </summary>
    /// <remarks>
    /// An incremental sync returns only what has changed, and there is no per-resource watermark —
    /// so a type added in a later version never arrives for anyone who already synced, and the
    /// feature built on it stays silently dead. The singletons are the tell: every account has
    /// them, so one missing means the set has grown since this cache was written.
    ///
    /// Workspaces aren't singletons, and plenty of accounts have none, so their tell is a workspace
    /// project held with no workspace at all to put it under. Not one workspace missing: a
    /// workspace the server doesn't send would then mean a full sync on every start.
    ///
    /// The store on disk catches a type added since by itself, whether or not it leaves a tell like
    /// these: it doesn't hand back a token saved while fewer types were asked for.
    /// </remarks>
    private void ResyncIfResourcesAreMissing()
    {
        if (Model.SyncToken == "*")
            return;

        var missing = Model.Get(ResourceType.User, ResourceType.User) is null
                      || Model.Get(ResourceType.UserPlanLimits, ResourceType.UserPlanLimits) is null
                      || (Model.Keys(ResourceType.Workspaces).Count == 0 && Model.Projects().Any(p => p.WorkspaceId is not null));

        if (missing)
            Model.SyncToken = "*";
    }

    /// <summary>
    /// Raised when the local copy of an account has been wiped, so anything else holding that
    /// account's data can go with it — the downloaded attachments among it.
    /// </summary>
    /// <remarks>
    /// Raised while the engine is locked, so a handler must not call back into it. Deleting files
    /// is what this is for.
    /// </remarks>
    public event Action? Purged;

    /// <summary>
    /// Raised when a write has been queued, so whatever drives the sync loop can go now rather
    /// than waiting for its own clock to come round.
    /// </summary>
    /// <remarks>
    /// Every write goes into the outbox through one place, so this fires for all of them and no
    /// caller has to remember to say so. Remembering is what went wrong before: the writes either
    /// side of a comment asked for a sync and the comment didn't, so it sat under "Not sent yet"
    /// for up to three quarters of a minute on a window that was online and idle.
    ///
    /// Raised while the engine is locked, like <see cref="Purged"/>, so a handler must not call
    /// back into it. Waking a loop is what this is for.
    /// </remarks>
    public event Action? Queued;

    /// <summary>
    /// Drops the token once the server has turned it away, and holds the account until another
    /// comes.
    /// </summary>
    /// <remarks>
    /// Called with the lock held. The cache and the queue stay: the likeliest reason for a
    /// rejection is the token being regenerated on the same account, and wiping then would lose
    /// whatever was captured offline. Whether the next token's account is this one is checked when
    /// it arrives (<see cref="AcceptToken"/>), and that's where a different account's wipe happens.
    ///
    /// A request can outlive the token it was sent with: signing out waits only so long for a sync
    /// on its way back, and a slow quick-add can land after a new token has been pasted. Its
    /// rejection is about the token it carried, so it mustn't clear whichever one is stored now.
    /// </remarks>
    /// <param name="rejected">The token the request went out with</param>
    private void ForgetRejectedToken(string rejected)
    {
        // One that can't be read just now can't be compared, and is taken to be the one that went:
        // it's the stored token, so it's what the request was sent with unless a new one has since
        // been saved, and a store that's just saved one can read it.
        var stored = _secrets.ReadToken();
        if (stored.Token is { } token ? token != rejected : !stored.Unreachable) return;

        _log?.Warn("Todoist rejected the token. It has been cleared; the account's cache and queued changes are kept for the next one.");

        // On hold before the token's forgotten, so a store that can't delete it can't leave the
        // account carrying on as if nothing had been rejected. Forgotten rather than cleared, since
        // this holds the lock the window reads through, and clearing waits out a file that another
        // program has open.
        _awaitingToken = true;
        try
        {
            _secrets.ForgetToken();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A file another program has open, or a Keychain that won't remove the item. Either
            // way it's the rejection that's worth reporting, not this.
            _log?.Warn("The rejected token couldn't be deleted, so it's left for the next token to replace.", ex);
        }
    }

    /// <summary>The stored token, for a request about to go out. Called with the lock held.</summary>
    /// <remarks>
    /// No token here doesn't put the account on hold the way a rejection does: only Todoist turning
    /// a token away is reason to ask for another. A token that's stored but can't be read just now,
    /// a scanner holding its file say, is marked as such and says so, so a sync can wait for it and
    /// anything the user asked for can say why it didn't happen.
    /// </remarks>
    /// <exception cref="TodoistAuthException">There's no token to hand, so there's nothing to send it with.</exception>
    private string TokenOrThrow()
    {
        var read = _secrets.ReadToken();
        if (read.Token is { } token) return token;

        throw read.Unreachable ? OutOfReach() : new TodoistAuthException(Strings.NotSignedIn);
    }

    /// <summary>What's thrown for a token that's stored but can't be read just now.</summary>
    private static TodoistAuthException OutOfReach() => new(Strings.TokenOutOfReach) { Unreachable = true };

    /// <summary>Whether anything at all is held: a resource, or a change waiting to be sent.</summary>
    private bool HoldsAnything => !Model.IsEmpty || _outbox.Count > 0;

    private void PurgeLocal()
    {
        _generation++;
        Model.Clear();
        Model.SyncToken = "*";
        _outbox.Clear();
        _deferredDeletes.Clear();
        _heldUploads.Clear();
        _undoStack.Clear();
        _undoable.Clear();
        _undoBatch.Clear();
        _redoStack.Clear();
        _completed.Clear();
        _store.Purge();

        // A prior account's files must not linger any more than its tasks do.
        Purged?.Invoke();
    }

    private void RemoveObject(string id)
    {
        if (Model.Find(id) is { } found)
        {
            _store.DeleteResource(found.Type, id);
            Model.Remove(found.Type, id);
        }
    }

    /// <summary>A command still in the outbox, or null.</summary>
    /// <remarks>
    /// Looked for from the newest end. Undo looks for the writes it's taking back, which are the
    /// newest, newest first, and looked for from the oldest end, taking back a batch of thousands
    /// walked the whole queue for each one.
    /// </remarks>
    /// <param name="uuid">The command's uuid</param>
    /// <returns>The command, or null when it's been sent and settled or was never queued</returns>
    private OutboxCommand? QueuedCommand(string uuid) => _outbox.FindLast(c => c.Uuid == uuid);

    /// <summary>Takes a command out of the outbox here, looked for from the newest end as <see cref="QueuedCommand"/> is.</summary>
    /// <param name="cmd">The command</param>
    private void Unqueue(OutboxCommand cmd)
    {
        if (_outbox.LastIndexOf(cmd) is var at and >= 0) _outbox.RemoveAt(at);
    }

    private void RemoveCommand(OutboxCommand cmd)
    {
        Unqueue(cmd);
        _store.DeleteCommands([cmd.Uuid]);
    }

    /// <summary>
    /// Whether a command's prior state is the form a cascading delete records: one entry per
    /// resource, each naming the type it carries, since one delete can span projects, sections and
    /// tasks. A reorder stores an array too, but of bare tasks — reading that as a delete would put
    /// an undo barrier in front of a write that is perfectly reversible.
    /// </summary>
    private static bool IsCascadingDelete(string? priorJson)
        => priorJson is not null
           && TryParseNode(priorJson) is JsonArray entries
           && entries.Count > 0
           && entries.All(e => e is JsonObject entry && entry["resource"] is JsonObject);

    /// <summary>Remembers a destructive write so <see cref="Undo()"/> can reverse it later.</summary>
    private void RecordUndoable(OutboxCommand cmd, string id, string? prior)
        => Remember(cmd.Uuid, new UndoableWrite(cmd.Type, id, prior));

    /// <summary>
    /// Remembers an edit to a task so <see cref="Undo()"/> can put back what it changed.
    /// </summary>
    /// <remarks>
    /// Only the fields it did change, and nothing at all when there are none. A due date set to the
    /// day it was already on would otherwise be a press of Ctrl+Z that does nothing.
    /// </remarks>
    /// <param name="cmd">The edit's command</param>
    /// <param name="id">The task</param>
    /// <param name="before">The task as it was before the edit</param>
    /// <param name="unread">Whether its due date was then words Todoist had yet to read</param>
    /// <param name="labelIds">
    /// The ids the labels it named had when it was made, or null when it named none of the
    /// account's own
    /// </param>
    private void RecordEdit(OutboxCommand cmd, string id, JsonObject before, bool unread, JsonObject? labelIds)
    {
        var args = ParseArgs(cmd);
        var fields = args.Select(a => a.Key).Where(EditedFields.IsUndoable).ToList();
        if (fields.Count == 0) return;

        var was = EditedFields.Take(before, fields, unread);
        var written = EditedFields.Take(args, fields, unread: false);

        foreach (var field in fields.Where(f => EditedFields.Same(f, was[f], written[f])))
        {
            was.Remove(field);
            written.Remove(field);
        }

        if (written.Count == 0) return;

        foreach (var side in (JsonObject[])[was, written])
        {
            if (side.TryGetPropertyValue("labels", out var labels)) side["labels"] = Identified(labels, name => labelIds?[name]?.ToString());
        }

        Remember(cmd.Uuid, new UndoableWrite(cmd.Type, id, was.ToJsonString(), written.ToJsonString()));
    }

    /// <summary>
    /// Puts an edit still queued from before a restart back on the undo stack.
    /// </summary>
    /// <remarks>
    /// Edits made in one press carry its <see cref="PressMark"/>, and one queued straight after
    /// another from the same press goes back with it. Told apart by what they wrote, a move made
    /// after a repeat's words looked just like the date that goes with them.
    /// </remarks>
    /// <param name="cmd">The edit</param>
    /// <param name="chain">
    /// The press of the edits queued just before it, and the batch they went back on the stack as,
    /// or null when what was queued before it wasn't an edit
    /// </param>
    /// <param name="unread">
    /// The tasks whose due dates the queue has set from words so far, which this keeps up to date
    /// </param>
    /// <returns>The press and batch for the edit queued after it to carry on</returns>
    private (string Press, string Batch)? RecallEdit(OutboxCommand cmd, (string Press, string Batch)? chain, HashSet<string> unread)
    {
        var args = ParseArgs(cmd);
        if (args["id"]?.ToString() is not { } id) return null;

        var wasUnread = unread.Contains(id);

        if (args.TryGetPropertyValue("due", out var due))
        {
            if (EditedFields.IsUnread(due)) unread.Add(id);
            else unread.Remove(id);
        }

        if (cmd.PriorJson is null || TryParse(cmd.PriorJson) is not { } prior || prior.ContainsKey(UndoMark)) return null;

        var press = prior[PressMark]?.ToString();
        if (press is null || chain?.Press != press) chain = null;

        _batch = chain?.Batch;
        try
        {
            RecordEdit(cmd, id, prior, wasUnread, prior[LabelIdsMark] as JsonObject);
        }
        finally
        {
            _batch = null;
        }

        if (!_undoable.ContainsKey(cmd.Uuid)) return chain;

        return press is null ? null : chain ?? (press, BatchOf(cmd.Uuid));
    }

    /// <summary>Marks a destructive write that <see cref="Undo()"/> cannot reverse.</summary>
    private void RecordUndoBarrier(OutboxCommand cmd)
        => Remember(cmd.Uuid, new UndoableWrite(UndoBarrier, cmd.Uuid, null));

    /// <summary>
    /// Puts a write on the undo stack, dropping the oldest once it is deeper than anyone would
    /// reach. Barriers go on the same stack as everything else — closing recurring tasks makes one
    /// per keypress, so a stack that only ever grew would be a leak in a long session.
    /// </summary>
    /// <remarks>
    /// The depth counts batches rather than writes. Counting writes would trim a batch of sixty
    /// tasks to its last fifty, and Ctrl+Z would bring back most of what went rather than all of it.
    ///
    /// It's only measured when a write starts a batch, since one that carries on the batch before
    /// it adds no press to the stack. Measured for every write, a batch of thousands of tasks walked
    /// the whole stack once for each of them, with the gate held.
    /// </remarks>
    private void Remember(string uuid, UndoableWrite write)
    {
        var starts = _batch is null || _undoStack.Count == 0 || BatchOf(_undoStack[^1]) != _batch;

        _undoStack.Add(uuid);
        _undoable[uuid] = write;

        if (_batch is not null) _undoBatch[uuid] = _batch;

        while (starts && UndoDepth() > MaxUndoDepth)
        {
            ForgetOldestUndo();
        }
    }

    /// <summary>
    /// Drops the oldest press from the undo stack, every write of it.
    /// </summary>
    /// <remarks>
    /// Whole, rather than leaving a piece of a batch for Ctrl+Z to bring back by itself, and in one
    /// go: taken a write at a time from the front, each one shifted everything behind it.
    /// </remarks>
    private void ForgetOldestUndo()
    {
        var oldest = BatchOf(_undoStack[0]);
        var count = 1;
        while (count < _undoStack.Count && BatchOf(_undoStack[count]) == oldest)
        {
            count++;
        }

        foreach (var uuid in _undoStack.Take(count))
        {
            _undoable.Remove(uuid);
            _undoBatch.Remove(uuid);
        }

        _undoStack.RemoveRange(0, count);
    }

    /// <summary>How many separate Ctrl+Z presses the stack holds.</summary>
    private int UndoDepth()
    {
        // A batch's writes sit together on the stack, since the gate is held while it's made.
        var depth = 0;
        for (var i = 0; i < _undoStack.Count; i++)
        {
            if (i == 0 || BatchOf(_undoStack[i]) != BatchOf(_undoStack[i - 1])) depth++;
        }

        return depth;
    }

    /// <summary>The batch a write on the undo stack was made in, which is its own uuid for a write made alone.</summary>
    private string BatchOf(string uuid) => _undoBatch.GetValueOrDefault(uuid) ?? uuid;

    /// <summary>Takes one write off the undo stack.</summary>
    /// <remarks>
    /// Looked for from the top, where an undo takes writes from and a reopen finds its close. Looked
    /// for from the bottom, undoing a batch of thousands walked most of the stack for each one.
    ///
    /// Not looked for at all when it isn't remembered, since the stack and what it remembers are
    /// kept in step. Most calls are for writes that never went on the stack, or have already come
    /// off: an undo takes each write off before reversing it, and the reversal forgets it again.
    /// Each of those walked the whole stack and found nothing.
    ///
    /// An edit forgotten this way was refused or let go, so it never happened. The next edit to the
    /// same field found what this one had put there, and undoing that one would bring it back, so
    /// it's given what this one found instead.
    /// </remarks>
    /// <param name="uuid">The write's command</param>
    private void ForgetUndoable(string uuid)
    {
        if (!_undoable.Remove(uuid, out var write)) return;

        _undoBatch.Remove(uuid);

        if (_undoStack.LastIndexOf(uuid) is not (var at and >= 0)) return;

        _undoStack.RemoveAt(at);

        if (write.WrittenJson is null) return;

        var found = Fields(write.PriorJson!);

        for (var i = at; i < _undoStack.Count && found.Count > 0; i++)
        {
            if (_undoable.GetValueOrDefault(_undoStack[i]) is not { WrittenJson: not null } later || later.Id != write.Id) continue;

            var was = Fields(later.PriorJson!);
            var shared = found.Select(f => f.Key).Where(was.ContainsKey).ToList();
            foreach (var field in shared)
            {
                was[field] = found[field]?.DeepClone();
                found.Remove(field);
            }

            _undoable[_undoStack[i]] = later with { PriorJson = was.ToJsonString() };
        }
    }

    /// <summary>
    /// Makes everything <paramref name="write"/> puts on the undo stack one batch, so a single
    /// <see cref="Undo()"/> takes the lot back.
    /// </summary>
    /// <remarks>
    /// Call it holding the gate, which it keeps for the whole batch: a write from anywhere else
    /// landing halfway through would otherwise be taken back with it.
    /// </remarks>
    /// <param name="write">The writes to make</param>
    private void AsOneUndo(Action write)
    {
        // Nested, the outer batch is the one that counts: it's still one thing the user did.
        if (_batch is not null)
        {
            write();
            return;
        }

        _batch = Guid.NewGuid().ToString("N");
        try
        {
            write();
        }
        finally
        {
            _batch = null;
        }
    }

    /// <summary>Whether writes are being made all or nothing, so one inside doesn't start another.</summary>
    private bool _allOrNothing;

    /// <summary>
    /// Makes several writes in one transaction in the store, and in memory all of them or none.
    /// </summary>
    /// <remarks>
    /// One transaction rather than one per write, since each commit waits on the disk: five hundred
    /// tasks deleted together took 0.4 seconds, and the undo that brought them back 0.7.
    ///
    /// A store that gives out partway takes back everything from the first of them, here as well
    /// as on disk: the model, the queue, the undo stack and the completed tasks out of the archive.
    /// That's what a single write the store refuses leaves, since it's refused before anything
    /// changes. Left ahead of the store instead, the window would show a batch as done that a
    /// restart would lose.
    ///
    /// The queue goes back as the same commands, each with what it held, since a write can edit
    /// one already queued: letting a create go takes what it made out of other commands' priors,
    /// and reverting an edit passes what it found on to the next. They're put back into the same
    /// objects rather than swapped for copies, which a sync with them on the wire still holds.
    ///
    /// Copying all of it costs in proportion to what's queued and remembered, not to what the
    /// batch writes: about 0.9 ms and 480 KB with four thousand writes queued and a batch of four
    /// thousand on the undo stack, and a few microseconds with neither. Noting each change where
    /// it's made would cost only what's changed, but would put back only what every one of those
    /// places remembered to note.
    ///
    /// <see cref="Queued"/> is said once, after the batch is committed, rather than for each write:
    /// a thousand tasks deleted together would otherwise wake the loop a thousand times for a sync
    /// that can't start until the gate is let go, and tell it of writes a rollback then undoes.
    ///
    /// Call it holding the gate, which it keeps throughout. Nested, the outer one decides.
    /// </remarks>
    /// <param name="writes">The writes to make</param>
    private void AllOrNothing(Action writes)
    {
        if (_allOrNothing)
        {
            writes();
            return;
        }

        var outbox = _outbox.Select(c => (Command: c, Held: CommandFields.Of(c))).ToList();
        var undoStack = _undoStack.ToList();
        var undoable = _undoable.ToList();
        var undoBatch = _undoBatch.ToList();
        var redoStack = _redoStack.ToList();
        var completed = _completed.ToList();

        bool queued;
        _allOrNothing = true;
        _queuedInBatch = false;
        _unreadInBatch = null;
        Model.BeginJournal();
        try
        {
            using (var batch = _store.BeginBatch())
            {
                writes();
                batch.Commit();
            }

            Model.EndJournal();
        }
        catch
        {
            Model.RollBack();

            _outbox.Clear();
            foreach (var (command, held) in outbox)
            {
                held.Into(command);
                _outbox.Add(command);
            }

            Restore(_undoStack, undoStack);
            Restore(_undoable, undoable);
            Restore(_undoBatch, undoBatch);
            Restore(_redoStack, redoStack);
            Restore(_completed, completed);
            throw;
        }
        finally
        {
            _allOrNothing = false;
            queued = _queuedInBatch;
            _queuedInBatch = false;
            _unreadInBatch = null;
        }

        if (queued) SayQueued();
    }

    /// <summary>Whether a write was queued in the batch being made, to say so once it's committed.</summary>
    private bool _queuedInBatch;

    /// <summary>What a queued command holds that can change while it waits.</summary>
    private readonly record struct CommandFields(
        long Seq,
        string ArgsJson,
        string? PriorJson,
        bool InFlight,
        int Attempts,
        int NoVerdictRounds,
        DateTimeOffset? RetryAt,
        OutboxState State,
        string? LastError)
    {
        public static CommandFields Of(OutboxCommand c)
            => new(c.Seq, c.ArgsJson, c.PriorJson, c.InFlight, c.Attempts, c.NoVerdictRounds, c.RetryAt, c.State, c.LastError);

        /// <summary>Writes these back into the command they were read from.</summary>
        public void Into(OutboxCommand c)
        {
            c.Seq = Seq;
            c.ArgsJson = ArgsJson;
            c.PriorJson = PriorJson;
            c.InFlight = InFlight;
            c.Attempts = Attempts;
            c.NoVerdictRounds = NoVerdictRounds;
            c.RetryAt = RetryAt;
            c.State = State;
            c.LastError = LastError;
        }
    }

    /// <summary>Puts a list back to what it held.</summary>
    private static void Restore<T>(List<T> list, List<T> held)
    {
        list.Clear();
        list.AddRange(held);
    }

    /// <summary>Puts a dictionary back to what it held.</summary>
    private static void Restore<TKey, TValue>(Dictionary<TKey, TValue> map, List<KeyValuePair<TKey, TValue>> held)
        where TKey : notnull
    {
        map.Clear();
        foreach (var (key, value) in held)
        {
            map[key] = value;
        }
    }

    /// <summary>
    /// Commits an optimistic write to the durable store and queues its command. Callers mutate the
    /// in-memory model only after this returns, so a store failure can't leave a change on screen
    /// that was never persisted or queued.
    /// </summary>
    /// <remarks>
    /// In a batch, the store holds the write until the batch commits, and <see cref="AllOrNothing"/>
    /// takes back what's on screen if it doesn't.
    /// </remarks>
    /// <param name="type">The command's type</param>
    /// <param name="args">What to send with it</param>
    /// <param name="tempId">The temporary id of what it creates, or null when it creates nothing</param>
    /// <param name="prior">What it changes as it stood before, or null when there's nothing to put back</param>
    /// <param name="upserts">The local copies it changes</param>
    /// <param name="deletes">The local copies it removes</param>
    /// <param name="resending">
    /// Whether it's the sync sending something already done again, which isn't asked whether it's allowed
    /// </param>
    /// <param name="upload">An upload to delete once this is accepted, or null for none</param>
    /// <returns>The queued command</returns>
    /// <exception cref="NotPermittedException">The account isn't allowed to make the change</exception>
    private OutboxCommand Persist(
        string type,
        JsonObject args,
        string? tempId,
        string? prior,
        IReadOnlyList<StoredResource> upserts,
        IReadOnlyList<ResourceKey> deletes,
        bool resending = false,
        string? upload = null)
    {
        var cmd = new OutboxCommand
        {
            Uuid = Guid.NewGuid().ToString(),
            Type = type,
            TempId = tempId,
            ArgsJson = args.ToJsonString(),
            PriorJson = prior,
        };

        // Read-only until a token comes back. Refused here because every write passes through,
        // and before anything is stored, so a refused write leaves no trace the way a store
        // failure doesn't.
        if (_awaitingToken)
            throw new TodoistAuthException(Strings.TokenTurnedAway);

        // Here for the same reasons, and because the model still holds what's about to change.
        if (!resending) RequireAllowed(type, args);

        // Saved with the write it waits on, so a crash can't keep one without the other.
        var held = upload is null ? null : new HeldUpload(cmd.Uuid, Accepted: false);
        if (held is not null) upserts = [.. upserts, held.ToStored(upload!)];

        _store.ApplyLocalWrite(cmd, upserts, deletes);
        if (held is not null) _heldUploads[upload!] = held;
        _outbox.Add(cmd);
        _writesTo = null;

        // Only once it's stored, so a write the store refuses leaves redo as it found it.
        ForgetRedo();

        // Every write the engine takes passes through here, which is what makes this the one place
        // that has to say so. Not the outbox being loaded from the store on the way up — that is
        // the same writes being remembered, not new ones being made. A write in a batch is said
        // once the batch is committed, since until then it can still be taken back.
        if (_allOrNothing) _queuedInBatch = true;
        else SayQueued();

        return cmd;
    }

    /// <summary>Tells whoever's listening that a write has been queued.</summary>
    /// <remarks>
    /// Guarded the way the scheduler guards its own event, and for a sharper reason: by this point
    /// the write is in the store and in the outbox, so a subscriber that threw would unwind through
    /// the caller and have the window report a failure for a write that had already happened — and
    /// skip the refresh that would have shown it. The worst a swallowed one costs is the loop coming
    /// round on its own clock, which is where it was before any of this.
    /// </remarks>
    private void SayQueued()
    {
        try
        {
            Queued?.Invoke();
        }
        catch
        {
            // A subscriber's failure must not turn a write that landed into one that looks lost.
        }
    }

    private bool ReferencesAny(OutboxCommand cmd, HashSet<string> ids)
    {
        var read = IdsIn(cmd);
        foreach (var named in read.Named)
        {
            if (ids.Contains(named)) return true;
        }

        // Including a reorder's nested ids, so a doomed create takes its reorder with it.
        foreach (var (_, placed) in read.Placed)
        {
            if (ids.Contains(placed)) return true;
        }

        return false;
    }

    /// <summary>The ids a queued write's arguments name, read once and kept until they change.</summary>
    /// <remarks>
    /// Every round asks this of every pending write, twice to find what's due and again to find
    /// what the server mustn't overwrite, and nearly all of them are as they were last round.
    /// Parsing the arguments each time was half of what a round cost with a long queue. The parsed
    /// arguments themselves aren't kept, since callers change the object <see cref="ParseArgs"/>
    /// hands back.
    /// </remarks>
    /// <param name="cmd">The queued write</param>
    /// <returns>What its arguments name</returns>
    private ArgsIds IdsIn(OutboxCommand cmd)
    {
        if (_argsIds.TryGetValue(cmd, out var read) && ReferenceEquals(read.Args, cmd.ArgsJson))
        {
            return read;
        }

        var args = ParseArgs(cmd);
        var named = new List<string>();
        foreach (var key in IdKeys)
        {
            if (args.TryGetPropertyValue(key, out var n) && n is JsonValue v) named.Add(v.ToString());
        }

        var placed = new List<(string, string)>();
        foreach (var kind in Reorder.All)
        {
            if (args[kind.Field] is not JsonArray entries) continue;

            foreach (var entry in entries)
            {
                if (entry is JsonObject o && o["id"] is JsonValue id) placed.Add((kind.Order, id.ToString()));
            }
        }

        read = new ArgsIds(cmd.ArgsJson, args["id"] is JsonValue own ? own.ToString() : null, named, placed);
        _argsIds.AddOrUpdate(cmd, read);
        return read;
    }

    /// <summary>What <see cref="IdsIn"/> read of a queued write's arguments, and the text it read them from.</summary>
    /// <param name="Args">The write's arguments when they were read</param>
    /// <param name="Id">Its <c>id</c>, or null when it has none</param>
    /// <param name="Named">Each id it names under one of the reference keys, its own included</param>
    /// <param name="Placed">Each id a reorder places, with the field that holds its position</param>
    private sealed record ArgsIds(string Args, string? Id, IReadOnlyList<string> Named, IReadOnlyList<(string Order, string Id)> Placed);

    private static JsonObject ParseArgs(OutboxCommand cmd) => TryParse(cmd.ArgsJson) ?? new JsonObject();

    private static JsonObject? TryParse(string json) => TryParseNode(json) as JsonObject;

    private static JsonNode? TryParseNode(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsCreate(OutboxCommand cmd) => cmd.Type.EndsWith("_add", StringComparison.Ordinal);

    private string ResourceTypeFor(OutboxCommand cmd) => cmd.Type.Split('_')[0] switch
    {
        "project" => ResourceType.Projects,
        "folder" => ResourceType.Folders,
        "section" => ResourceType.Sections,
        "label" => ResourceType.Labels,
        "filter" => ResourceType.Filters,
        "reminder" => ResourceType.Reminders,
        "note" => CommentTypeFor(cmd),
        _ => ResourceType.Items,
    };

    /// <summary>
    /// Which of the two comment types a queued <c>note_*</c> command is aimed at.
    /// </summary>
    /// <remarks>
    /// Every other command says what it targets in its own name. A comment doesn't: Todoist files
    /// task comments under <c>notes</c> and project comments under <c>project_notes</c>, and writes
    /// both with the same command. An add names its owner in its args; an update or a delete carries
    /// only the comment's id, so the model is asked where that id is currently filed.
    /// </remarks>
    private string CommentTypeFor(OutboxCommand cmd)
    {
        var args = ParseArgs(cmd);

        if (args.ContainsKey("project_id"))
            return ResourceType.ProjectNotes;

        if (args.ContainsKey("item_id"))
            return ResourceType.Notes;

        return args["id"] is JsonValue id ? CommentTypeOf(id.ToString()) ?? ResourceType.Notes : ResourceType.Notes;
    }
}
