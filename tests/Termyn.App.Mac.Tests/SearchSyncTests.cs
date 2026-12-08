using CoreGraphics;
using Termyn.Core.Api;
using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;
using Termyn.TestSupport;

namespace Termyn.App.Mac.Tests;

/// <summary>
/// The toolbar's search field and the presenter's search kept in step: the pause the typing gets,
/// a search still waiting when a view is opened, and the field catching up after one.
/// </summary>
public class SearchSyncTests
{
    // ---- Typing --------------------------------------------------------------------------------

    [AppKitFact]
    public void What_is_typed_waits_for_the_typing_to_pause()
    {
        var (search, presenter) = Search();

        Type(search, "ship");

        Assert.True(search.Pending);
        Assert.Equal(string.Empty, presenter.SearchQuery);

        Until(() => !search.Pending);

        Assert.False(search.Pending);
        Assert.Equal("ship", presenter.SearchQuery);
    }

    [AppKitFact]
    public void Typing_in_the_field_itself_starts_a_search()
    {
        // Through the field editor, as keys do, rather than by telling the class: the field has
        // to be listened to for its edits, which its action alone doesn't carry.
        var (search, presenter) = Search();
        using var window = InWindow(search);
        var editor = Assert.IsAssignableFrom<NSTextView>(search.Field.CurrentEditor);

        editor.InsertText(new NSString("ship"), new NSRange(NSRange.NotFound, 0));

        Assert.True(search.Pending);
        Until(() => !search.Pending);
        Assert.Equal("ship", presenter.SearchQuery);
    }

    [AppKitFact]
    public void Emptying_the_field_stops_the_search_at_once()
    {
        var (search, presenter) = Search();
        Type(search, "ship");
        search.Flush();

        Type(search, string.Empty);

        Assert.False(search.Pending);
        Assert.Equal(string.Empty, presenter.SearchQuery);
    }

    // ---- Opening a view ------------------------------------------------------------------------

    [AppKitFact]
    public void A_search_still_waiting_is_dropped_with_the_view_it_was_over()
    {
        // Sent late, it would land on the view just opened and put search results over it.
        var (search, presenter) = Search();
        Type(search, "ship");

        search.Flush();
        presenter.Select(ViewSelection.Of(SmartView.Today));
        Wait();

        Assert.Equal(string.Empty, presenter.SearchQuery);
        Assert.Equal(ViewSelection.Of(SmartView.Today).Key, presenter.SelectedKey);
    }

    [AppKitFact]
    public void The_field_empties_when_a_view_opens_even_with_the_cursor_in_it()
    {
        var (search, presenter) = Search();
        using var window = InWindow(search);
        Type(search, "ship");
        search.Flush();
        search.Render();

        presenter.Select(ViewSelection.Of(SmartView.Today));
        Assert.NotNull(search.Field.CurrentEditor);
        search.Render();

        Assert.Equal(string.Empty, search.Field.StringValue);
    }

    [AppKitFact]
    public void Being_typed_in_the_field_is_left_alone_by_a_render()
    {
        // The presenter a pause behind: catching the field up would take the newest letters off.
        var (search, presenter) = Search();
        using var window = InWindow(search);
        Type(search, "sh");
        search.Flush();
        search.Render();

        Type(search, "ship");
        search.Render();

        Assert.Equal("ship", search.Field.StringValue);
        Assert.Equal("sh", presenter.SearchQuery);
    }

    // ---- The window ----------------------------------------------------------------------------

    [AppKitFact]
    public void A_place_picked_in_the_palette_opens_it_and_drops_a_waiting_search()
    {
        var presenter = FakeAccount.Presenter();
        using var window = Window(presenter);
        Type(window.Search, "ship");

        var work = presenter.Palette("work").First(e => e.Kind == PaletteKind.Project);
        window.RunPaletteEntry(work);
        Wait();

        Assert.Equal(ViewSelection.OfProject("p1").Key, presenter.SelectedKey);
        Assert.Equal(string.Empty, presenter.SearchQuery);
    }

    [AppKitFact]
    public void An_action_picked_in_the_palette_does_what_the_menu_would()
    {
        // A project with a section, which is what grouping by section changes.
        var presenter = FakeAccount.Presenter(prepare: store =>
            store.PutResource("sections", "s1", """{"id":"s1","name":"Admin","project_id":"p1","section_order":1}"""));
        using var window = Window(presenter);
        presenter.Select(ViewSelection.OfProject("p1"));
        Assert.False(presenter.GroupBySection);

        window.RunPaletteEntry(presenter.Palette(string.Empty).Single(e => e.Command == AppCommand.GroupBySection));

        Assert.True(presenter.GroupBySection);
    }

    [AppKitFact]
    public void Show_sub_tasks_picked_in_the_palette_shows_them_in_the_open_view()
    {
        var presenter = FakeAccount.Presenter();
        using var window = Window(presenter);
        presenter.Select(ViewSelection.OfLabel("home"));

        window.RunPaletteEntry(presenter.Palette(string.Empty).Single(e => e.Command == AppCommand.ToggleSubtasks));

        Assert.True(presenter.ShowingSubtasks);
    }

    // ---- Fetching completed tasks --------------------------------------------------------------

    [AppKitFact]
    public void Fetching_is_said_for_as_long_as_the_fetch_is_out_whatever_publishes_meanwhile()
    {
        var hold = new TaskCompletionSource();
        var api = new FakeApi { CompletedHold = hold.Task };
        var presenter = FakeAccount.Presenter(api);
        using var window = Window(presenter);

        window.ToggleCompleted();
        Assert.True(window.SayingFetching);
        Assert.Equal("Fetching completed tasks…", window.Window.Subtitle);

        // A publish halfway, as a sync landing would make.
        presenter.Search("x");
        presenter.Search(string.Empty);
        Until(() => false, 0.1);
        Assert.Equal("Fetching completed tasks…", window.Window.Subtitle);

        hold.SetResult();
        Until(() => !window.SayingFetching);

        Assert.True(presenter.ShowingCompleted);
        Assert.NotEqual("Fetching completed tasks…", window.Window.Subtitle);
    }

    [AppKitFact]
    public void A_retry_says_fetching_over_what_the_last_try_said()
    {
        var api = new FakeApi { CompletedThrow = new TodoistNetworkException("offline") };
        var presenter = FakeAccount.Presenter(api);
        using var window = Window(presenter);

        window.ToggleCompleted();
        Until(() => !window.SayingFetching);
        Assert.Equal("Completed tasks need a connection.", window.Window.Subtitle);

        var hold = new TaskCompletionSource();
        api.CompletedThrow = null;
        api.CompletedHold = hold.Task;
        window.ToggleCompleted();

        Assert.Equal("Fetching completed tasks…", window.Window.Subtitle);
        hold.SetResult();
        Until(() => !window.SayingFetching);
    }

    [AppKitFact]
    public void A_rate_limit_isnt_called_a_lost_connection()
    {
        var api = new FakeApi { CompletedThrow = new TodoistRateLimitException("slow down", TimeSpan.FromSeconds(30)) };
        var presenter = FakeAccount.Presenter(api);
        using var window = Window(presenter);

        window.ToggleCompleted();
        Until(() => !window.SayingFetching);

        Assert.NotEqual("Completed tasks need a connection.", window.Window.Subtitle);
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>Lets the run loop go round until something holds, or the time's up.</summary>
    /// <remarks>
    /// The limit is long because a busy machine can be slow to fire a timer that's due. It's only
    /// reached when what's waited for never happens.
    /// </remarks>
    private static void Until(Func<bool> done, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!done() && DateTime.UtcNow < deadline)
            NSRunLoop.Current.RunUntil(NSDate.FromTimeIntervalSinceNow(0.02));
    }

    private static (SearchSync Search, MainPresenter Presenter) Search()
    {
        var presenter = FakeAccount.Presenter();
        return (new SearchSync(presenter, FakeAccount.Commands(presenter).Guarded), presenter);
    }

    /// <summary>Puts text in the field as typing would, and says so as the field would.</summary>
    private static void Type(SearchSync search, string text)
    {
        if (search.Field.CurrentEditor is NSTextView editor)
            editor.Value = text;
        search.Field.StringValue = text;
        search.Changed();
    }

    /// <summary>
    /// Lets the run loop go round for longer than the typing's pause, to check that nothing is sent.
    /// For a search that should be sent, use <see cref="Until"/>.
    /// </summary>
    private static void Wait() => NSRunLoop.Current.RunUntil(NSDate.FromTimeIntervalSinceNow(0.4));

    /// <summary>The field in a window with the cursor in it, as it is while it's typed in.</summary>
    private static NSWindow InWindow(SearchSync search)
    {
        var window = new NSWindow(new CGRect(0, 0, 300, 60), NSWindowStyle.Titled, NSBackingStore.Buffered, deferCreation: false);
        window.ContentView = search.Field;
        window.MakeFirstResponder(search.Field);
        return window;
    }

    private static MainWindowController Window(MainPresenter presenter)
        => new(
            presenter,
            new SyncScheduler(_ => Task.CompletedTask),
            new AuthPresenter(new FakeApi(), new FakeSecrets { Stored = "tok" }),
            new RecordingLog(),
            _ => { });
}
