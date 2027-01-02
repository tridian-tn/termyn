namespace Termyn.Core.Model;

/// <summary>A Todoist task, reduced to the fields the list needs today.</summary>
public sealed class TaskItem
{
    public required string Id { get; init; }
    public required string Content { get; init; }

    /// <summary>
    /// The description under the task. Markdown, as the account stores it — Todoist's own editor
    /// is a rich-text skin over the same text, so what arrives here is the source and not a rendering
    /// of it.
    /// </summary>
    public string Description { get; init; } = string.Empty;

    public string? ProjectId { get; init; }
    public string? SectionId { get; init; }
    public string? ParentId { get; init; }
    public int ChildOrder { get; init; }
    public Priority Priority { get; init; } = Priority.P4;
    public IReadOnlyList<string> Labels { get; init; } = [];
    public bool Completed { get; init; }

    /// <summary>When it was ticked off, as the server wrote it. Null while the task is still active.</summary>
    public string? CompletedAt { get; init; }

    /// <summary>When the task was created, as the server wrote it — a UTC instant.</summary>
    public string? AddedAt { get; init; }

    /// <summary>
    /// Who the task is assigned to, who assigned it, and who added it, as Todoist's own user ids.
    /// </summary>
    /// <remarks>
    /// Only ever filled in for a task in a shared project; a list nobody else can see has nobody to
    /// assign anything to. Ids and not names — this client doesn't sync collaborators, so the only
    /// person it can name is the one whose account it is.
    /// </remarks>
    public string? ResponsibleUid { get; init; }

    public string? AssignedByUid { get; init; }

    public string? AddedByUid { get; init; }

    public string? DueDate { get; init; }

    /// <summary>
    /// The day the task has to be finished by, as the server wrote it.
    /// </summary>
    /// <remarks>
    /// A plain calendar date and never an instant, unlike a due date: a deadline is the day itself
    /// with no time of day and no timezone attached, so it needs none of the conversion a due date
    /// does. Null on a task that has no deadline, which is most of them.
    /// </remarks>
    public string? Deadline { get; init; }

    /// <summary>The schedule as it was written — "every Monday" — which is what a recurrence is.</summary>
    public string? DueText { get; init; }

    /// <summary>
    /// Whether closing this task advances it rather than finishing it. The server decides this from
    /// the due string; Termyn only reports what it is told.
    /// </summary>
    public bool IsRecurring { get; init; }
}

/// <summary>How a reminder is triggered.</summary>
public enum ReminderKind
{
    /// <summary>A number of minutes before the task falls due.</summary>
    Relative,

    /// <summary>A moment of its own, independent of the task's due date.</summary>
    Absolute,

    /// <summary>Arriving at or leaving a place. Shown but not edited — there is no map here.</summary>
    Location,

    /// <summary>
    /// Something Todoist has that this client doesn't know. Shown, never touched: a kind we can't
    /// describe is one we certainly can't recreate.
    /// </summary>
    Unknown,
}

/// <summary>A reminder on a task.</summary>
public sealed class Reminder
{
    public required string Id { get; init; }
    public string? ItemId { get; init; }
    public ReminderKind Kind { get; init; } = ReminderKind.Relative;

    /// <summary>Minutes before the due date, for a relative reminder.</summary>
    public int MinuteOffset { get; init; }

    /// <summary>When an absolute reminder fires, as the server wrote it.</summary>
    public string? DueDate { get; init; }

    /// <summary>
    /// The words an absolute reminder repeats on, such as "every sat 9am", or null for one that
    /// fires once. <see cref="DueDate"/> is then only the next time it fires, and is missing until
    /// the server has worked that out.
    /// </summary>
    public string? Schedule { get; init; }

    /// <summary>The place a location reminder watches, for display.</summary>
    public string? LocationName { get; init; }
}

/// <summary>
/// What a plan allows, the account's or a workspace's. Only the parts Termyn gates on are read; the
/// resource carries a great deal more.
/// </summary>
public sealed class PlanLimits
{
    public string PlanName { get; init; } = string.Empty;

    /// <summary>Whether the account may set reminders at all. False on the free plan.</summary>
    public bool Reminders { get; init; }

    /// <summary>How many time-based reminders the plan allows.</summary>
    public int MaxTimeReminders { get; init; }

    /// <summary>
    /// The largest file the plan will take, in megabytes. Zero when the server hasn't said.
    /// </summary>
    /// <remarks>
    /// Not knowing is not the same as no limit, but it can't be treated the way an unknown reminder
    /// entitlement is either: refusing every upload because the plan hasn't arrived yet would make
    /// attachments unusable before the first sync lands. So an unknown limit lets the upload be
    /// attempted and lets the server be the one to refuse it.
    /// </remarks>
    public int UploadLimitMb { get; init; }

    /// <summary>
    /// Whether a file of this size is worth offering to upload.
    /// </summary>
    /// <param name="bytes">The file's size</param>
    /// <returns>False only when the plan states a limit and the file is over it</returns>
    public bool AllowsUploadOf(long bytes) => UploadLimitMb <= 0 || bytes <= (long)UploadLimitMb * 1024 * 1024;
}

/// <summary>A Todoist project.</summary>
public sealed class Project
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>The description on the project. Markdown, the same as a task's.</summary>
    public string Description { get; init; } = string.Empty;

    public string? ParentId { get; init; }
    public bool IsInboxProject { get; init; }

    /// <summary>Whether anyone else can see it, which is what makes assignment mean anything.</summary>
    public bool IsShared { get; init; }
    public bool IsFavorite { get; init; }
    public bool IsArchived { get; init; }
    public int ChildOrder { get; init; }

    /// <summary>The colour Todoist gives it, by name (see <c>TodoistPalette</c>), or null for none.</summary>
    public string? Color { get; init; }

    /// <summary>The team workspace it belongs to, or null for one of the account's own.</summary>
    /// <remarks>
    /// Todoist orders a workspace's projects apart from the account's own, along with the
    /// workspace's folders, so the two sets aren't put in one order.
    /// </remarks>
    public string? WorkspaceId { get; init; }

    /// <summary>The workspace's folder it's in, or null when it isn't in one.</summary>
    public string? FolderId { get; init; }

    /// <summary>Where a workspace's project goes in the order the team shares.</summary>
    public TeamOrder TeamOrder { get; init; }

    /// <summary>The account's role in it, as Todoist names it, or null when it hasn't said.</summary>
    /// <remarks>What it amounts to is <see cref="ProjectAccess"/>'s to say.</remarks>
    public string? Role { get; init; }

    /// <summary>Whether it's left over from a plan that has ended, and so can only be looked at.</summary>
    public bool IsFrozen { get; init; }

    /// <summary>Whether the account can comment in it. True until Todoist says otherwise.</summary>
    public bool CanComment { get; init; } = true;
}

/// <summary>
/// Where a workspace's project or folder goes in the order everyone in the team sees. The two are
/// placed among each other, by the same measure.
/// </summary>
/// <param name="Key">Its place, compared character by character, or null when Todoist hasn't given it one</param>
/// <param name="Number">Its place as a number, which the key is taking over from</param>
public readonly record struct TeamOrder(string? Key, int Number);

/// <summary>A folder a team workspace keeps some of its projects in. The account's own nest instead.</summary>
public sealed class Folder
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? WorkspaceId { get; init; }

    /// <summary>Where it goes in the account's own order, for a workspace the account has put in one.</summary>
    public int ChildOrder { get; init; }

    /// <summary>Where it goes in the order the team shares.</summary>
    public TeamOrder TeamOrder { get; init; }
}

/// <summary>How the account has a workspace's projects and folders sorted.</summary>
public enum WorkspaceSort
{
    /// <summary>In the order they've been put in.</summary>
    Manual,

    /// <summary>By name.</summary>
    ByName,

    /// <summary>By name, from the end of the alphabet.</summary>
    ByNameReversed,
}

/// <summary>A team workspace the account belongs to.</summary>
public sealed class Workspace
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>What the workspace's own plan allows, or null when Todoist hasn't said.</summary>
    /// <remarks>
    /// Apart from the account's: someone on Pro can belong to a workspace on the free plan, and the
    /// other way round. Only the upload limit is the workspace's to set. Reminders go by the
    /// account's plan even in a workspace's project, so <see cref="PlanLimits.Reminders"/> here
    /// isn't one to check: Todoist takes a Pro account's where the workspace's plan has none.
    /// </remarks>
    public PlanLimits? Limits { get; init; }

    /// <summary>The account's role in it, as Todoist names it, or null when it hasn't said.</summary>
    public string? Role { get; init; }

    /// <summary>How its projects and folders are sorted.</summary>
    public WorkspaceSort Sort { get; init; }

    /// <summary>
    /// Whether the account has put them in an order of its own, which then stands in for the team's.
    /// </summary>
    public bool HasOwnOrder { get; init; }
}

/// <summary>Walks the project tree, which several callers need and none can assume is ordered.</summary>
public static class ProjectTree
{
    /// <summary>
    /// The given projects together with everything filed beneath them, however deep. Repeated until
    /// nothing new appears rather than walked once, because a child can be enumerated before its
    /// parent; the set doubles as the guard that stops a parent cycle looping forever.
    /// </summary>
    public static HashSet<string> WithDescendants(IEnumerable<Project> projects, IEnumerable<string> roots)
    {
        var all = projects.ToList();
        var found = roots.ToHashSet(StringComparer.Ordinal);

        bool grew;
        do
        {
            grew = false;
            foreach (var project in all)
                if (project.ParentId is { } parent && found.Contains(parent) && found.Add(project.Id))
                    grew = true;
        }
        while (grew);

        return found;
    }
}

/// <summary>A section within a project.</summary>
public sealed class Section
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? ProjectId { get; init; }
    public bool IsArchived { get; init; }
    public int SectionOrder { get; init; }
}

/// <summary>
/// A label. Tasks carry labels by <em>name</em>, not by id, so the name is the join key — which is
/// why a rename is the server's to carry across to them, and Termyn takes its word for it on the
/// next sync rather than rewriting the tasks itself.
/// </summary>
public sealed class Label
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsFavorite { get; init; }
    public int ItemOrder { get; init; }

    /// <summary>The colour Todoist gives it, by name (see <c>TodoistPalette</c>), or null for none.</summary>
    public string? Color { get; init; }
}

/// <summary>
/// A saved filter, the account's own or a team's: a stored query string, evaluated locally where the
/// grammar allows.
/// </summary>
public sealed class Filter
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Query { get; init; } = string.Empty;
    public bool IsFavorite { get; init; }
    public int ItemOrder { get; init; }

    /// <summary>
    /// Where a team's filter goes among the workspace's others, compared character by character, or
    /// null when Todoist hasn't said. It's what takes over from <see cref="ItemOrder"/>.
    /// </summary>
    public string? OrderKey { get; init; }

    /// <summary>The workspace it belongs to, or null for one of the account's own.</summary>
    public string? WorkspaceId { get; init; }

    /// <summary>The colour Todoist gives it, by name (see <c>TodoistPalette</c>), or null for none.</summary>
    public string? Color { get; init; }
}

/// <summary>
/// A comment, on either a task or a project. Exactly one of <see cref="ItemId"/> and
/// <see cref="ProjectId"/> says which.
/// </summary>
public sealed class Comment
{
    public required string Id { get; init; }

    /// <summary>The task it's filed under, or null when it belongs to a project.</summary>
    public string? ItemId { get; init; }

    /// <summary>The project it's filed under, or null when it belongs to a task.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Whichever of the two it hangs off, so callers that don't care needn't ask twice.</summary>
    public string OwnerId => ItemId ?? ProjectId ?? string.Empty;

    /// <summary>The comment itself, as the markdown the account stores.</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>
    /// When it was posted, as the server wrote it — an ISO-8601 instant, so it orders correctly as
    /// text and needs parsing only to be displayed. Null on one this client has only just queued.
    /// </summary>
    public string? PostedAt { get; init; }

    /// <summary>Who posted it, or null on one this client has only just queued, which is the account's own.</summary>
    public string? PostedUid { get; init; }

    /// <summary>The file hanging off this comment, or null when there is none.</summary>
    public FileAttachment? Attachment { get; init; }
}

/// <summary>
/// A file hanging off a comment.
/// </summary>
/// <remarks>
/// Metadata only, which is all that ever syncs. The bytes are fetched on request and live in a
/// cache that can be swept at any time, so nothing here is a promise that the file is on this
/// machine — <see cref="FileUrl"/> is where it can always be got again.
/// </remarks>
/// <param name="FileName">What the file is called, as the account stores it</param>
/// <param name="FileSize">Its size in bytes, or zero when the server didn't say</param>
/// <param name="FileType">Its media type, or empty when the server didn't say</param>
/// <param name="FileUrl">Where to fetch it, and the handle a delete names</param>
/// <param name="Pending">Whether the server is still processing the upload</param>
public sealed record FileAttachment(
    string FileName,
    long FileSize,
    string FileType,
    string FileUrl,
    bool Pending)
{
    /// <summary>Whether there's anywhere to fetch this from. A pending upload has no url yet.</summary>
    public bool CanFetch => FileUrl.Length > 0;
}
