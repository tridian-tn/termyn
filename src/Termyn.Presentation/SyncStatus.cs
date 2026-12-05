using System.Globalization;

namespace Termyn.Presentation;

/// <summary>Where the sync loop stands, as the status bar reports it.</summary>
public enum SyncState
{
    /// <summary>Nothing has reconciled yet this session; the rows on screen came off the cache.</summary>
    Never,

    Syncing,
    Synced,

    /// <summary>Todoist was unreachable. The cached view stays, and writes queue.</summary>
    Offline,

    /// <summary>
    /// Todoist answered with a 403 that isn't about the token. As offline otherwise: the cached view
    /// stays and writes queue, but it's no use telling the user the network's down.
    /// </summary>
    Refused,

    /// <summary>Rate-limited: waiting out the window the server asked for.</summary>
    Paused,

    /// <summary>The token was rejected. Nothing will sync until it is replaced.</summary>
    ReconnectNeeded,

    /// <summary>
    /// The token's stored but can't be read just now, so the last sync couldn't go. The account is
    /// still signed in, writes queue, and the loop keeps trying until it can read it.
    /// </summary>
    WaitingForToken,
}

/// <summary>
/// The sync half of the status bar. Held as data rather than a string so the view can style it —
/// offline and reconnect deserve more than the same grey as everything else.
/// </summary>
/// <param name="Since">How long ago the last successful sync was, when there has been one.</param>
/// <param name="RetryIn">How long until a paused loop tries again.</param>
public sealed record SyncStatus(
    SyncState State,
    TimeSpan? Since = null,
    TimeSpan? RetryIn = null,
    int Pending = 0,
    int Failed = 0)
{
    /// <summary>The one-line form, already ordered: state first, then what is outstanding.</summary>
    public string Describe()
    {
        var parts = new List<string>(3) { StateText() };

        if (Pending > 0)
            parts.Add(Plurals.Format(Strings.ResourceManager, nameof(Strings.SyncPending_Other), Pending));
        if (Failed > 0)
            parts.Add(Plurals.Format(Strings.ResourceManager, nameof(Strings.SyncFailed_Other), Failed));

        return string.Join(" · ", parts);
    }

    private string StateText() => State switch
    {
        SyncState.Syncing => Strings.SyncStatusSyncing,
        SyncState.Offline => Strings.SyncStatusOffline,
        SyncState.Refused => Strings.SyncStatusRefused,
        SyncState.Paused => RetryIn is { } wait
            ? string.Format(CultureInfo.CurrentCulture, Strings.SyncStatusPausedRetry, Seconds(wait))
            : Strings.SyncStatusPaused,
        SyncState.ReconnectNeeded => Strings.SyncStatusReconnectNeeded,
        SyncState.WaitingForToken => Strings.SyncStatusWaitingForToken,
        SyncState.Synced => Since is { } ago
            ? string.Format(CultureInfo.CurrentCulture, Strings.SyncStatusSyncedAgo, Ago(ago))
            : Strings.SyncStatusSynced,
        _ => Strings.SyncStatusNever,
    };

    /// <summary>Rounded up, so a wait of under a second still reads as a second rather than none.</summary>
    private static int Seconds(TimeSpan wait) => Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));

    /// <summary>
    /// A duration in the coarsest unit that still says something. The status bar is glanced at, not
    /// read, so "3m ago" is more use than a count of seconds that changes every time you look.
    /// </summary>
    public static string Ago(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;

        return elapsed.TotalSeconds switch
        {
            < 5 => Strings.SyncAgoJustNow,
            < 60 => string.Format(CultureInfo.CurrentCulture, Strings.SyncAgoSeconds, (int)elapsed.TotalSeconds),
            < 3600 => string.Format(CultureInfo.CurrentCulture, Strings.SyncAgoMinutes, (int)elapsed.TotalMinutes),
            < 86400 => string.Format(CultureInfo.CurrentCulture, Strings.SyncAgoHours, (int)elapsed.TotalHours),
            _ => string.Format(CultureInfo.CurrentCulture, Strings.SyncAgoDays, (int)elapsed.TotalDays),
        };
    }
}

/// <summary>What came of showing or hiding completed tasks.</summary>
public enum CompletedToggle
{
    /// <summary>Shown or hidden, or a fetch on its way called off.</summary>
    Done,

    /// <summary>Todoist couldn't be reached, so there's nothing to show.</summary>
    Offline,

    /// <summary>Todoist asked to wait, which isn't being offline: the network is fine.</summary>
    RateLimited,

    /// <summary>
    /// Todoist answered with a 403 that isn't about the token. Not a lost connection either: the
    /// status line says Todoist refused.
    /// </summary>
    Refused,
}
