using Termyn.Core.Sync;

namespace Termyn.Presentation;

/// <summary>
/// Descriptions that were typed and couldn't be written, each kept for the task or project it was
/// typed into once the box has moved on to something else.
/// </summary>
/// <remarks>
/// There are two ways to end up here. The token was turned away, and it's written once there's one
/// again. Or the account's role in the project was lowered while the typing was going on, and it's
/// written if the role comes back. Until then it's what the box shows when it's opened there again, so
/// it can at least be copied out.
///
/// Kept in memory only, so closing the app lets go of them.
/// </remarks>
/// <param name="currentId">What a task or project is called now, given any name it's gone by</param>
public sealed class HeldDescriptions(Func<string, string> currentId)
{
    private readonly List<(SubjectKind Kind, string OwnerId, string Text)> _held = [];

    /// <summary>Keeps a description, in place of any already kept for the same task or project.</summary>
    /// <param name="edit">What was typed and where, from <see cref="DescriptionDraft.Take"/></param>
    public void Hold((SubjectKind Kind, string OwnerId, string Text) edit)
    {
        Take(edit.Kind, edit.OwnerId);
        _held.Add(edit);
    }

    /// <summary>Hands back what's kept for a task or project, letting go of it.</summary>
    /// <param name="kind">Which of the two it is</param>
    /// <param name="id">The task or project, or null for neither</param>
    /// <returns>What was typed into it, or null when nothing's kept for it</returns>
    public string? Take(SubjectKind kind, string? id)
    {
        if (id is null) return null;

        var at = _held.FindIndex(h => h.Kind == kind && currentId(h.OwnerId) == currentId(id));
        if (at < 0) return null;

        var text = _held[at].Text;
        _held.RemoveAt(at);
        return text;
    }

    /// <summary>Writes the ones that can be written now, and keeps the rest.</summary>
    /// <remarks>
    /// One that's still not allowed is passed over without a word, since that was said when it was
    /// first refused and this runs on every save.
    /// </remarks>
    /// <param name="write">Writes a description, given what kind of thing it's on, which one, and the text</param>
    public void Save(Action<SubjectKind, string, string> write)
    {
        foreach (var held in _held.ToList())
        {
            // Let go of before it's written: a write publishes, and that can lead back here.
            if (!_held.Remove(held)) continue;

            try
            {
                write(held.Kind, currentId(held.OwnerId), held.Text);
            }
            catch (NotPermittedException)
            {
                _held.Add(held);
            }
            catch
            {
                _held.Add(held);
                throw;
            }
        }
    }
}
