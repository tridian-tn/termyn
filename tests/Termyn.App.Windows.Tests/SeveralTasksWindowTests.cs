using Termyn.Core.Model;
using Termyn.Core.Sync;
using Termyn.Presentation;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// The window's half of acting on several tasks at once: which commands reach the lot, which are
/// turned away, and what the menu and the panel say over them.
/// </summary>
/// <remarks>
/// The middle of it, which neither end can see. The outline reads back its rows and the presenter
/// acts on whatever ids it's given, and both are right whether or not the window hands the one the
/// other's selection.
/// </remarks>
public class SeveralTasksWindowTests
{
    private static InMemorySnapshotStore Account()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("items", "a", """{"id":"a","content":"Ship it","project_id":"p1","child_order":1}""");
        store.PutResource("items", "b", """{"id":"b","content":"Something else","project_id":"p1","child_order":2}""");
        store.PutResource("items", "c", """{"id":"c","content":"Leave this one","project_id":"p1","child_order":3}""");
        return store;
    }

    /// <summary>The account, with a task that has a due date and one that repeats.</summary>
    private static InMemorySnapshotStore Repeating()
    {
        var store = Account();
        store.PutResource("items", "d", """{"id":"d","content":"Due once","project_id":"p1","child_order":4,"due":{"date":"2026-08-04","string":"4 Aug","is_recurring":false}}""");
        store.PutResource("items", "r", """{"id":"r","content":"Water plants","project_id":"p1","child_order":5,"due":{"date":"2026-08-03","string":"every monday","is_recurring":true}}""");
        return store;
    }

    /// <summary>A parent with two sub-tasks under it, and a task beside it.</summary>
    private static InMemorySnapshotStore Family()
    {
        var store = new InMemorySnapshotStore();
        store.PutResource("projects", "p1", """{"id":"p1","name":"Work","child_order":1}""");
        store.PutResource("items", "p", """{"id":"p","content":"Parent","project_id":"p1","child_order":1}""");
        store.PutResource("items", "c1", """{"id":"c1","content":"First under it","project_id":"p1","parent_id":"p","child_order":1}""");
        store.PutResource("items", "c2", """{"id":"c2","content":"Second under it","project_id":"p1","parent_id":"p","child_order":2}""");
        store.PutResource("items", "o", """{"id":"o","content":"Beside it","project_id":"p1","child_order":2}""");
        return store;
    }

    /// <summary>A window over the account, showing every task, with the given ones selected.</summary>
    private static MainForm Window(string name, out MainPresenter presenter, params string[] selected)
        => Window(name, Account(), out presenter, selected);

    /// <summary>A window over an account of the caller's, showing every task, with the given ones selected.</summary>
    private static MainForm Window(string name, InMemorySnapshotStore store, out MainPresenter presenter, params string[] selected)
    {
        var window = TestWindow.Build(name, store, out _, out presenter);
        TestWindow.ShowOffScreen(window);

        // The first sync waits for the window to be painted, and says it's synced when it's back. It
        // runs here, so it can't land on top of what a test is reading off the status line.
        Application.DoEvents();
        presenter.Select(ViewSelection.Of(SmartView.All));

        var outline = TestWindow.Find<OutlineView>(window);
        foreach (var id in selected)
        {
            outline.SelectedIndices.Add(outline.RowOf(id));
        }

        return window;
    }

    [WinFormsFact]
    public void Delete_takes_every_task_selected_and_one_undo_brings_them_all_back()
    {
        using var window = Window("several-delete.json", out var presenter, "a", "b");

        window.Run(AppCommand.Delete);
        Assert.Equal(["c"], presenter.Rows.Select(r => r.Id));

        window.Run(AppCommand.Undo);
        Assert.Equal(["Leave this one", "Ship it", "Something else"], presenter.Rows.Select(r => r.Content).Order());
    }

    [WinFormsFact]
    public void Redo_after_the_undo_deletes_them_all_again()
    {
        using var window = Window("several-redo.json", out var presenter, "a", "b");

        window.Run(AppCommand.Delete);
        window.Run(AppCommand.Undo);
        window.Run(AppCommand.Redo);

        Assert.Equal(["c"], presenter.Rows.Select(r => r.Id));
        Assert.False(presenter.CanRedo);
    }

    [WinFormsFact]
    public void Ticking_off_a_mix_ticks_off_the_open_ones_and_leaves_the_done_one_done()
    {
        // Kept on the list for a moment after it's ticked off, which is how a done task and an
        // open one come to be selected together.
        using var window = Window("several-mix.json", out var presenter);
        presenter.Complete("a");

        var outline = TestWindow.Find<OutlineView>(window);
        outline.SelectedIndices.Add(outline.RowOf("a"));
        outline.SelectedIndices.Add(outline.RowOf("b"));

        window.Run(AppCommand.ToggleComplete);

        Assert.True(presenter.Rows.Single(r => r.Id == "a").Completed);
        Assert.True(presenter.Rows.Single(r => r.Id == "b").Completed);
        Assert.False(presenter.Rows.Single(r => r.Id == "c").Completed);
    }

    [WinFormsFact]
    public void A_priority_goes_on_every_task_selected()
    {
        using var window = Window("several-priority.json", out var presenter, "a", "c");

        window.Run(AppCommand.Priority1);

        Assert.Equal(
            [("a", Priority.P1), ("b", Priority.P4), ("c", Priority.P1)],
            presenter.Rows.Select(r => (r.Id, r.Priority)).OrderBy(r => r.Id));
    }

    [WinFormsFact]
    public void A_command_for_one_task_says_to_pick_one_and_does_nothing()
    {
        using var window = Window("several-one-only.json", out var presenter, "a", "b");

        window.Run(AppCommand.Labels);

        Assert.Equal(Strings.OneTaskOnly, TestWindow.StatusLine(window).Text);
        Assert.All(presenter.Rows, r => Assert.Empty(r.Labels));
    }

    [WinFormsFact]
    public void A_day_off_the_schedule_menu_goes_on_every_task_selected()
    {
        using var window = Window("several-today.json", out var presenter, "a", "b");

        window.Run(AppCommand.DueToday);

        Assert.Equal(["a", "b"], presenter.Rows.Where(r => r.DueOn == presenter.Today).Select(r => r.Id).Order());
    }

    [WinFormsFact]
    public void The_due_date_asked_for_goes_on_every_task_selected()
    {
        using var window = Window("several-due.json", Repeating(), out var presenter, "a", "r");
        window.AskForDueOfSeveral = (_, _) => "11 Aug 2027";

        window.Run(AppCommand.Due);

        Assert.All(presenter.Rows.Where(r => r.Id is "a" or "r"), r => Assert.Equal(new DateOnly(2027, 8, 11), r.DueOn));
        Assert.True(presenter.Rows.Single(r => r.Id == "r").IsRecurring);
        Assert.Null(presenter.Rows.Single(r => r.Id == "b").DueOn);
    }

    [WinFormsFact]
    public void The_deadline_asked_for_goes_on_every_task_selected()
    {
        using var window = Window("several-deadline.json", out var presenter, "a", "b");
        window.AskForDeadlineOfSeveral = (_, _) => (true, new DateOnly(2027, 8, 11));

        window.Run(AppCommand.Deadline);

        Assert.Equal(["a", "b"], presenter.Rows.Where(r => r.DeadlineOn == new DateOnly(2027, 8, 11)).Select(r => r.Id).Order());
    }

    [WinFormsFact]
    public void A_deadline_dialog_cancelled_clears_nothing()
    {
        // Cancelled, it answers with no day, which is also what clearing one answers with.
        using var window = Window("several-deadline-cancel.json", out var presenter, "a", "b");
        presenter.SetDeadline("a", new DateOnly(2027, 8, 11));
        window.AskForDeadlineOfSeveral = (_, _) => (false, null);

        window.Run(AppCommand.Deadline);

        Assert.Equal(new DateOnly(2027, 8, 11), presenter.Rows.Single(r => r.Id == "a").DeadlineOn);
    }

    [WinFormsFact]
    public void The_due_date_dialog_opens_on_a_day_only_when_every_task_is_due_on_it()
    {
        using var window = Window("several-shared.json", Repeating(), out var presenter, "a", "r");
        var opened = new List<DateOnly?>();
        window.AskForDueOfSeveral = (_, day) =>
        {
            opened.Add(day);
            return null;
        };

        window.Run(AppCommand.Due);
        presenter.Reschedule("a", new DateOnly(2026, 8, 3));
        window.Run(AppCommand.Due);

        Assert.Equal([null, new DateOnly(2026, 8, 3)], opened);
    }

    [WinFormsFact]
    public void The_deadline_dialog_opens_on_a_day_only_when_every_task_has_it_as_a_deadline()
    {
        // Both are due on one day throughout, which isn't the day it's asked about.
        using var window = Window("several-shared-deadline.json", Repeating(), out var presenter, "d", "r");
        presenter.Reschedule(["d", "r"], new DateOnly(2026, 8, 3));
        var opened = new List<DateOnly?>();
        window.AskForDeadlineOfSeveral = (_, day) =>
        {
            opened.Add(day);
            return (false, null);
        };

        window.Run(AppCommand.Deadline);
        presenter.SetDeadline(["d", "r"], new DateOnly(2026, 8, 20));
        window.Run(AppCommand.Deadline);

        Assert.Equal([null, new DateOnly(2026, 8, 20)], opened);
    }

    [WinFormsTheory]
    [InlineData(AppCommand.Due)]
    [InlineData(AppCommand.DueToday)]
    [InlineData(AppCommand.DueNone)]
    [InlineData(AppCommand.Deadline)]
    public void Dates_asked_for_over_archived_tasks_alone_are_refused_before_anything_opens(AppCommand command)
    {
        using var window = Window("several-archived.json", out _);
        Archive(window, "x", "y");
        window.AskForDueOfSeveral = (_, _) => throw new InvalidOperationException("It asked.");
        window.AskForDeadlineOfSeveral = (_, _) => throw new InvalidOperationException("It asked.");

        window.Run(command);

        Assert.Equal(Strings.DatesCompletedRefused, TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void Archived_tasks_among_the_rest_are_left_out_of_the_dialog_and_said_to_be_left()
    {
        using var window = Window("several-part-archived.json", out var presenter, "a", "b");
        Archive(window, "x");
        IReadOnlyList<string>? about = null;
        window.AskForDueOfSeveral = (rows, _) =>
        {
            about = rows.Select(r => r.Id).ToList();
            return "11 Aug 2027";
        };

        window.Run(AppCommand.Due);

        Assert.Equal(["a", "b"], about);
        Assert.Equal(2, presenter.Rows.Count(r => r.DueOn == new DateOnly(2027, 8, 11)));
        Assert.Equal(Strings.DatesCompletedLeft, TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void One_task_left_once_the_archived_ones_are_out_is_asked_about_as_one()
    {
        using var window = Window("several-one-held.json", out var presenter, "a");
        Archive(window, "x");
        window.AskForDue = (_, _) => "11 Aug 2027";
        window.AskForDeadline = _ => (true, new DateOnly(2027, 8, 20));
        window.AskForDueOfSeveral = (_, _) => throw new InvalidOperationException("It asked about several.");
        window.AskForDeadlineOfSeveral = (_, _) => throw new InvalidOperationException("It asked about several.");

        window.Run(AppCommand.Due);
        Archive(window, "x");
        window.Run(AppCommand.Deadline);

        var row = presenter.Rows.Single(r => r.Id == "a");
        Assert.Equal(new DateOnly(2027, 8, 11), row.DueOn);
        Assert.Equal(new DateOnly(2027, 8, 20), row.DeadlineOn);
    }

    [WinFormsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Words_only_Todoist_can_read_are_asked_about_before_they_replace_a_repeat(bool yes)
    {
        using var window = Window("several-words.json", Repeating(), out var presenter, "d", "r");
        var asked = new List<string>();
        window.AskForDueOfSeveral = (_, _) => "jeden Montag";
        window.AskBeforeEndingRepeats = question =>
        {
            asked.Add(question);
            return yes;
        };

        window.Run(AppCommand.Due);

        Assert.Contains("replaces that task's repeat", Assert.Single(asked));
        Assert.Equal(yes ? 2 : 0, presenter.Rows.Count(r => r.Due == "jeden Montag"));
    }

    /// <summary>
    /// Puts completed tasks the account doesn't hold at the end of the outline and adds them to the
    /// selection, as ones fetched out of the archive would be.
    /// </summary>
    private static void Archive(MainForm window, params string[] ids)
    {
        var outline = TestWindow.Find<OutlineView>(window);
        outline.Rows =
        [
            .. outline.Rows.Where(r => !ids.Contains(r.Id)),
            .. ids.Select(id => new TaskRow(id, id, Priority.P4, "Work", "every day", [], IsRecurring: true, Completed: true)),
        ];

        foreach (var id in ids)
        {
            outline.SelectedIndices.Add(outline.RowOf(id));
        }
    }

    [WinFormsTheory]
    [InlineData(AppCommand.DueNone, true)]
    [InlineData(AppCommand.DueNone, false)]
    [InlineData(AppCommand.Due, true)]
    [InlineData(AppCommand.Due, false)]
    public void Clearing_asks_first_when_one_of_them_repeats(AppCommand command, bool yes)
    {
        using var window = Window("several-clear-repeat.json", Repeating(), out var presenter, "a", "d", "r");
        var asked = new List<string>();
        window.AskForDueOfSeveral = (_, _) => string.Empty;
        window.AskBeforeEndingRepeats = question =>
        {
            asked.Add(question);
            return yes;
        };

        window.Run(command);

        Assert.StartsWith("1 of the selected tasks repeats.", Assert.Single(asked));
        Assert.Equal(yes, presenter.Rows.Single(r => r.Id == "r").DueOn is null);
        Assert.Equal(yes, presenter.Rows.Single(r => r.Id == "d").DueOn is null);
    }

    [WinFormsFact]
    public void Clearing_asks_nothing_when_none_of_them_repeats()
    {
        using var window = Window("several-clear.json", Repeating(), out var presenter, "a", "d");
        window.AskBeforeEndingRepeats = _ => throw new InvalidOperationException("It asked.");

        window.Run(AppCommand.DueNone);

        Assert.Null(presenter.Rows.Single(r => r.Id == "d").DueOn);
    }

    [WinFormsFact]
    public void The_lists_own_rename_on_F2_is_turned_away_with_several_selected()
    {
        // The list starts an edit by itself on F2, on whichever row has the focus, without asking
        // the window's key table first.
        using var window = Window("several-rename.json", out _, "a", "b");
        var outline = TestWindow.Find<OutlineView>(window);

        outline.Items[outline.RowOf("a")].BeginEdit();
        Application.DoEvents();

        Assert.Equal(0, SendMessage(outline.Handle, LvmGetEditControl, 0, 0));
        Assert.Equal(Strings.OneTaskOnly, TestWindow.StatusLine(window).Text);
    }

    [WinFormsFact]
    public void A_rename_goes_to_the_row_its_box_is_over_rather_than_the_one_selected()
    {
        // The list's own F2 opens the box over whichever row has the focus, and Ctrl+click leaves
        // the focus on a task it's just let go of. What was typed over that one renamed the task
        // still selected.
        using var window = Window("several-rename-focus.json", out var presenter, "a");
        var outline = TestWindow.Find<OutlineView>(window);
        var other = outline.RowOf("b");
        outline.Items[other].Focused = true;

        outline.Items[other].BeginEdit();
        Application.DoEvents();
        var box = SendMessage(outline.Handle, LvmGetEditControl, 0, 0);
        Assert.NotEqual(0, box);

        SendMessage(box, WmSetText, 0, "Renamed");
        SendMessage(box, WmKeyDown, VkReturn, 0);
        Application.DoEvents();

        Assert.Equal("Renamed", presenter.Rows.Single(r => r.Id == "b").Content);
        Assert.Equal("Ship it", presenter.Rows.Single(r => r.Id == "a").Content);
    }

    [WinFormsFact]
    public void Several_folded_away_together_leave_the_task_they_were_folded_into_selected()
    {
        // With one selected, a fold that hid it moved the selection to where it went. With
        // several, the selection was left with nothing in it and the panel went blank.
        using var window = Window("several-fold.json", Family(), out _, "c1", "c2");
        var outline = TestWindow.Find<OutlineView>(window);

        window.Run(AppCommand.CollapseAll);

        Assert.Equal(["p"], outline.SelectedIds);
    }

    /// <summary>LVM_GETEDITCONTROL, which hands back the box a rename is being typed in.</summary>
    private const int LvmGetEditControl = 0x1000 + 24;

    private const int WmSetText = 0x000C;
    private const int WmKeyDown = 0x0100;
    private const int VkReturn = 0x0D;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, string lParam);

    [WinFormsFact]
    public void The_task_menu_over_several_offers_what_acts_on_several_and_greys_the_rest()
    {
        using var window = Window("several-menu.json", out _, "a", "b");
        var outline = TestWindow.Find<OutlineView>(window);

        Assert.True(window.OpenTaskMenu());

        var items = Every(outline.ContextMenuStrip!.Items).ToDictionary(i => i.Text ?? string.Empty);
        Assert.True(items["Delete"].Enabled);
        Assert.True(items["Complete"].Enabled);
        Assert.True(items[Strip(Presentation.Commands.StateOf(AppCommand.Due, CommandContext.Empty).Label)].Enabled);
        Assert.True(items[Strip(Presentation.Commands.StateOf(AppCommand.Deadline, CommandContext.Empty).Label)].Enabled);
        Assert.False(items["Rename"].Enabled);

        static string Strip(string label) => label.Replace("&", string.Empty);
    }

    [WinFormsFact]
    public void The_panel_says_how_many_are_selected()
    {
        using var window = Window("several-panel.json", out _, "a", "b", "c");

        Assert.Equal("3 tasks selected", TestWindow.Find<DetailHeader>(window).Subject);
    }

    /// <summary>Every entry in a menu, submenus included.</summary>
    private static IEnumerable<ToolStripMenuItem> Every(ToolStripItemCollection items)
    {
        foreach (var item in items.OfType<ToolStripMenuItem>())
        {
            yield return item;

            foreach (var child in Every(item.DropDownItems))
            {
                yield return child;
            }
        }
    }
}
