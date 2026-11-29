using Termyn.Core.Sync;
using Termyn.Core.Update;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// What signing out and switching account have in common, and the update check's alert: the parts
/// of the app's own commands that can be tried without the app.
/// </summary>
internal static class AccountChange
{
    /// <summary>
    /// Stops everything that could sync on the account while it's let go of: the window's timers,
    /// the sync loop, any sync still on its way back, and a file the comments were moving.
    /// </summary>
    /// <remarks>
    /// The loop's own wait says nothing about the first sync, which the window started, and what
    /// comes after this wipes the cache that sync writes to. So it's waited for as well, though not
    /// for ever. So is a file: an upload coming back after the account had gone would post its
    /// comment on whatever the engine held by then.
    /// </remarks>
    /// <param name="window">The account's window</param>
    /// <param name="engine">The account's engine, which stops telling the loop of writes</param>
    /// <param name="scheduler">The sync loop</param>
    /// <param name="presenter">The account's presenter, whose syncs are waited for</param>
    /// <param name="wait">How long to give a sync still running</param>
    /// <returns>False when one was still running at the end of it, and nothing should be wiped</returns>
    public static bool Stop(MainWindowController window, SyncEngine engine, SyncScheduler scheduler, MainPresenter presenter, TimeSpan wait)
    {
        window.Stop();
        engine.Queued -= scheduler.NotifyWrite;
        scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var transfers = window.WaitForTransfers(wait);
        return WaitForSyncs(presenter, wait) && transfers;
    }

    /// <summary>
    /// Waits for the presenter's syncs to finish, keeping the main run loop turning meanwhile.
    /// </summary>
    /// <remarks>
    /// The window's first sync was started on the main thread, so what's left of it comes back to
    /// the main thread to run. Blocked outright, the wait could only ever time out.
    /// </remarks>
    /// <param name="presenter">The presenter whose syncs to wait for</param>
    /// <param name="timeout">How long to wait at most</param>
    /// <returns>False when one was still running at the end of it</returns>
    public static bool WaitForSyncs(MainPresenter presenter, TimeSpan timeout)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();

        while (!presenter.WaitForSyncs(TimeSpan.FromMilliseconds(50)))
        {
            if (waited.Elapsed >= timeout)
                return false;

            NSRunLoop.Current.RunUntil(NSDate.FromTimeIntervalSinceNow(0.05));
        }

        return true;
    }

    /// <summary>
    /// What the update check says: the answer, and when there's a newer release, a button to open
    /// its page and one to leave it.
    /// </summary>
    /// <param name="advice">What the check found, from <see cref="UpdateResult.Advise"/></param>
    /// <returns>The alert, its first button the one that opens the page when there is one</returns>
    public static NSAlert UpdateAlert(UpdateAdvice advice)
    {
        var alert = new NSAlert { MessageText = advice.Message };

        if (advice.OpenUrl is not null)
        {
            alert.AddButton(Strings.UpdatesOpen);
            alert.AddButton(Strings.UpdatesLater);
        }

        return alert;
    }
}
