using Termyn.Core.Settings;
using Termyn.Core.Sync;
using Termyn.Core.Update;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// The app-level pieces: the History window, the Settings window's Sync pane, and the menu items
/// that reach them, Sign Out and the update check.
/// </summary>
public class SettingsAndHistoryTests
{
    // ---- History -------------------------------------------------------------------------------

    [AppKitFact]
    public void History_lists_what_was_done_newest_first_and_follows_along()
    {
        var presenter = FakeAccount.Presenter();
        presenter.Complete("a");
        using var history = new HistoryController(presenter.History);

        Assert.Single(history.Lines);
        Assert.EndsWith("Completed “Ship it”", history.Lines[0]);

        presenter.Delete("b");
        Spin();

        Assert.Equal(2, history.Lines.Count);
        Assert.EndsWith("Deleted “Review it”", history.Lines[0]);
    }

    [AppKitFact]
    public void A_burst_of_changes_is_read_in_once()
    {
        // Each refill reads the history file. A run of quick changes is one read once the run loop
        // comes round, not one for each.
        var presenter = FakeAccount.Presenter();
        using var history = new HistoryController(presenter.History);
        var before = history.Fills;

        presenter.Complete("a");
        presenter.Delete("b");
        presenter.Rename("a", "Ship it now");
        Spin();

        Assert.Equal(before + 1, history.Fills);
        Assert.Equal(3, history.Lines.Count);
    }

    [AppKitFact]
    public void Clearing_history_empties_the_list()
    {
        var presenter = FakeAccount.Presenter();
        presenter.Complete("a");
        using var history = new HistoryController(presenter.History);

        presenter.History.Clear();
        Spin();

        Assert.Empty(history.Lines);
    }

    [AppKitFact]
    public void Clear_History_reads_the_list_in_once()
    {
        var presenter = FakeAccount.Presenter();
        presenter.Complete("a");
        using var history = new HistoryController(presenter.History);
        var before = history.Fills;

        history.ClearHistory();
        Spin();

        Assert.Equal(before + 1, history.Fills);
        Assert.Empty(history.Lines);
    }

    [AppKitFact]
    public void A_refill_queued_as_the_window_goes_does_nothing_once_it_has_gone()
    {
        // Queued by a change just before sign-out lets go of the window, and run after.
        var presenter = FakeAccount.Presenter();
        var history = new HistoryController(presenter.History);
        var before = history.Fills;

        presenter.Complete("a");
        history.Dispose();
        Spin();

        Assert.Equal(before, history.Fills);
    }

    [AppKitFact]
    public void Today_is_the_time_alone_and_another_day_has_its_date_too()
    {
        var at = new DateTimeOffset(2026, 7, 31, 9, 30, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 7, 31)));
        var entry = new HistoryEntry(at, "Completed “Ship it”");

        var today = HistoryController.Line(entry, new DateOnly(2026, 7, 31));
        var later = HistoryController.Line(entry, new DateOnly(2026, 8, 4));

        Assert.EndsWith("Completed “Ship it”", today);
        Assert.True(later.Length > today.Length, $"\"{later}\" should name the day as well as \"{today}\" does the time");
        Assert.DoesNotContain("2026", today);
    }

    // ---- Settings ------------------------------------------------------------------------------

    [AppKitFact]
    public void A_change_is_saved_as_it_is_made()
    {
        var (settings, saved) = Settings(new AppSettings());
        _ = settings.Sync.View;

        settings.Sync.ChooseMode(SyncMode.Manual);
        settings.Sync.ChooseInterval(120);

        Assert.Equal(SyncMode.Manual, saved[0].SyncMode);
        Assert.Equal(120, saved[^1].SyncIntervalSeconds);
        Assert.Equal(SyncMode.Manual, saved[^1].SyncMode);
        Assert.Equal("Changes here take effect the next time Termyn starts.", settings.Sync.Note);
    }

    [AppKitFact]
    public void An_interval_typed_is_kept_when_the_typing_ends_without_Return()
    {
        // Clicking away, or closing the window, after typing 60: Return isn't the only way out.
        var (settings, saved) = Settings(new AppSettings());
        var window = settings.Window;
        var field = settings.Sync.IntervalField;

        Assert.True(window.MakeFirstResponder(field));
        var editor = Assert.IsAssignableFrom<NSTextView>(field.CurrentEditor);
        editor.SelectAll(editor);
        editor.InsertText(new NSString("60"), new NSRange(NSRange.NotFound, 0));

        window.MakeFirstResponder(null);

        Assert.Equal(60, saved[^1].SyncIntervalSeconds);
    }

    [AppKitFact]
    public void An_interval_is_held_within_what_Todoist_takes()
    {
        var (settings, saved) = Settings(new AppSettings());
        _ = settings.Sync.View;

        settings.Sync.ChooseInterval(2);
        settings.Sync.ChooseInterval(10_000);

        Assert.Equal(AppSettings.MinSyncIntervalSeconds, saved[0].SyncIntervalSeconds);
        Assert.Equal(AppSettings.MaxSyncIntervalSeconds, saved[1].SyncIntervalSeconds);
    }

    [AppKitFact]
    public void A_change_that_couldnt_be_saved_says_so_and_isnt_kept()
    {
        var current = new AppSettings();
        using var settings = new SettingsController(() => current, _ => false);
        _ = settings.Sync.View;

        settings.Sync.ChooseMode(SyncMode.Manual);

        Assert.Equal(SyncMode.Automatic, current.SyncMode);
        Assert.Contains("couldn't be saved", settings.Sync.Note);
    }

    // ---- The menus -----------------------------------------------------------------------------

    [AppKitFact]
    public void Settings_check_for_updates_and_sign_out_are_in_the_app_menu_and_history_in_window()
    {
        var bar = MainMenu.Build();
        var app = bar.Items[0].Submenu!;
        var window = bar.Items.Single(i => i.Submenu?.Title == "Window").Submenu!;

        var settings = app.Items.Single(i => i.Action?.Name == MainMenu.ShowSettings);
        Assert.Equal(",", settings.KeyEquivalent);
        Assert.Contains(app.Items, i => i.Action?.Name == MainMenu.CheckForUpdates);
        Assert.Contains(app.Items, i => i.Action?.Name == MainMenu.SignOut);

        var history = window.Items.Single(i => i.Action?.Name == MainMenu.ShowHistory);
        Assert.Equal("y", history.KeyEquivalent);
    }

    // ---- Signing out ---------------------------------------------------------------------------

    [AppKitFact]
    public void The_sign_out_question_is_the_alerts_heading_and_the_rest_goes_under_it()
    {
        var presenter = FakeAccount.Presenter();
        presenter.Rename("a", "Ship it today");

        var (title, detail) = AppDelegate.SplitQuestion(presenter.SignOutQuestion());

        Assert.Equal("Sign out of Todoist?", title);
        Assert.StartsWith("Termyn will forget your token", detail);
        Assert.Contains("reached Todoist yet", detail);
    }

    [AppKitFact]
    public void A_question_with_no_second_part_is_all_heading()
        => Assert.Equal(("Just this?", string.Empty), AppDelegate.SplitQuestion("Just this?"));

    [AppKitFact]
    public void Signing_out_stops_syncing_and_forgets_the_account()
    {
        var (presenter, engine, secrets) = FakeAccount.Session();
        var scheduler = new SyncScheduler(_ => Task.CompletedTask);
        using var window = new MainWindowController(presenter, scheduler, new AuthPresenter(new FakeApi(), secrets), new RecordingLog(), _ => { });

        Assert.True(AccountChange.Stop(window, engine, scheduler, presenter, TimeSpan.FromSeconds(5)));
        presenter.SignOut();

        Assert.Null(secrets.Stored);
        Assert.DoesNotContain(presenter.Sidebar, n => n.Kind == SidebarKind.Project);
    }

    // ---- Checking for updates ------------------------------------------------------------------

    [AppKitFact]
    public void A_newer_release_is_offered_with_its_page_first_and_a_way_to_leave_it()
    {
        var advice = new UpdateResult(new Version(9, 0, 0), "https://github.com/tridian-tn/termyn/releases/tag/v9.0.0").Advise(new Version(0, 11, 0));

        var alert = AccountChange.UpdateAlert(advice);

        Assert.Equal(advice.Message, alert.MessageText);
        Assert.Equal(["Open Release Page", "Not Now"], alert.Buttons.Select(b => b.Title));
    }

    [AppKitFact]
    public void Being_up_to_date_or_not_knowing_is_said_with_nothing_to_open()
    {
        var latest = AccountChange.UpdateAlert(new UpdateResult(new Version(0, 11, 0), null).Advise(new Version(0, 11, 0)));
        var unknown = AccountChange.UpdateAlert(UpdateResult.Unknown.Advise(new Version(0, 11, 0)));

        // AppKit's own OK alone, with nothing to open.
        Assert.DoesNotContain(latest.Buttons, b => b.Title == "Open Release Page");
        Assert.Contains("is the latest", latest.MessageText);
        Assert.DoesNotContain(unknown.Buttons, b => b.Title == "Open Release Page");
        Assert.Contains("Couldn't reach", unknown.MessageText);
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static (SettingsController Settings, List<AppSettings> Saved) Settings(AppSettings start)
    {
        var current = start;
        var saved = new List<AppSettings>();
        var controller = new SettingsController(() => current, changed =>
        {
            saved.Add(changed);
            current = changed;
            return true;
        });
        return (controller, saved);
    }

    /// <summary>Lets the run loop go round, for what's put on the main thread to come back to it.</summary>
    private static void Spin() => NSRunLoop.Current.RunUntil(NSDate.FromTimeIntervalSinceNow(0.1));
}
