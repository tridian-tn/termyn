using CoreGraphics;
using ObjCRuntime;
using Termyn.Presentation;

namespace Termyn.App.Mac;

/// <summary>
/// The description pane: what the selected task or project says, rendered, and the markdown behind
/// it to type into.
/// </summary>
/// <remarks>
/// One pane, as Windows settled on (<c>docs/description-editor.md</c>): the rendering to read, with
/// links that work, and the markdown, highlighted, when there's something to write. Return, a
/// double-click or the pencil opens the markdown with the caret where the reading was; Esc, or the
/// keyboard going elsewhere, puts the rendering back and saves. A description with nothing in it
/// opens ready to write.
///
/// The rules about when a description is saved and when a sync may replace it are the Windows
/// panel's, through the same <see cref="DescriptionDraft"/>: written after a pause in the typing, on
/// leaving it and on moving to something else; never written untouched over an edit made on the web;
/// never replaced under someone who is part-way through a sentence. What's typed while the token is
/// turned away is held for its own task until it can be written.
///
/// Undo is the text view's own, kept per description: the styling is set on the storage directly,
/// which a text view doesn't take as an edit, so ⌘Z undoes typing and never the highlighting.
/// </remarks>
internal sealed class DescriptionPane : NSViewController
{
    /// <summary>How long the typing pauses before what's written is saved, as on Windows.</summary>
    private static readonly TimeSpan SavePause = TimeSpan.FromSeconds(5);

    private readonly MainPresenter _presenter;
    private readonly Func<Action, bool> _guarded;
    private readonly DescriptionDraft _draft = new();
    private readonly NSUndoManager _undo = new();

    private readonly NSTextField _heading = NSTextField.CreateLabel(string.Empty);
    private readonly NSButton _pencil = new();
    private readonly NSTextField _note = NSTextField.CreateWrappingLabel(string.Empty);
    private readonly ReadingView _reading;
    private readonly WritingView _writing;
    private readonly NSScrollView _readingScroll = new();
    private readonly NSScrollView _writingScroll = new();

    private MarkdownRendering _rendering = MarkdownRendering.Empty;
    private DescriptionAccess _access = DescriptionAccess.Nothing;
    private bool _isWriting;
    private NSTimer? _saving;

    /// <summary>
    /// A description typed while the token was turned away and not yet written, kept for the task or
    /// project it was typed into once the pane has moved on. One is enough: the pane is read-only
    /// until a token comes, so nothing else can be typed meanwhile.
    /// </summary>
    private (SubjectKind Kind, string OwnerId, string Text)? _held;

    /// <param name="presenter">Whose descriptions they are</param>
    /// <param name="guarded">Runs a write, saying in the window if it fails</param>
    public DescriptionPane(MainPresenter presenter, Func<Action, bool> guarded)
    {
        _presenter = presenter;
        _guarded = guarded;
        _reading = new ReadingView(this);
        _writing = new WritingView(this);
    }

    /// <summary>Whether the markdown is showing rather than the rendering, for a test.</summary>
    internal bool Writing => _isWriting;

    /// <summary>The markdown in the pane, as typed, for a test.</summary>
    internal string Markdown => _writing.Value;

    /// <summary>The rendering's words, for a test.</summary>
    internal string Reading => _reading.Value;

    /// <summary>What the pane says in place of a description, or empty, for a test.</summary>
    internal string Note => _note.Hidden ? string.Empty : _note.StringValue;

    /// <summary>What the pane's heading says it's about, for a test.</summary>
    internal string Heading => _heading.StringValue;

    /// <summary>The markdown's text view, for a test that types into it.</summary>
    internal NSTextView Editor => _writing;

    /// <summary>The markdown's undo, for a test.</summary>
    internal NSUndoManager Undo => _undo;

    /// <summary>How many times what's typed has been restyled, for a test.</summary>
    internal int Highlights { get; private set; }

    /// <summary>The rendering's text view, for a test that presses keys in it.</summary>
    internal NSTextView Reader => _reading;

    /// <summary>Where the keyboard goes when the description comes forward: whichever half is showing.</summary>
    public NSView FocusView => _isWriting ? _writing : _reading;

    public override void LoadView()
    {
        _heading.Font = NSFont.BoldSystemFontOfSize(NSFont.SystemFontSize)!;
        _heading.LineBreakMode = NSLineBreakMode.TruncatingTail;
        _heading.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);

        // A switch between the two, pressed while the markdown is showing.
        _pencil.SetButtonType(NSButtonType.PushOnPushOff);
        _pencil.BezelStyle = NSBezelStyle.Toolbar;
        _pencil.Image = NSImage.GetSystemSymbol("pencil", Strings.EditDescriptionTip)!;
        _pencil.Target = this;
        _pencil.Action = new Selector("pencilClicked:");

        _note.TextColor = NSColor.SecondaryLabel;
        _note.Alignment = NSTextAlignment.Center;

        Lay(_reading, _readingScroll);
        _reading.Editable = false;
        _reading.Selectable = true;

        Lay(_writing, _writingScroll);
        _writing.RichText = true;
        _writing.AllowsUndo = true;
        _writing.ImportsGraphics = false;

        // Markdown is what's written, so nothing the Mac would put in its place: a straight quote
        // curled, two hyphens joined, a word replaced or a link made of an address.
        _writing.AutomaticQuoteSubstitutionEnabled = false;
        _writing.AutomaticDashSubstitutionEnabled = false;
        _writing.AutomaticTextReplacementEnabled = false;
        _writing.AutomaticLinkDetectionEnabled = false;
        _writing.Delegate = new Typing(this);
        _writing.TypingAttributes = MarkdownText.HighlightAttributes(MarkdownStyle.Text);

        var top = NSStackView.FromViews([_heading, _pencil]);
        top.Spacing = 8;

        var view = new NSView();
        foreach (var part in new NSView[] { top, _readingScroll, _writingScroll, _note })
        {
            part.TranslatesAutoresizingMaskIntoConstraints = false;
            view.AddSubview(part);
        }

        NSLayoutConstraint.ActivateConstraints(
        [
            top.TopAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.TopAnchor, 10),
            top.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor, 14),
            top.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor, -10),
            _readingScroll.TopAnchor.ConstraintEqualTo(top.BottomAnchor, 8),
            _readingScroll.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor),
            _readingScroll.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor),
            _readingScroll.BottomAnchor.ConstraintEqualTo(view.BottomAnchor),
            _writingScroll.TopAnchor.ConstraintEqualTo(_readingScroll.TopAnchor),
            _writingScroll.LeadingAnchor.ConstraintEqualTo(_readingScroll.LeadingAnchor),
            _writingScroll.TrailingAnchor.ConstraintEqualTo(_readingScroll.TrailingAnchor),
            _writingScroll.BottomAnchor.ConstraintEqualTo(_readingScroll.BottomAnchor),
            _note.CenterYAnchor.ConstraintEqualTo(_readingScroll.CenterYAnchor),
            _note.LeadingAnchor.ConstraintEqualTo(view.LeadingAnchor, 20),
            _note.TrailingAnchor.ConstraintEqualTo(view.TrailingAnchor, -20),
            view.WidthAnchor.ConstraintGreaterThanOrEqualTo(240),
        ]);

        View = view;
        ShowAccess(DescriptionAccess.Nothing);
        SetWriting(false, focus: false);
    }

    private static void Lay(NSTextView text, NSScrollView scroll)
    {
        text.TextContainerInset = new CGSize(10, 6);
        text.DrawsBackground = false;
        text.VerticallyResizable = true;
        text.HorizontallyResizable = false;
        text.AutoresizingMask = NSViewResizingMask.WidthSizable;
        text.TextContainer!.WidthTracksTextView = true;

        scroll.DocumentView = text;
        scroll.HasVerticalScroller = true;
        scroll.AutohidesScrollers = true;
        scroll.DrawsBackground = false;
    }

    // ---- Following the selection ---------------------------------------------------------------

    /// <summary>
    /// Puts the pane on whatever the selection is about, writing anything typed into the one it was
    /// on before. Called on every render, which is why it changes nothing when the subject hasn't.
    /// </summary>
    /// <param name="subject">What the panel is about, from <see cref="PanelSubject.Of"/></param>
    public void Show(PanelSubject subject)
    {
        _ = View;
        _heading.StringValue = subject.About;

        var (kind, id, _) = subject;

        if (kind == _draft.Kind && id == _draft.OwnerId)
        {
            // The same subject, asked again because what can be done with it can change under it:
            // the token turned away while the pane is open, or a new one taken.
            var access = _presenter.AccessToDescriptionOf(kind, id);
            if (access != _access)
            {
                var before = _access;
                ShowAccess(access);

                // A token back after one was turned away: what was typed meanwhile, or held for
                // another subject, is written now. Nothing else would: the markdown was taken off
                // the screen when it went read-only, so there's no leaving it to save on.
                if (access == DescriptionAccess.Writable && before == DescriptionAccess.ReadOnly)
                    Save();
            }

            Refresh();
            return;
        }

        // The same task under a new name: made here a moment ago, and the sync has just learned
        // what the server calls it. Followed rather than reopened, which would replace what's being
        // typed with what the account holds, which for a task that new is nothing.
        if (id is not null && kind == _draft.Kind && _draft.OwnerId is { } was && _presenter.CurrentIdOf(was) == id)
        {
            _draft.Retarget(id);
            Refresh();
            return;
        }

        // What was typed belongs to the subject being left, so it goes before the pane is refilled.
        // With the token turned away it can't be written yet, so it's held for its own subject.
        if (_presenter.ReconnectNeeded && _draft.Take(_writing.Value) is { } unsaved)
            _held = unsaved;
        else
            Save();

        _draft.Open(kind, id, _presenter.DescriptionOf(kind, id));

        // Back on the one held, the pane opens on what was typed, still to be saved.
        var shown = TakeHeld(kind, id) ?? _draft.Opened;
        Fill(shown, keepPlace: false);

        ShowAccess(_presenter.AccessToDescriptionOf(kind, id));

        // Nothing written has nothing to read, and a rendering of nothing gives no sign it would
        // take any typing. So an empty one opens ready to write.
        SetWriting(shown.Length == 0 && _access == DescriptionAccess.Writable, focus: false);
    }

    /// <summary>The held description, if it belongs to this subject, letting go of it.</summary>
    private string? TakeHeld(SubjectKind kind, string? id)
    {
        if (id is null || _held is not { } held || held.Kind != kind || _presenter.CurrentIdOf(held.OwnerId) != id)
            return null;

        _held = null;
        return held.Text;
    }

    /// <summary>Takes a republished description, unless it would land on top of something being typed.</summary>
    private void Refresh()
    {
        if (_draft.OwnerId is not { } id || !_draft.CanRefresh(_writing.Value))
            return;

        var current = _presenter.DescriptionOf(_draft.Kind, id);
        if (current == DescriptionDraft.Normalised(_writing.Value))
            return;

        // Changed elsewhere while the pane sat open and untouched. The place is kept, because the
        // text arrived under the reader rather than because they moved to something else.
        _draft.Open(_draft.Kind, id, current);
        Fill(current, keepPlace: true);
    }

    /// <summary>Fills both halves without it counting as something typed.</summary>
    private void Fill(string text, bool keepPlace)
    {
        var place = _writing.SelectedRange;

        _writing.Value = text;
        MarkdownText.Highlight(_writing.TextStorage!);

        // Nothing before this belongs to this description: ⌘Z on one just opened would otherwise
        // bring back the last one.
        _undo.RemoveAllActions();

        if (keepPlace)
            _writing.SelectedRange = new NSRange(Math.Min(place.Location, text.Length), 0);
        else
            _writing.SelectedRange = new NSRange(0, 0);

        Render(text);

        // Another description starts at its top, rather than wherever the last one was scrolled to.
        if (!keepPlace)
        {
            _writing.ScrollRangeToVisible(new NSRange(0, 0));
            _reading.ScrollRangeToVisible(new NSRange(0, 0));
        }
    }

    /// <summary>Draws the rendering of some markdown.</summary>
    private void Render(string markdown)
    {
        _rendering = MarkdownRendering.Of(markdown);
        _reading.TextStorage!.SetString(MarkdownText.Rendered(_rendering, inert: _access != DescriptionAccess.Writable));
        ShowNote();
    }

    /// <summary>Says what can be done with this description, and greys what can't.</summary>
    private void ShowAccess(DescriptionAccess access)
    {
        _access = access;
        var writable = access == DescriptionAccess.Writable;

        _writing.Editable = writable;
        _pencil.Enabled = writable;

        // Drawn quietly when it can't be typed into: the only cue that reads in both appearances.
        Render(_writing.Value);

        if (!writable && _isWriting)
            SetWriting(false, focus: false);
    }

    /// <summary>What's said where a description would be, when there's none to show or it can't be kept.</summary>
    private void ShowNote()
    {
        var says = _access switch
        {
            DescriptionAccess.Nothing => Strings.DescriptionNothingSelected,
            DescriptionAccess.NotKept => Strings.DescriptionNotKept,
            DescriptionAccess.ReadOnly when _rendering.Length == 0 => Strings.DescriptionReadOnly,

            // Left empty with Esc: nothing to read, and the way to start writing said where it would be.
            DescriptionAccess.Writable when _rendering.Length == 0 => Strings.DescriptionWriteHint,
            _ => string.Empty,
        };

        _note.StringValue = says;
        _note.Hidden = says.Length == 0 || _isWriting;
    }

    // ---- Reading and writing -------------------------------------------------------------------

    /// <summary>Opens the markdown, with the caret where the reading was pointing.</summary>
    /// <param name="readingAt">Where in the rendering, or null to keep the markdown's own caret</param>
    public void BeginWriting(int? readingAt = null)
    {
        if (_access != DescriptionAccess.Writable)
            return;

        SetWriting(true, focus: true);

        if (readingAt is { } at)
        {
            var source = Math.Clamp(_rendering.SourceAt(at), 0, _writing.Value.Length);
            _writing.SelectedRange = new NSRange(source, 0);
            _writing.ScrollRangeToVisible(_writing.SelectedRange);
        }
    }

    /// <summary>Puts the rendering back, saving what was written, with the keyboard in it.</summary>
    public void EndWriting()
    {
        Save();
        SetWriting(false, focus: true);
    }

    /// <summary>
    /// Puts the rendering back, saving what was written, and leaves the keyboard where it's gone:
    /// for the keyboard leaving the markdown, and the pane being put away.
    /// </summary>
    /// <remarks>
    /// Then takes what a sync brought while the writing held it off, now nothing's being typed.
    /// </remarks>
    public void StopWriting()
    {
        Save();

        if (_isWriting)
            SetWriting(false, focus: false);

        Refresh();
    }

    private void SetWriting(bool writing, bool focus)
    {
        _isWriting = writing;
        _writingScroll.Hidden = !writing;
        _readingScroll.Hidden = writing;
        _pencil.State = writing ? NSCellStateValue.On : NSCellStateValue.Off;
        _pencil.ToolTip = writing ? Strings.PreviewDescriptionTip : Strings.EditDescriptionTip;

        // What was typed is drawn before it's read.
        if (!writing)
            Render(_writing.Value);

        ShowNote();

        if (focus)
            View.Window?.MakeFirstResponder(writing ? _writing : _reading);
    }

    [Export("pencilClicked:")]
    private void PencilClicked(NSObject sender)
    {
        if (_isWriting)
            EndWriting();
        else
            BeginWriting();
    }

    // ---- Saving --------------------------------------------------------------------------------

    /// <summary>
    /// Writes what was typed, if anything was. Called when the typing pauses, the keyboard leaves
    /// the markdown, the pane moves to something else, and the window closes.
    /// </summary>
    public void Save()
    {
        _saving?.Invalidate();
        _saving = null;

        // Left in the pane while the token's been turned away. Taking the draft would mark it saved,
        // and the next refresh would put the old text back over it; kept, it's still there to save
        // once a token comes.
        if (_presenter.ReconnectNeeded)
            return;

        // A description held for a task or project the pane moved on from while there was no
        // token to write it with.
        if (_held is { } held)
        {
            _held = null;
            _guarded(() => _presenter.SetDescription(held.Kind, _presenter.CurrentIdOf(held.OwnerId), held.Text));
        }

        if (_draft.Take(_writing.Value) is { } edit)
            _guarded(() => _presenter.SetDescription(edit.Kind, edit.OwnerId, edit.Text));
    }

    /// <summary>Something was typed: styled as it stands, and saved once the typing pauses.</summary>
    private void Typed()
    {
        // Not while an input method is still composing: restyling the whole text takes the marks
        // off what's being composed, and the input method can commit it early or lose it. The change
        // that commits it comes through here too, and is styled then.
        if (!_writing.HasMarkedText)
        {
            Highlights++;
            MarkdownText.Highlight(_writing.TextStorage!);
        }

        _saving?.Invalidate();
        _saving = NSTimer.CreateScheduledTimer(SavePause, _ => Save());
    }

    /// <summary>The markdown's text view, which takes its keys and its undo from the pane.</summary>
    private sealed class Typing(DescriptionPane owner) : NSTextViewDelegate
    {
        public override void TextDidChange(NSNotification notification) => owner.Typed();

        public override bool DoCommandBySelector(NSTextView textView, Selector commandSelector)
        {
            if (commandSelector.Name != "cancelOperation:")
                return false;

            owner.EndWriting();
            return true;
        }

        // Its own, so emptying it on a new description takes nothing with it from anywhere else.
        public override NSUndoManager GetUndoManager(NSTextView view) => owner._undo;
    }

    /// <summary>
    /// The markdown, which says when it's where the user is working: having the keyboard within the
    /// window, rather than the window being in front, so switching apps and back finds it as it was.
    /// </summary>
    private sealed class WritingView(DescriptionPane owner) : NSTextView
    {
        public override bool BecomeFirstResponder()
        {
            var became = base.BecomeFirstResponder();
            if (became)
                owner._draft.Editing = true;
            return became;
        }

        public override bool ResignFirstResponder()
        {
            var resigned = base.ResignFirstResponder();
            if (resigned)
            {
                owner._draft.Editing = false;

                // The keyboard going elsewhere is the end of a stretch of writing: saved, and the
                // rendering put back, as Esc does, with anything a sync brought meanwhile.
                owner.StopWriting();
            }

            return resigned;
        }
    }

    /// <summary>The rendering, where Return and a double-click open the markdown.</summary>
    private sealed class ReadingView(DescriptionPane owner) : NSTextView
    {
        private const string Return = "\r";
        private const string Enter = "\u0003";

        public override void KeyDown(NSEvent theEvent)
        {
            var plain = (theEvent.ModifierFlags & (NSEventModifierMask.CommandKeyMask
                | NSEventModifierMask.ControlKeyMask | NSEventModifierMask.AlternateKeyMask)) == 0;

            // Only over a description that can be written; otherwise the key goes on, which beeps,
            // rather than being swallowed with nothing to say why.
            if (plain && theEvent.CharactersIgnoringModifiers is Return or Enter && owner._access == DescriptionAccess.Writable)
                owner.BeginWriting((int)SelectedRange.Location);
            else
                base.KeyDown(theEvent);
        }

        public override void MouseDown(NSEvent theEvent)
        {
            base.MouseDown(theEvent);

            // After AppKit's own handling, which has put the selection on the word double-clicked.
            if (theEvent.ClickCount == 2)
                owner.BeginWriting((int)SelectedRange.Location);
        }
    }
}
