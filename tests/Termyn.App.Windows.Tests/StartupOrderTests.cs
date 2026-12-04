using Termyn.Core.Api;
using Termyn.Core.Sync;
using Termyn.Platform.Windows;
using Termyn.TestSupport;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// What a start does before the window's first paint and what it leaves until after, and the
/// profile folder a copy measured beside the everyday one runs over.
/// </summary>
public class StartupOrderTests
{
    [WinFormsFact]
    public void The_first_sync_waits_for_the_window_to_be_painted()
    {
        // Setting up the request runs on the UI thread up to its first wait, so before the paint
        // it was time on the way to the window coming up, for a reply that can't be shown sooner.
        var syncs = 0;
        var api = new FakeApi
        {
            Next = _ =>
            {
                syncs++;
                return new SyncResponse { SyncToken = "s1" };
            },
        };

        var settings = Path.Combine(Path.GetTempPath(), $"termyn-startup-order-{Guid.NewGuid():N}.json");
        try
        {
            using var window = TestWindow.Start(settings, new InMemorySnapshotStore(), api, out _);
            var whenShown = -1;
            window.Shown += (_, _) => whenShown = syncs;

            TestWindow.ShowOffScreen(window);
            for (var waited = 0; syncs == 0 && waited < 200; waited++)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }

            Assert.Equal(0, whenShown);
            Assert.Equal(1, syncs);
        }
        finally
        {
            File.Delete(settings);
        }
    }

    [WinFormsFact]
    public void The_window_has_painted_by_the_time_the_first_sync_goes_out()
    {
        // Shown comes before the first paint, not after it, and Windows paints only once nothing's
        // waiting, so work posted from Shown runs first. On screen, since a window off it never
        // paints, and see-through, so nothing shows up on the screen while the tests run.
        bool? paintedFirst = null;
        var painted = false;
        var api = new FakeApi
        {
            Next = _ =>
            {
                paintedFirst ??= Volatile.Read(ref painted);
                return new SyncResponse { SyncToken = "s1" };
            },
        };

        var settings = Path.Combine(Path.GetTempPath(), $"termyn-startup-order-{Guid.NewGuid():N}.json");
        try
        {
            using var window = TestWindow.Start(settings, new InMemorySnapshotStore(), api, out _);
            window.Paint += (_, _) => Volatile.Write(ref painted, true);
            window.StartPosition = FormStartPosition.Manual;
            window.Location = Point.Empty;
            window.ShowInTaskbar = false;
            window.Opacity = 0;
            window.Show();

            for (var waited = 0; paintedFirst is null && waited < 200; waited++)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }

            Assert.True(paintedFirst);
        }
        finally
        {
            File.Delete(settings);
        }
    }

    [WinFormsTheory]
    [InlineData(@"C:\Profiles\Measure", @"c:\profiles\measure\")]
    [InlineData(@"C:\Profiles\Measure", @"C:\Profiles\.\Measure")]
    public void A_profile_folder_written_two_ways_is_one_lock(string one, string other)
        => Assert.Equal(WindowsSingleInstance.ProfileScope(one), WindowsSingleInstance.ProfileScope(other));

    [WinFormsFact]
    public void Two_profile_folders_are_two_locks()
        => Assert.NotEqual(WindowsSingleInstance.ProfileScope(@"C:\Profiles\Measure"), WindowsSingleInstance.ProfileScope(@"C:\Profiles\Measure2"));

    [WinFormsFact]
    public void A_profile_s_lock_is_the_account_s_not_its_name_s()
    {
        // A local and a domain account can share a name, and they'd share a lock by it.
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();

        Assert.StartsWith(identity.User!.Value + "|", WindowsSingleInstance.ProfileScope(@"C:\Profiles\Measure"), StringComparison.Ordinal);
    }
}
