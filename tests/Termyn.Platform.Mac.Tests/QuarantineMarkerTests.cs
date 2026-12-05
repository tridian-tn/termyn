using System.Runtime.InteropServices;
using System.Text;

namespace Termyn.Platform.Mac.Tests;

/// <summary>
/// That a downloaded attachment carries the quarantine mark Gatekeeper reads, written as the system
/// writes it, and that a file that can't carry it is left alone.
/// </summary>
public sealed class QuarantineMarkerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "termyn-quarantine-tests", Guid.NewGuid().ToString("N"));

    public QuarantineMarkerTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_download_is_marked_as_quarantined_by_Termyn()
    {
        var path = Path.Combine(_folder, "invoice.pdf");
        File.WriteAllText(path, "%PDF");

        new QuarantineMarker().Mark(path, "https://files.todoist.test/invoice.pdf");

        var parts = Read(path)!.Split(';');
        Assert.Equal(4, parts.Length);
        Assert.Equal("0081", parts[0]);
        Assert.InRange(Convert.ToInt64(parts[1], 16), DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());
        Assert.Equal("Termyn", parts[2]);
        Assert.True(Guid.TryParse(parts[3], out _));
    }

    [Fact]
    public void The_time_is_hex_and_the_id_is_upper_case_as_LaunchServices_writes_them()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(0x5f5e1000);
        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

        Assert.Equal("0081;5f5e1000;Termyn;0F8FAD5B-D9CB-469F-A165-70867728950E", QuarantineMarker.Contents(at, id));
    }

    [Fact]
    public void A_file_that_isnt_there_is_left_without_throwing()
    {
        // Marking is a courtesy on a download that has already landed, so it never throws.
        var log = new Lines();

        new QuarantineMarker(log).Mark(Path.Combine(_folder, "gone.pdf"), null);

        Assert.Single(log);
    }

    /// <summary>A log that keeps what it's told.</summary>
    private sealed class Lines : List<string>, Termyn.Core.Logging.ILog
    {
        public void Info(string message) => Add(message);

        public void Warn(string message, Exception? error = null) => Add(message);

        public void Error(string message, Exception? error = null) => Add(message);
    }

    /// <summary>The attribute as the system holds it, or null when there's none.</summary>
    private static string? Read(string path)
    {
        var buffer = new byte[256];
        var length = getxattr(path, QuarantineMarker.Attribute, buffer, (nuint)buffer.Length, 0, 0);
        return length < 0 ? null : Encoding.UTF8.GetString(buffer, 0, (int)length);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern nint getxattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        uint position,
        int options);
}
