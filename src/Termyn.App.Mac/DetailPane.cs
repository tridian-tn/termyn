using System.Globalization;
using ObjCRuntime;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The inspector: the selected task's or project's description, or its comments, one at a time, with
/// a switch at the top between the two.
/// </summary>
/// <remarks>
/// One at a time, as the Windows panel's tabs have them (<c>docs/comments-pane.md</c>), rather than
/// one above the other. The inspector is taller than the Windows panel, but a description and a
/// conversation each want the whole of it, and the box to write in would otherwise sit halfway down.
/// The switch says how many comments there are, so a conversation is never hidden behind it.
///
/// Going to the comments saves the description, as leaving it any other way does.
/// </remarks>
internal sealed class DetailPane : NSViewController
{
    private const nint DescriptionSegment = 0;
    private const nint CommentsSegment = 1;

    private readonly MainPresenter _presenter;
    private readonly NSSegmentedControl _switch = new();
    private readonly NSView _body = new();
    private PanelSubject _subject = PanelSubject.None;

    /// <param name="presenter">Whose descriptions and comments they are</param>
    /// <param name="guarded">Runs a write, saying in the window if it fails</param>
    public DetailPane(MainPresenter presenter, Func<Action, bool> guarded)
    {
        _presenter = presenter;
        DescriptionPane = new DescriptionPane(presenter, guarded);
        CommentsPane = new CommentsPane(presenter, guarded);
    }

    /// <summary>The description half.</summary>
    public DescriptionPane DescriptionPane { get; }

    /// <summary>The comments half.</summary>
    public CommentsPane CommentsPane { get; }

    /// <summary>Whether the comments are the half in front.</summary>
    public bool ShowingComments { get; private set; }

    /// <summary>
    /// Whether the inspector is open. Shut, the comments aren't read in on each render, and are when
    /// it opens again: a sync republishes every forty-five seconds, and a list nobody can see has no
    /// place to keep. Open unless the window says otherwise.
    /// </summary>
    public bool Open
    {
        get => _open;
        set
        {
            if (_open == value)
                return;

            _open = value;
            if (ViewLoaded)
                CommentsPane.Showing = ShowingComments && value;
        }
    }

    private bool _open = true;

    /// <summary>
    /// Asked when the switch at the top is clicked, with which half it was clicked to: the window
    /// takes it from there, as it does the View menu's.
    /// </summary>
    public Action<bool>? Switched { get; set; }

    /// <summary>What the switch says for the comments, for a test.</summary>
    internal string CommentsLabel => _switch.GetLabel(CommentsSegment);

    public override void LoadView()
    {
        _switch.SegmentCount = 2;
        _switch.TrackingMode = NSSegmentSwitchTracking.SelectOne;
        _switch.SegmentStyle = NSSegmentStyle.Automatic;
        _switch.SetLabel(Strings.InspectorDescriptionTab, DescriptionSegment);
        _switch.SetLabel(Strings.InspectorCommentsTab, CommentsSegment);
        _switch.SelectedSegment = DescriptionSegment;
        _switch.Target = this;
        _switch.Action = new Selector("switchClicked:");

        AddChildViewController(DescriptionPane);
        AddChildViewController(CommentsPane);

        var view = new NSView();
        foreach (var part in new NSView[] { _switch, _body })
        {
            part.TranslatesAutoresizingMaskIntoConstraints = false;
            view.AddSubview(part);
        }

        foreach (var half in new[] { DescriptionPane.View, CommentsPane.View })
        {
            half.TranslatesAutoresizingMaskIntoConstraints = false;
            _body.AddSubview(half);
            NSLayoutConstraint.ActivateConstraints(
            [
                half.TopAnchor.ConstraintEqualTo(_body.TopAnchor),
                half.LeadingAnchor.ConstraintEqualTo(_body.LeadingAnchor),
                half.TrailingAnchor.ConstraintEqualTo(_body.TrailingAnchor),
                half.BottomAnchor.ConstraintEqualTo(_body.BottomAnchor),
            ]);
        }

        NSLayoutConstraint.ActivateConstraints(
        [
            _switch.TopAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.TopAnchor, 8),
            _switch.CenterXAnchor.ConstraintEqualTo(view.CenterXAnchor),
            _switch.LeadingAnchor.ConstraintGreaterThanOrEqualTo(view.LeadingAnchor, 10),
            _body.TopAnchor.ConstraintEqualTo(_switch.BottomAnchor, 2),
            _body.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor),
            _body.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor),
            _body.BottomAnchor.ConstraintEqualTo(view.BottomAnchor),
        ]);

        View = view;
        Put(comments: false);
    }

    /// <summary>
    /// Puts both halves on whatever the selection is about. Called on every render, which each half
    /// takes in its stride.
    /// </summary>
    /// <param name="subject">What the inspector is about, from <see cref="PanelSubject.Of"/></param>
    public void Show(PanelSubject subject)
    {
        _ = View;
        _subject = subject;
        DescriptionPane.Show(subject);
        CommentsPane.Show(subject);
        RenderCount();
    }

    /// <summary>
    /// Puts one half in front. Nothing when it's already there.
    /// </summary>
    /// <remarks>
    /// The description is saved and put back to its rendering on the way to the comments, whatever
    /// it was doing: switching away is the markdown losing the user as surely as the keyboard going.
    /// Where the keyboard goes is the window's to say, since it may not be in here at all.
    /// </remarks>
    /// <param name="comments">True for the comments, false for the description</param>
    public void ShowHalf(bool comments)
    {
        _ = View;
        if (ShowingComments == comments)
            return;

        if (comments)
            DescriptionPane.StopWriting();

        Put(comments);
    }

    private void Put(bool comments)
    {
        ShowingComments = comments;
        DescriptionPane.View.Hidden = comments;
        CommentsPane.View.Hidden = !comments;
        CommentsPane.Showing = comments && _open;
        _switch.SelectedSegment = comments ? CommentsSegment : DescriptionSegment;
    }

    /// <summary>
    /// Writes how many comments there are onto the switch, and nothing when there are none: a count
    /// of nought is what nearly every task would wear, on a switch already called Comments.
    /// </summary>
    /// <remarks>
    /// Counted for the same subject the comments half reads, so the number is the number you get by
    /// switching to them, whether that's a task's conversation or the project's.
    /// </remarks>
    private void RenderCount()
    {
        var count = _presenter.CommentCountOn(_subject.Id);
        var label = count > 0
            ? string.Format(CultureInfo.CurrentCulture, Strings.InspectorCommentsTabCount, count)
            : Strings.InspectorCommentsTab;

        if (_switch.GetLabel(CommentsSegment) != label)
        {
            _switch.SetLabel(label, CommentsSegment);
            _switch.SetWidth(0, CommentsSegment);
        }
    }

    [Export("switchClicked:")]
    private void SwitchClicked(NSObject sender)
    {
        var comments = _switch.SelectedSegment == CommentsSegment;

        // Put back until the window says otherwise, so a switch the window turns down doesn't
        // show one half selected over the other.
        _switch.SelectedSegment = ShowingComments ? CommentsSegment : DescriptionSegment;
        Switched?.Invoke(comments);
    }
}
