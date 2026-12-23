namespace Termyn.Core.Sync;

/// <summary>
/// Raised instead of making a change the account isn't allowed to: its role in a workspace's project
/// doesn't stretch to it, or the project is frozen. Nothing has been changed.
/// </summary>
/// <param name="message">Why, in words to show as they are</param>
public sealed class NotPermittedException(string message) : Exception(message);
