using System.Diagnostics;
using Termyn.Core.Platform;

namespace Termyn.App.Windows;

/// <summary>
/// Records the timings the performance budget is held to: how long a start took to become
/// interactive and where that went, how long the quick-add box takes to come up, and how long the
/// outline takes over each step of a scroll.
/// </summary>
/// <remarks>
/// Off unless <c>TERMYN_PERF_TRACE</c> is set, and local to the machine either way: lines in the
/// log directory, not telemetry. A start is measured from process creation rather than from the
/// first line of Main, so it counts the runtime coming up as well as Termyn's own work.
/// </remarks>
internal static class PerfTrace
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("TERMYN_PERF_TRACE") is { Length: > 0 };

    /// <summary>The stages passed so far, each with how far into the start it ended.</summary>
    private static readonly List<(string Stage, double Ms, long Jitted, double JitMs)> Stages = [];

    /// <summary>How long each kind of thing has taken, in milliseconds, by its name.</summary>
    private static readonly Dictionary<string, List<double>> Handled = [];

    private static readonly Lock Gate = new();

    private static DateTime? _started;

    private static bool _reported;

    /// <summary>
    /// Notes that a stage of the start has ended, so the line written at the end says where the
    /// time went as well as how much of it there was.
    /// </summary>
    /// <remarks>Safe from any thread, since the cache is loaded on one of its own.</remarks>
    /// <param name="stage">A short name for what's just finished</param>
    public static void Mark(string stage)
    {
        if (!Enabled) return;

        lock (Gate)
        {
            if (_reported) return;

            // With what's been compiled so far, which says whether a stage is slow for its own work
            // or for the code it runs for the first time.
            Stages.Add((stage, SinceStart(), System.Runtime.JitInfo.GetCompiledMethodCount(), System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds));
        }
    }

    /// <summary>Notes that the window is painted and accepting input. Only the first call counts.</summary>
    /// <param name="paths">Where the log directory is</param>
    /// <param name="tasks">How many rows the outline opened with</param>
    public static void Interactive(IAppPaths paths, int tasks)
    {
        if (!Enabled) return;

        lock (Gate)
        {
            if (_reported) return;
            _reported = true;
        }

        try
        {
            var elapsed = SinceStart();
            var line = string.Join('\t',
                DateTime.Now.ToString("O"),
                $"{elapsed:N0}ms",
                $"{tasks} tasks",
                $"{Environment.WorkingSet / (1024 * 1024)}MB working set",
                string.Join(' ', Stages.Select(s => $"{s.Stage}={s.Ms:N0}/{s.Jitted}/{s.JitMs:N0}")));

            File.AppendAllText(Path.Combine(paths.LogDirectory, "startup.log"), line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A diagnostic that can't be written isn't worth failing a start over.
        }
    }

    /// <summary>
    /// Notes how long the quick-add box took to come up, from being asked for to the app going idle
    /// with it painted. One line a time, in its own file beside the start's.
    /// </summary>
    /// <remarks>
    /// Idle rather than the box's own paint: Windows only paints once nothing else is waiting, and
    /// the box's text field paints after the box does, so it's idle that says it's all on screen.
    /// </remarks>
    /// <param name="paths">Where the log directory is</param>
    /// <param name="asked">When it was asked for, as a <see cref="Stopwatch"/> timestamp</param>
    public static void QuickAdd(IAppPaths paths, long asked)
    {
        if (!Enabled) return;

        void Idle(object? sender, EventArgs e)
        {
            Application.Idle -= Idle;
            var ms = Stopwatch.GetElapsedTime(asked).TotalMilliseconds;

            try
            {
                File.AppendAllText(Path.Combine(paths.LogDirectory, "quickadd.log"), $"{DateTime.Now:O}\t{ms:N1}ms{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A diagnostic that can't be written isn't worth failing a capture over.
            }
        }

        Application.Idle += Idle;
    }

    /// <summary>A timestamp to time something from, or nothing when the trace is off.</summary>
    /// <returns>A <see cref="Stopwatch"/> timestamp, or zero when there's nothing to record</returns>
    public static long Now() => Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Notes how long something took, to be summed up by <see cref="WriteTimes"/>.</summary>
    /// <param name="what">What it was, such as "outline paint"</param>
    /// <param name="started">When it started, from <see cref="Now"/></param>
    public static void Took(string what, long started)
    {
        if (started == 0) return;

        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        lock (Gate)
        {
            if (!Handled.TryGetValue(what, out var times)) Handled[what] = times = [];
            times.Add(ms);
        }
    }

    /// <summary>
    /// Writes how long each kind of thing took over the session — how many, the median, the 95th
    /// percentile and the slowest — for a window closing.
    /// </summary>
    /// <param name="paths">Where the log directory is</param>
    public static void WriteTimes(IAppPaths paths)
    {
        if (!Enabled) return;

        List<string> lines;
        lock (Gate)
        {
            lines = Handled.Select(h =>
            {
                var sorted = h.Value.Order().ToList();
                double At(double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
                return $"{DateTime.Now:O}\t{h.Key}\t{sorted.Count} times\tmedian {At(0.5):N1}ms\tp95 {At(0.95):N1}ms\tmax {sorted[^1]:N1}ms\ttotal {sorted.Sum():N0}ms";
            }).ToList();
            Handled.Clear();
        }

        try
        {
            File.AppendAllLines(Path.Combine(paths.LogDirectory, "times.log"), lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A diagnostic that can't be written isn't worth failing a close over.
        }
    }

    /// <returns>How long it's been since the process was created, in milliseconds</returns>
    private static double SinceStart()
    {
        lock (Gate)
        {
            _started ??= Process.GetCurrentProcess().StartTime;
            return (DateTime.Now - _started.Value).TotalMilliseconds;
        }
    }
}
