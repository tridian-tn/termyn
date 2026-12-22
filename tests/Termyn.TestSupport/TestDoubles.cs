using System.Text.Json.Nodes;
using Termyn.Core.Api;
using Termyn.Core.Logging;
using Termyn.Core.Platform;
using Termyn.Core.Sync;

namespace Termyn.TestSupport;

/// <summary>A clock stuck on one date, so date-sensitive tests are deterministic.</summary>
public sealed class FixedClock : IClock
{
    private TimeSpan _since;

    public FixedClock(DateOnly today) => Today = today;

    public DateOnly Today { get; }

    /// <summary>Midday, so converting into any timezone still lands on the same date.</summary>
    public DateTimeOffset UtcNow => new DateTimeOffset(Today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero) + _since;

    /// <summary>
    /// Moves the clock on, for a test about something that waits.
    /// </summary>
    /// <remarks>
    /// The day doesn't move with it. What this is for is the seconds and minutes something sits
    /// before it happens, and a test that wanted tomorrow would say so by building tomorrow.
    /// </remarks>
    /// <param name="by">How far to move it on</param>
    public void Advance(TimeSpan by) => _since += by;
}

/// <summary>A log that keeps its lines, so a test can read what would have been written.</summary>
public sealed class RecordingLog : ILog
{
    private readonly Lock _gate = new();

    public List<string> Lines { get; } = [];

    /// <summary>Everything written, as one string, for asserting that something isn't in it.</summary>
    /// <remarks>Safe to read while another thread's writing, which a test waiting on a line does.</remarks>
    public string All
    {
        get
        {
            lock (_gate)
                return string.Join(Environment.NewLine, Lines);
        }
    }

    public void Info(string message) => Add($"INFO {message}");

    public void Warn(string message, Exception? error = null) => Add($"WARN {message} {error}".TrimEnd());

    public void Error(string message, Exception? error = null) => Add($"ERROR {message} {error}".TrimEnd());

    private void Add(string line)
    {
        lock (_gate)
            Lines.Add(line);
    }
}

public sealed class FakeSecrets : ISecretStore
{
    public string? Stored = "tok";

    /// <summary>Whether the stored token is there but out of reach, as a locked Keychain's is.</summary>
    public bool Unreachable;

    public string? GetToken() => Unreachable ? null : Stored;

    /// <summary>What clearing the token throws instead, as a file another program won't let go of does.</summary>
    public Exception? ClearThrows;

    public TokenRead ReadToken() => Unreachable ? new(null, Unreachable: Stored is not null) : new(Stored);
    public void SetToken(string token) => Stored = token;

    public void ClearToken()
    {
        if (ClearThrows is { } refusal) throw refusal;

        Stored = null;
    }
}

public sealed class FakeApi : ITodoistApi
{
    /// <summary>Builds the response for each sync, given the commands that were flushed.</summary>
    public Func<IReadOnlyList<Command>, SyncResponse>? Next;

    /// <summary>Convenience for tests that always want the same response.</summary>
    public SyncResponse Response
    {
        set => Next = _ => value;
    }

    /// <summary>
    /// The server taking every write it's sent, and naming what each one made.
    /// </summary>
    /// <param name="ids">The id to give what each kind of command makes, by its type</param>
    /// <param name="changes">What the server sends back, under the ids it gave</param>
    /// <returns>A responder for <see cref="Next"/></returns>
    public static Func<IReadOnlyList<Command>, SyncResponse> Naming(
        IReadOnlyDictionary<string, string> ids,
        params ResourceChange[] changes)
        => commands => new SyncResponse
        {
            SyncToken = "s1",
            Changes = changes,
            SyncStatus = commands.ToDictionary(c => c.Uuid, _ => new CommandResult(true, null, null)),
            TempIdMapping = commands
                .Where(c => c.TempId is not null && ids.ContainsKey(c.Type))
                .ToDictionary(c => c.TempId!, c => ids[c.Type]),
        };

    public Exception? Throw;
    public bool AcceptToken = true;

    /// <summary>The account the probe says an accepted token belongs to.</summary>
    public string? TokenUserId = "u1";
    public int ValidateCalls;
    public IReadOnlyList<Command> LastCommands = [];

    public Task<SyncResponse> SyncAsync(string token, string syncToken, IReadOnlyList<string> resourceTypes, IReadOnlyList<Command> commands, CancellationToken ct = default)
    {
        LastCommands = commands;
        if (Throw is not null)
            throw Throw;
        return Task.FromResult(Next is not null ? Next(commands) : new SyncResponse { SyncToken = syncToken });
    }

    public Task<TokenProbe> ValidateTokenAsync(string token, CancellationToken ct = default)
    {
        ValidateCalls++;
        return Throw is not null
            ? throw Throw
            : Task.FromResult(AcceptToken ? new TokenProbe(true, TokenUserId) : TokenProbe.Rejected);
    }

    /// <summary>Builds the completed page for each request, so paging can be exercised.</summary>
    public Func<CompletedQuery, CompletedPage>? Completed;

    /// <summary>Every completed-items query made, in order, for asserting on scope and paging.</summary>
    public List<CompletedQuery> CompletedQueries = [];

    public async Task<CompletedPage> GetCompletedAsync(string token, CompletedQuery query, CancellationToken ct = default)
    {
        CompletedQueries.Add(query);

        if (CompletedHold is { } hold)
            await hold.WaitAsync(ct);

        if (CompletedThrow is not null)
            throw CompletedThrow;
        return Completed is not null ? Completed(query) : new CompletedPage([], null);
    }

    /// <summary>Held until this finishes, for a test that looks at a fetch while it's on its way.</summary>
    public Task? CompletedHold;

    /// <summary>Kept apart from <see cref="Throw"/> so a test can fail one call without failing sync.</summary>
    public Exception? CompletedThrow;

    // ---- Attachments ------------------------------------------------------------------------------

    /// <summary>What a download writes, or unset for a server that has no such file.</summary>
    public byte[]? FileBytes;

    /// <summary>Kept apart from <see cref="Throw"/> so a test can fail a transfer without failing sync.</summary>
    public Exception? TransferThrow;

    /// <summary>Held until this finishes, for a test that looks at an upload or an upload's delete while it's on its way.</summary>
    public Task? TransferHold;

    /// <summary>Every url downloaded, in order.</summary>
    public List<string> Downloaded = [];

    /// <summary>Every url whose upload was deleted, in order.</summary>
    public List<string> DeletedUploads = [];

    /// <summary>What each upload returns as its <c>file_attachment</c>, given the name it was sent.</summary>
    public Func<string, JsonObject>? Upload;

    /// <summary>The bytes each upload actually carried, so a test can check what was sent.</summary>
    public List<byte[]> Uploaded = [];

    /// <summary>The project each upload named, null where it named none.</summary>
    public List<string?> UploadProjects = [];

    public async Task DownloadAsync(string token, string fileUrl, Stream destination, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        Downloaded.Add(fileUrl);
        if (TransferThrow is not null)
            throw TransferThrow;

        var bytes = FileBytes ?? throw new TodoistNetworkException("no such file");

        // In two goes, so a test can see progress being reported rather than only its total.
        var half = bytes.Length / 2;
        await destination.WriteAsync(bytes.AsMemory(0, half), ct);
        progress?.Report(half);
        await destination.WriteAsync(bytes.AsMemory(half), ct);
        progress?.Report(bytes.Length);
    }

    public async Task<JsonObject> UploadAsync(string token, Stream content, string fileName, string? projectId, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        Uploaded.Add(buffer.ToArray());
        UploadProjects.Add(projectId);

        if (TransferHold is { } hold)
            await hold.WaitAsync(ct);

        if (TransferThrow is not null)
            throw TransferThrow;

        return Upload is not null
            ? Upload(fileName)
            : new JsonObject
            {
                ["file_name"] = fileName,
                ["file_size"] = buffer.Length,
                ["file_type"] = "application/octet-stream",
                ["file_url"] = $"https://files.todoist.test/{fileName}",
                ["upload_state"] = "completed",
            };
    }

    public async Task DeleteUploadAsync(string token, string fileUrl, CancellationToken ct = default)
    {
        DeletedUploads.Add(fileUrl);

        if (TransferHold is { } hold)
            await hold.WaitAsync(ct);

        if (TransferThrow is not null)
            throw TransferThrow;
    }
}

/// <summary>An in-memory store whose durable write fails, standing in for a full or unwritable disk.</summary>
public sealed class FailingWriteStore : ISnapshotStore
{
    private readonly InMemorySnapshotStore _inner = new();

    public StoredSnapshot Load() => _inner.Load();
    public void SaveSync(IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes, string syncToken, IReadOnlyList<ResourceKey>? deferredDeletes = null) => _inner.SaveSync(upserts, deletes, syncToken, deferredDeletes);
    public void PutResource(string type, string id, string json) => _inner.PutResource(type, id, json);
    public void DeleteResource(string type, string id) => _inner.DeleteResource(type, id);
    public void RenameResource(string type, string oldId, string newId) => _inner.RenameResource(type, oldId, newId);
    public void UpdateCommand(OutboxCommand command) => _inner.UpdateCommand(command);
    public void DeleteCommands(IReadOnlyList<string> uuids) => _inner.DeleteCommands(uuids);
    public IStoreBatch BeginBatch() => _inner.BeginBatch();
    public void Purge() => _inner.Purge();
    public void Dispose() => _inner.Dispose();

    public long ApplyLocalWrite(OutboxCommand command, IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes)
        => throw new IOException("disk full");
}

/// <summary>
/// An in-memory store that runs out of room partway, standing in for a disk that fills up in the
/// middle of a batch.
/// </summary>
public sealed class FillingStore(InMemorySnapshotStore inner) : ISnapshotStore
{
    /// <summary>How many more writes it takes before it fails, counting command deletes as writes.</summary>
    public int WritesLeft { get; set; } = int.MaxValue;

    /// <summary>Whether reading the store fails, as it would from a disk that's given out.</summary>
    public bool LoadFails { get; set; }

    /// <summary>Whether saving what a sync brought fails, as it would on a full disk.</summary>
    public bool SyncSaveFails { get; set; }

    /// <summary>How many more batches it commits before a commit fails and the batch is lost, as SQLite loses one.</summary>
    public int CommitsLeft { get; set; } = int.MaxValue;

    /// <summary>How many batches have been committed.</summary>
    public int Commits { get; private set; }

    /// <summary>How many writes were made with no batch open, each of which a disk would commit by itself.</summary>
    public int LooseWrites { get; private set; }

    /// <summary>The batch open now, or null when there's none.</summary>
    private Counted? _open;

    public StoredSnapshot Load() => LoadFails ? throw new IOException("unreadable") : inner.Load();
    public void Purge() => inner.Purge();
    public void Dispose() => inner.Dispose();

    public void SaveSync(IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes, string syncToken, IReadOnlyList<ResourceKey>? deferredDeletes = null)
    {
        Note();
        if (SyncSaveFails) throw new IOException("disk full");

        inner.SaveSync(upserts, deletes, syncToken, deferredDeletes);
    }

    public void PutResource(string type, string id, string json)
    {
        Note();
        inner.PutResource(type, id, json);
    }

    public void DeleteResource(string type, string id)
    {
        Note();
        inner.DeleteResource(type, id);
    }

    public void RenameResource(string type, string oldId, string newId)
    {
        Note();
        inner.RenameResource(type, oldId, newId);
    }

    public void UpdateCommand(OutboxCommand command)
    {
        Note();
        inner.UpdateCommand(command);
    }

    public long ApplyLocalWrite(OutboxCommand command, IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes)
    {
        Note();
        Spend();
        return inner.ApplyLocalWrite(command, upserts, deletes);
    }

    public void DeleteCommands(IReadOnlyList<string> uuids)
    {
        Note();
        Spend();
        inner.DeleteCommands(uuids);
    }

    public IStoreBatch BeginBatch() => _open = new Counted(this, inner.BeginBatch());

    private void Spend()
    {
        if (WritesLeft-- <= 0) throw new IOException("disk full");
    }

    /// <summary>Counts a write made with no batch open.</summary>
    private void Note()
    {
        if (_open is null) LooseWrites++;
    }

    /// <summary>The inner store's batch, counting the commits it gets.</summary>
    private sealed class Counted(FillingStore store, IStoreBatch batch) : IStoreBatch
    {
        public void Commit()
        {
            if (store.CommitsLeft-- <= 0) throw new IOException("commit failed");

            batch.Commit();
            store.Commits++;
            Close();
        }

        public void Dispose()
        {
            Close();
            batch.Dispose();
        }

        /// <summary>Lets the store's writes count as loose again.</summary>
        private void Close()
        {
            if (store._open == this) store._open = null;
        }
    }
}

/// <summary>An in-memory store that can't be emptied, standing in for a cache file that's locked.</summary>
public sealed class UnpurgeableStore : ISnapshotStore
{
    private readonly InMemorySnapshotStore _inner = new();

    public StoredSnapshot Load() => _inner.Load();
    public void SaveSync(IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes, string syncToken, IReadOnlyList<ResourceKey>? deferredDeletes = null) => _inner.SaveSync(upserts, deletes, syncToken, deferredDeletes);
    public void PutResource(string type, string id, string json) => _inner.PutResource(type, id, json);
    public void DeleteResource(string type, string id) => _inner.DeleteResource(type, id);
    public void RenameResource(string type, string oldId, string newId) => _inner.RenameResource(type, oldId, newId);
    public void UpdateCommand(OutboxCommand command) => _inner.UpdateCommand(command);
    public void DeleteCommands(IReadOnlyList<string> uuids) => _inner.DeleteCommands(uuids);
    public long ApplyLocalWrite(OutboxCommand command, IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes) => _inner.ApplyLocalWrite(command, upserts, deletes);
    public IStoreBatch BeginBatch() => _inner.BeginBatch();
    public void Dispose() => _inner.Dispose();

    public void Purge() => throw new IOException("locked");
}

/// <summary>Shorthand for building the raw resource JSON tests feed into the model.</summary>
public static class Json
{
    public static JsonObject Object(string json) => (JsonObject)JsonNode.Parse(json)!;

    public static ResourceChange Change(string type, string id, string json)
        => new(type, id, false, Object(json));

    public static ResourceChange Deleted(string type, string id)
        => new(type, id, true, new JsonObject { ["id"] = id });
}
