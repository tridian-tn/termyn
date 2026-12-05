using Termyn.Platform.Windows;

namespace Termyn.App.Windows;

/// <summary>
/// A folder of its own for everything Termyn keeps, named by <c>TERMYN_PROFILE</c>, so a copy can
/// run beside the one in everyday use without touching its account.
/// </summary>
/// <remarks>
/// For measuring a start against a seeded cache, which <c>docs/performance.md</c> describes. Off
/// unless the variable's set. A copy over a profile keeps its settings, cache, token, logs and
/// downloads in the folder, holds a single-instance lock of its own, and leaves launch at login to
/// the everyday copy. The global hotkey is the machine's, though, so it's taken while the other
/// copy's running.
/// </remarks>
internal static class Profile
{
    /// <summary>The profile's folder in full, or null when Termyn's running as itself.</summary>
    public static string? Folder { get; } =
        Environment.GetEnvironmentVariable("TERMYN_PROFILE") is { Length: > 0 } folder ? Path.GetFullPath(folder) : null;

    /// <summary>
    /// Who the single-instance lock belongs to: the user, as always, or the profile, so a copy over
    /// one doesn't hand itself to the everyday copy, or a copy over another profile.
    /// </summary>
    /// <returns>The scope for the lock, or null for the usual one</returns>
    public static string? InstanceScope() => Folder is { } folder ? WindowsSingleInstance.ProfileScope(folder) : null;
}
