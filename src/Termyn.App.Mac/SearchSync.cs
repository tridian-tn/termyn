using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The toolbar's search field, kept in step with the presenter's search both ways.
/// </summary>
/// <remarks>
/// It waits for the typing to pause itself rather than leaving that to the field, so a search still
/// waiting can be sent at once, or not at all, when a view is opened. Opening a view drops the
/// search, and a field left to send in its own time could put the words back over the view just
/// opened. That's what the Windows box's <c>FlushSearch</c> is for, and <see cref="Flush"/> is the
/// same thing.
/// </remarks>
internal sealed class SearchSync
{
    /// <summary>How long the typing has to pause before it's searched for, as on Windows.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(150);

    private readonly MainPresenter _presenter;
    private readonly Func<Action, bool> _guarded;
    private NSTimer? _waiting;

    /// <summary>The key of the view the field was last brought into step for.</summary>
    private string? _shownFor;

    /// <param name="presenter">Whose search it is</param>
    /// <param name="guarded">Runs a change, saying in the window if it fails</param>
    public SearchSync(MainPresenter presenter, Func<Action, bool> guarded)
    {
        _presenter = presenter;
        _guarded = guarded;

        Field = new NSSearchField
        {
            PlaceholderString = Strings.SearchPlaceholder,
            ToolTip = Strings.SearchTip,

            // Every keystroke, so the pause is this class's and can be cut short.
            SendsSearchStringImmediately = true,
            SendsWholeSearchString = false,
        };
        // Each edit, which is what typing raises. The action alone is sent by Return and by the
        // cross that empties the field, so both are listened to: hearing one change twice only
        // starts the same pause again.
        Field.Changed += (_, _) => Changed();
        Field.Activated += (_, _) => Changed();
    }

    /// <summary>The field, for the toolbar to put up.</summary>
    public NSSearchField Field { get; }

    /// <summary>Whether a search is waiting on the typing to pause.</summary>
    public bool Pending => _waiting is not null;

    /// <summary>
    /// What's typed has changed. Searched for once the typing pauses, or at once when the field's
    /// been emptied, by its cross or by Esc, since nothing more is coming.
    /// </summary>
    public void Changed()
    {
        _waiting?.Invalidate();
        _waiting = null;

        if (Field.StringValue.Length == 0)
        {
            Send();
            return;
        }

        _waiting = NSTimer.CreateScheduledTimer(Pause, _ => Send());
    }

    /// <summary>
    /// Sends a search still waiting on the typing to pause. Call it before a view is opened, so
    /// the search is dropped with the view it was over rather than landing on the new one.
    /// </summary>
    public void Flush()
    {
        if (Pending)
            Send();
    }

    /// <summary>
    /// Brings the field into step with what the presenter is searching for.
    /// </summary>
    /// <remarks>
    /// After a view's been opened, always: the search went with the view it was over, and the field
    /// would otherwise go on showing words nothing is searched for, even with the cursor still in it.
    /// Otherwise not while it's being typed in, when the presenter can be a pause behind the field,
    /// and catching it up would take the newest letters back off it.
    /// </remarks>
    public void Render()
    {
        var opened = _shownFor is not null && _shownFor != _presenter.SelectedKey;
        _shownFor = _presenter.SelectedKey;

        var query = _presenter.SearchQuery;
        if (Field.StringValue == query || (!opened && (Pending || Field.CurrentEditor is not null)))
            return;

        _waiting?.Invalidate();
        _waiting = null;

        // The field editor holds what's typed while it's being edited, so it's told as well.
        if (Field.CurrentEditor is NSTextView editor)
            editor.Value = query;
        Field.StringValue = query;
    }

    private void Send()
    {
        _waiting?.Invalidate();
        _waiting = null;
        _guarded(() => _presenter.Search(Field.StringValue));
    }
}
