using Termyn.Core.Api;
using Termyn.Core.Sync;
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

    [WinFormsTheory]
    [InlineData(@"C:\Profiles\Measure", @"c:\profiles\measure\")]
    [InlineData(@"C:\Profiles\Measure", @"C:\Profiles\.\Measure")]
    public void A_profile_folder_written_two_ways_is_one_lock(string one, string other)
        => Assert.Equal(Profile.ScopeFor(one), Profile.ScopeFor(other));

    [WinFormsFact]
    public void Two_profile_folders_are_two_locks()
        => Assert.NotEqual(Profile.ScopeFor(@"C:\Profiles\Measure"), Profile.ScopeFor(@"C:\Profiles\Measure2"));
}
