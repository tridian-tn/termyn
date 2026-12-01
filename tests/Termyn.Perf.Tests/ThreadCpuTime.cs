using System.Runtime.InteropServices;

namespace Termyn.Perf.Tests;

/// <summary>
/// How much processor time the calling thread has had, as opposed to how long it's been.
/// </summary>
/// <remarks>
/// For work that's all computation on one thread, where the clock measures the machine as much as
/// the code: with the whole suite running alongside, every core is busy for seconds at a time and
/// a thread waiting for one isn't doing any work. The time it actually runs for hardly moves.
///
/// Not for anything that waits on a disk or another thread, since none of that time is counted.
///
/// Windows counts it in scheduler ticks, about 16 ms apiece, which is plenty against a ceiling of
/// hundreds. macOS and Linux count it far finer.
/// </remarks>
internal static class ThreadCpuTime
{
    /// <summary>The calling thread's processor time so far, user and kernel together.</summary>
    /// <returns>The time it's had</returns>
    public static TimeSpan Now()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user))
                throw new InvalidOperationException($"GetThreadTimes failed with {Marshal.GetLastPInvokeError()}");

            // In hundreds of nanoseconds, which is what a tick is.
            return TimeSpan.FromTicks(kernel + user);
        }

        // The clock's number differs between the two: 16 on macOS, 3 on Linux.
        var clock = OperatingSystem.IsMacOS() ? 16 : 3;
        if (clock_gettime(clock, out var time) != 0)
            throw new InvalidOperationException($"clock_gettime failed with {Marshal.GetLastPInvokeError()}");

        return TimeSpan.FromTicks((time.Seconds * TimeSpan.TicksPerSecond) + (time.Nanoseconds / 100));
    }

    /// <summary>A time as the C library hands one back, on a 64-bit platform.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    [DllImport("libc", SetLastError = true)]
    private static extern int clock_gettime(int clock, out TimeSpec time);
}
