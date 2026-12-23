namespace Termyn.Presentation;

/// <summary>
/// The description box's own state: what it is showing, and the text it was opened with.
/// </summary>
/// <remarks>
/// Here rather than in the window because the rules are where the damage would be. A box that saves
/// when nothing was typed pushes a stale copy back over an edit made on the web; a box that decides
/// it is clean when it isn't loses what the user wrote. Both are quiet failures, and neither is
/// something a screen would show you.
/// </remarks>
public sealed class DescriptionDraft
{
    /// <summary>The task or project the box is on, or null when it is on neither.</summary>
    public string? OwnerId { get; private set; }

    /// <summary>
    /// Which of the two <see cref="OwnerId"/> names.
    /// </summary>
    /// <remarks>
    /// Held rather than worked out at save time. The box saves on a timer and on the window losing
    /// the focus, either of which can land after the selection has moved on — so the answer has to
    /// be the one that was true when the box was filled, not whatever is selected when it writes.
    /// </remarks>
    public SubjectKind Kind { get; private set; }

    /// <summary>What the box was filled with, which is what "changed" is measured against.</summary>
    public string Opened { get; private set; } = string.Empty;

    /// <summary>
    /// Whether the box is where the user is working.
    /// </summary>
    /// <remarks>
    /// Being in the box is not the same as having typed in it, and it is not the same as holding
    /// the keyboard focus either. Alt-tabbing to something else takes the focus off every control
    /// in the window, and coming back has to find the description exactly as it was left — so this
    /// follows the focus moving <em>within</em> the window, and a window that is merely inactive is
    /// still a window someone is part-way through a sentence in.
    /// </remarks>
    public bool Editing { get; set; }

    /// <summary>Puts the box on a task or a project. Any pending edit should have been taken first.</summary>
    /// <param name="kind">Which of the two it is on</param>
    /// <param name="ownerId">The task or project, or null for neither</param>
    /// <param name="description">What the account holds for it</param>
    public void Open(SubjectKind kind, string? ownerId, string description)
    {
        Kind = ownerId is null ? SubjectKind.None : kind;
        OwnerId = ownerId;
        Opened = Normalised(description);
    }

    /// <summary>
    /// Follows the task the box is on to a new name, keeping everything else where it is.
    /// </summary>
    /// <remarks>
    /// Not the same as opening on it again. A task created a moment ago is renamed when the sync
    /// learns what the server calls it, and the box may be part-way through a sentence at the time
    /// — reopening would replace what is being typed with what the account holds, which is nothing
    /// yet. The text, and whether it is dirty, are unaffected: only the address changed.
    /// </remarks>
    /// <param name="ownerId">What that same task is called now</param>
    public void Retarget(string ownerId)
    {
        if (OwnerId is not null)
            OwnerId = ownerId;
    }

    /// <summary>Whether what is in the box differs from what went into it.</summary>
    public bool IsDirty(string current) => OwnerId is not null && Normalised(current) != Opened;

    /// <summary>
    /// A description in the form the account keeps it: newlines as single characters.
    /// </summary>
    /// <remarks>
    /// Text boxes on Windows hand back what they hold with a carriage return in front of every
    /// newline, and the account stores neither more nor less than the newline. Comparing the two
    /// forms would make every description look edited the moment it was shown, and saving the box's
    /// form back would grow a carriage return into the account on each round trip.
    /// </remarks>
    public static string Normalised(string text) => text.ReplaceLineEndings("\n");

    /// <summary>
    /// The edit to write, or null when there is nothing to write.
    /// </summary>
    /// <remarks>
    /// Measured against the text the box was opened with rather than whatever the account holds
    /// now: a sync may have changed this description while the box sat open, and closing the box
    /// untouched must not push the old copy back over it. Taking the edit also makes the box clean,
    /// so a save followed by a close doesn't write twice.
    /// </remarks>
    /// <param name="current">What is in the box now</param>
    /// <returns>What to write, where, and of which kind — or null when nothing was typed</returns>
    public (SubjectKind Kind, string OwnerId, string Text)? Take(string current)
    {
        if (OwnerId is not { } id || !IsDirty(current))
            return null;

        Opened = Normalised(current);
        return (Kind, id, Opened);
    }

    /// <summary>
    /// Writes the edit, if there is one, and counts the box as still unsaved if the write fails.
    /// </summary>
    /// <remarks>
    /// <see cref="Take"/> on its own marks the box saved before anything's been written. A write that
    /// was then refused left the box looking clean, and the next refresh put the account's copy back
    /// over what had been typed.
    /// </remarks>
    /// <param name="current">What is in the box now</param>
    /// <param name="write">Writes a description, given what kind of thing it's on, which one, and the text</param>
    public void Save(string current, Action<SubjectKind, string, string> write)
    {
        var opened = Opened;
        if (Take(current) is not { } edit) return;

        try
        {
            write(edit.Kind, edit.OwnerId, edit.Text);
        }
        catch
        {
            // Only while the box is still on it. What it's opened on since has nothing to do with this.
            if (Kind == edit.Kind && OwnerId == edit.OwnerId) Opened = opened;
            throw;
        }
    }

    /// <summary>
    /// Whether a republished description can be shown, or whether it would land on top of an edit
    /// in progress. A sync runs every forty-five seconds and must not overwrite what is being typed.
    /// </summary>
    /// <remarks>
    /// Two questions, not one. Dirtiness alone was the old answer, and it is the wrong test: a
    /// caret placed in the middle of a description that hasn't been typed into yet isn't dirty, so
    /// a sync was free to replace the text under it. Worse, saving makes a box clean — so walking
    /// away from the window, which saves, took away the only cover the box had.
    /// </remarks>
    public bool CanRefresh(string current) => !Editing && !IsDirty(current);
}
