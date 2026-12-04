using Termyn.Core.Platform;

namespace Termyn.Platform.Windows;

/// <summary>
/// Launch at login for a copy of Termyn running from a profile folder of its own, which leaves the
/// machine's entry alone.
/// </summary>
/// <remarks>
/// There's one <c>Run</c> entry for the user, and it belongs to the copy in everyday use. A copy
/// started over a profile reconciles its own settings with the entry on every start, and that would
/// otherwise delete the entry, or point it at the profile copy's binary.
/// </remarks>
public sealed class DetachedAutoStart : IAutoStartService
{
    /// <inheritdoc />
    public bool IsEnabled => false;

    /// <inheritdoc />
    /// <returns>True for turning it off, which it already is, and false for turning it on</returns>
    public bool SetEnabled(bool enabled) => !enabled;
}
