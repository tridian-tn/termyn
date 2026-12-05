using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Termyn.Core.Logging;
using Termyn.Core.Platform;

namespace Termyn.Platform.Mac;

/// <summary>
/// Marks a download as quarantined: the <c>com.apple.quarantine</c> extended attribute a browser
/// writes on what it saves.
/// </summary>
/// <remarks>
/// What Gatekeeper reads before an application, an installer or a script from the internet first
/// runs, and what has Preview and the other apps that honour it treat a document as downloaded. The
/// attribute goes with the file when it's copied within APFS, so the mark goes wherever the user
/// takes it.
/// <para>
/// Written as LaunchServices writes it: flags, the time in hex, the agent's name and a fresh UUID.
/// The flags are the ones a browser's download carries (0x0001, quarantine from a download, with
/// 0x0080, which has the system show where the file came from). Where it came from isn't written:
/// that goes in the quarantine database, which only LaunchServices writes, and the attribute alone
/// is what has Gatekeeper ask.
/// </para>
/// </remarks>
public sealed class QuarantineMarker : IDownloadMarker
{
    /// <summary>The attribute's name, as the system reads it.</summary>
    internal const string Attribute = "com.apple.quarantine";

    private const string Agent = "Termyn";

    private readonly ILog? _log;

    /// <param name="log">Told when a file couldn't be marked; null to say nothing</param>
    public QuarantineMarker(ILog? log = null) => _log = log;

    /// <inheritdoc />
    public void Mark(string path, string? sourceUrl)
    {
        var value = Encoding.UTF8.GetBytes(Contents(DateTimeOffset.UtcNow, Guid.NewGuid()));

        if (setxattr(path, Attribute, value, (nuint)value.Length, 0, 0) != 0)
        {
            // A volume that has nowhere to put it: FAT32 and exFAT drives, some network shares. The
            // file is there all the same, which is what was asked for.
            _log?.Info($"A download couldn't be marked as coming from the internet: error {Marshal.GetLastPInvokeError()}.");
        }
    }

    /// <summary>What goes in the attribute.</summary>
    /// <param name="at">When the file arrived</param>
    /// <param name="id">The event's own id</param>
    internal static string Contents(DateTimeOffset at, Guid id)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"0081;{at.ToUnixTimeSeconds():x8};{Agent};{id.ToString("D").ToUpperInvariant()}");

    [DllImport("libc", SetLastError = true)]
    private static extern int setxattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        uint position,
        int options);
}
