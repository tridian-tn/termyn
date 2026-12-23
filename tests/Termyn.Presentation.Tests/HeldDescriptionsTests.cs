using Termyn.Core.Sync;
using Termyn.Presentation;

namespace Termyn.Presentation.Tests;

/// <summary>
/// Descriptions kept because they couldn't be written: that each goes back to the task or project it
/// was typed into, and that none is lost or written twice.
/// </summary>
public class HeldDescriptionsTests
{
    [Fact]
    public void Each_is_handed_back_once_and_only_to_what_it_was_typed_into()
    {
        var held = new HeldDescriptions(id => id);
        held.Hold((SubjectKind.Task, "1", "On the task"));
        held.Hold((SubjectKind.Project, "1", "On the project"));

        Assert.Null(held.Take(SubjectKind.Task, "2"));
        Assert.Null(held.Take(SubjectKind.Task, null));
        Assert.Equal("On the project", held.Take(SubjectKind.Project, "1"));
        Assert.Equal("On the task", held.Take(SubjectKind.Task, "1"));
        Assert.Null(held.Take(SubjectKind.Task, "1"));
    }

    [Fact]
    public void A_newer_one_for_the_same_task_takes_the_older_ones_place_under_whichever_name()
    {
        // Named by us when the first was typed, and by the server since.
        var held = new HeldDescriptions(id => id == "temp" ? "real" : id);
        held.Hold((SubjectKind.Task, "temp", "Older"));
        held.Hold((SubjectKind.Task, "real", "Newer"));

        Assert.Equal(["Task real Newer"], Written(held));
    }

    [Fact]
    public void One_that_still_isnt_allowed_is_kept_and_doesnt_hold_up_the_rest()
    {
        var held = new HeldDescriptions(id => id);
        held.Hold((SubjectKind.Task, "refused", "One"));
        held.Hold((SubjectKind.Task, "fine", "Two"));
        var written = new List<string>();

        held.Save((_, id, text) =>
        {
            if (id == "refused") throw new NotPermittedException("No.");
            written.Add(text);
        });

        Assert.Equal(["Two"], written);
        Assert.Equal(["Task refused One"], Written(held));
        Assert.Empty(Written(held));
    }

    [Fact]
    public void One_that_fails_for_another_reason_is_kept_and_the_failure_passed_on()
    {
        var held = new HeldDescriptions(id => id);
        held.Hold((SubjectKind.Task, "1", "One"));

        Assert.Throws<IOException>(() => held.Save((_, _, _) => throw new IOException("disk full")));

        Assert.Equal(["Task 1 One"], Written(held));
    }

    [Fact]
    public void A_write_that_leads_back_here_doesnt_write_it_again()
    {
        var held = new HeldDescriptions(id => id);
        held.Hold((SubjectKind.Task, "1", "One"));
        held.Hold((SubjectKind.Task, "2", "Two"));
        var written = new List<string>();

        void Write(SubjectKind kind, string id, string text)
        {
            written.Add(text);
            held.Save(Write);
        }

        held.Save(Write);

        Assert.Equal(["One", "Two"], written);
    }

    /// <summary>What a save writes, when everything can be written.</summary>
    private static List<string> Written(HeldDescriptions held)
    {
        var written = new List<string>();
        held.Save((kind, id, text) => written.Add($"{kind} {id} {text}"));
        return written;
    }
}
