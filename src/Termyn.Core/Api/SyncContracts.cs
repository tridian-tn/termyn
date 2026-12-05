using System.Text.Json.Nodes;

namespace Termyn.Core.Api;

/// <summary>A write command sent to the Todoist sync endpoint. <paramref name="Args"/> carries only
/// the fields being changed, so unmodelled server fields are never overwritten.</summary>
public sealed record Command(string Type, string Uuid, string? TempId, JsonObject Args);

/// <summary>A single resource returned by a sync read — an upsert, or a tombstone when
/// <paramref name="IsDeleted"/> is true.</summary>
public sealed record ResourceChange(string ResourceType, string Id, bool IsDeleted, JsonObject Json);

/// <summary>Per-command outcome from a sync write.</summary>
/// <param name="HttpCode">
/// The status the server gave the refusal, when it said. It tells a refusal worth trying again (a
/// 429 or a 5xx) from one that will never succeed
/// </param>
public sealed record CommandResult(bool Ok, string? ErrorCode, string? Error, int? HttpCode = null);

/// <summary>
/// What to fetch from the completed-items endpoints. The window is required by the API and capped at
/// three months of completion dates, or six weeks of due dates.
/// </summary>
/// <param name="Cursor">The previous page's <c>next_cursor</c>, or null for the first page.</param>
/// <param name="ByDueDate">
/// Whether the window is of the days the tasks were due rather than the days they were finished
/// </param>
public sealed record CompletedQuery(
    DateTimeOffset Since,
    DateTimeOffset Until,
    string? Cursor = null,
    int Limit = 100,
    bool ByDueDate = false)
{
    /// <summary>The furthest back one request may reach, per the endpoint's own limit.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(90);
}

/// <summary>One page of completed tasks. <paramref name="NextCursor"/> is null on the last page.</summary>
public sealed record CompletedPage(IReadOnlyList<ResourceChange> Items, string? NextCursor);

/// <summary>What the token probe found out.</summary>
/// <param name="Accepted">False when Todoist turned the token away: a 401, or a 403 tagged as an auth failure</param>
/// <param name="UserId">
/// The account the token belongs to, or null when it was turned away or the answer didn't say
/// </param>
public sealed record TokenProbe(bool Accepted, string? UserId)
{
    public static readonly TokenProbe Rejected = new(false, null);
}

/// <summary>The parsed result of a sync read+write round-trip.</summary>
public sealed class SyncResponse
{
    /// <summary>
    /// The token to use for the next incremental sync, or <c>null</c> when the response carried
    /// none. A missing token must not reset the caller's position, which would force a full sync.
    /// </summary>
    public string? SyncToken { get; init; }

    public bool FullSync { get; init; }
    public IReadOnlyList<ResourceChange> Changes { get; init; } = [];
    public IReadOnlyDictionary<string, CommandResult> SyncStatus { get; init; } = new Dictionary<string, CommandResult>();
    public IReadOnlyDictionary<string, string> TempIdMapping { get; init; } = new Dictionary<string, string>();
}
