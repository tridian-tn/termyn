using System.Globalization;
using Termyn.Core.Settings;
using Termyn.Presentation;

namespace Termyn.App.Windows.Tests;

/// <summary>
/// The dialogs as they lay themselves out, checked without ever putting one on screen.
/// </summary>
public class DialogTests
{
    private static Theme AnyTheme => Theme.Resolve(ThemePreference.Light);

    private static SettingsForm NewSettings()
    {
        var form = new SettingsForm(new AppSettings(), AnyTheme);

        // Laid out on creation rather than on being shown, so what is measured below is what the
        // user would see.
        form.CreateControl();
        return form;
    }

    /// <summary>Every control in a window, and everything nested inside them.</summary>
    private static IEnumerable<Control> Every(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var nested in Every(child))
                yield return nested;
        }
    }

    // ---- The one-line prompt -------------------------------------------------------------------

    [WinFormsTheory]
    [InlineData("Buy milk", "Under: Buy milk")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void The_sub_task_prompt_names_its_parent_when_it_has_one(string? parent, string? expected)
    {
        // Blank as well as absent: a task with no content to show would give a line reading "Under:"
        // and nothing after it, which says less than saying nothing.
        Assert.Equal(expected, InputDialog.Under(parent));
    }

    [WinFormsFact]
    public void A_prompt_can_name_what_is_being_added_to()
    {
        // A sub-task is added from the palette and from a keystroke as well as from a menu opened
        // over the row, so which task is about to gain a child isn't always the one last looked at.
        using var dialog = InputDialog.Subtask("Buy milk");
        dialog.CreateControl();

        Assert.Contains(Every(dialog).OfType<Label>(), l => l.Text == "Under: Buy milk");
    }

    [WinFormsFact]
    public void An_ampersand_in_a_task_name_is_a_character_and_not_an_accelerator()
    {
        // What a task is called is the account's text. Left to WinForms defaults, "Books & Papers"
        // is drawn "Books Papers" with the P underlined — a name the user never gave it.
        using var dialog = InputDialog.Subtask("Books & Papers");
        dialog.CreateControl();

        var line = Every(dialog).OfType<Label>().Single(l => l.Text.StartsWith("Under:", StringComparison.Ordinal));

        Assert.Equal("Under: Books & Papers", line.Text);
        Assert.False(line.UseMnemonic, "the line would eat the ampersand");
    }

    [WinFormsFact]
    public void The_label_dialog_names_its_task_with_any_ampersand_in_it()
    {
        using var dialog = LabelPickerForm.For("Books & Papers", [], []);
        dialog.CreateControl();

        var heading = Every(dialog).OfType<Label>().Single(l => l.Text == "Books & Papers");

        Assert.False(heading.UseMnemonic, "the heading would eat the ampersand");
    }

    [WinFormsFact]
    public void Enter_in_the_label_name_box_adds_the_label_and_leaves_the_dialog_open()
    {
        // The accept button used to take the key before the box saw it, closing the dialog. Shown,
        // off the screen, since a box nobody has shown can't take the focus.
        using var dialog = LabelPickerForm.For("Ship it", ["home"], []);
        TestWindow.ShowOffScreen(dialog);

        Assert.True(dialog.EnterName("errands"));

        Assert.Equal(["errands"], dialog.Ticked);
        Assert.Equal(DialogResult.None, dialog.DialogResult);
    }

    [WinFormsFact]
    public void A_prompt_with_nothing_to_name_says_nothing()
    {
        // Every other caller has one thing it could be acting on and has already said so in the
        // title. An empty line there would be a gap the eye stops at.
        using var plain = new InputDialog("Rename", "New name:", "Work");
        using var named = InputDialog.Subtask("Buy milk");
        plain.CreateControl();
        named.CreateControl();

        Assert.Single(Every(plain).OfType<Label>());
        Assert.True(
            named.ClientSize.Height > plain.ClientSize.Height,
            "the named one should be taller by the line it carries");
    }

    [WinFormsFact]
    public void The_box_is_still_the_thing_to_type_in()
    {
        // The context line sits above the box, not in it. Typed over, it would be the sub-task's
        // own text — which is how a "New sub-task" called "Under: Buy milk" would get created.
        using var dialog = InputDialog.Subtask("Buy milk");
        dialog.CreateControl();

        var box = Assert.Single(Every(dialog).OfType<TextBox>());
        Assert.Equal(string.Empty, box.Text);

        // And below the line rather than behind it.
        var line = Every(dialog).OfType<Label>().Single(l => l.Text.StartsWith("Under:", StringComparison.Ordinal));
        Assert.True(box.Top >= line.Bottom, "the box should sit below the line naming the parent");
    }

    // ---- The command palette -------------------------------------------------------------------

    [WinFormsFact]
    public void The_command_palette_opens_with_the_caret_in_the_search_box()
    {
        // It opens to be typed at. With the focus on the results list instead, the first letters
        // went to that list's own type-ahead and never reached the query.
        using var palette = new CommandPaletteForm(_ => [], AnyTheme);

        Assert.IsType<TextBox>(palette.ActiveControl);
    }

    // ---- The move picker -----------------------------------------------------------------------

    private static readonly MoveDestination[] Places =
    [
        new(SidebarKind.Project, "work", "Work", "Work", 0),
        new(SidebarKind.Section, "admin", "Admin", "Work / Admin", 1, Here: true),
        new(SidebarKind.Project, "home", "Home", "Home", 0),
        new(SidebarKind.Section, "garden", "Garden", "Home / Garden", 1),
    ];

    private static MoveTaskForm NewPicker(string task = "Write it up", IReadOnlyList<MoveDestination>? places = null)
    {
        var form = new MoveTaskForm(task, places ?? Places, AnyTheme);
        form.CreateControl();
        return form;
    }

    private static Button MoveButton(Form form) => Every(form).OfType<Button>().Single(b => b.Text == "Move");

    [WinFormsFact]
    public void The_move_picker_opens_with_the_caret_in_the_box()
    {
        using var picker = NewPicker();

        Assert.IsType<TextBox>(picker.ActiveControl);
    }

    // Which place the picker rests on, browsing and searching, is MoveDestinations' to decide and
    // tested there. These two check the dialog selects what it's told, both ways, and greys Move
    // to match.

    [WinFormsFact]
    public void The_move_picker_opens_on_where_the_task_already_is_with_Move_greyed()
    {
        // Which says where that is, and means a bare Enter on opening sends the task nowhere.
        using var picker = NewPicker();

        Assert.Equal("admin", picker.Selected?.Id);
        Assert.False(picker.CanMove);
        Assert.False(MoveButton(picker).Enabled);
    }

    [WinFormsFact]
    public void Typing_picks_the_best_match_and_offers_the_move()
    {
        using var picker = NewPicker();

        Every(picker).OfType<TextBox>().Single().Text = "gard";

        Assert.Equal("garden", picker.Selected?.Id);
        Assert.True(MoveButton(picker).Enabled);
    }

    [WinFormsFact]
    public void The_move_picker_names_the_task_with_its_ampersands_intact()
    {
        using var picker = NewPicker("Books & Papers");

        var line = Every(picker).OfType<Label>().Single(l => l.Text == "Books & Papers");

        Assert.False(line.UseMnemonic, "the line would eat the ampersand");
    }

    [WinFormsFact]
    public void Nothing_in_the_move_picker_hangs_off_the_edge_or_sits_on_anything_else()
    {
        using var picker = NewPicker();

        var laid = Every(picker).Where(c => c.Parent == picker).ToList();

        Assert.All(laid, c => Assert.True(
            c.Right <= picker.ClientSize.Width && c.Bottom <= picker.ClientSize.Height,
            $"{c.GetType().Name} '{c.Text}' at {c.Bounds}"));

        var overlapping =
            from a in laid
            from b in laid
            where !ReferenceEquals(a, b) && a.Bounds.IntersectsWith(b.Bounds)
            select $"'{a.Text}' {a.Bounds} over '{b.Text}' {b.Bounds}";

        Assert.Empty(overlapping.ToList());
    }

    // ---- The settings dialog -------------------------------------------------------------------

    [WinFormsFact]
    public void No_setting_has_its_words_cut_off()
    {
        // Worth having, but it can only ever measure against the font this machine happens to run
        // — and the truncation it is named for showed up under a wider one than that. The test
        // below is the one that actually holds the layout to sizing itself.
        using var form = NewSettings();

        var clipped = Every(form)
            .Where(c => c is CheckBox or Button or Label)
            .Where(c => c.PreferredSize.Width > c.Width)
            .Select(c => $"{c.Text} needs {c.PreferredSize.Width} and has {c.Width}")
            .ToList();

        Assert.Empty(clipped);
    }

    [WinFormsFact]
    public void Every_modifier_is_named_in_full()
    {
        using var form = NewSettings();

        var boxes = Every(form).OfType<CheckBox>().Select(c => c.Text).ToList();

        Assert.Contains("Ctrl", boxes);
        Assert.Contains("Alt", boxes);
        Assert.Contains("Shift", boxes);
        Assert.Contains("Win", boxes);
    }

    [WinFormsFact]
    public void The_modifiers_size_themselves_to_their_own_text()
    {
        // Which is what stops the truncation coming back the next time the font changes.
        using var form = NewSettings();

        var modifiers = Every(form)
            .OfType<CheckBox>()
            .Where(c => c.Text is "Ctrl" or "Alt" or "Shift" or "Win")
            .ToList();

        Assert.Equal(4, modifiers.Count);
        Assert.All(modifiers, c => Assert.True(c.AutoSize, $"{c.Text} is sized by hand"));
    }

    [WinFormsFact]
    public void Nothing_hangs_off_the_edge_of_the_dialog()
    {
        using var form = NewSettings();

        var outside = Every(form)
            .Where(c => c.Parent == form)
            .Where(c => c.Right > form.ClientSize.Width || c.Bottom > form.ClientSize.Height)
            .Select(c => $"{c.GetType().Name} '{c.Text}' at {c.Bounds}")
            .ToList();

        Assert.Empty(outside);
    }

    [WinFormsFact]
    public void Nothing_in_the_dialog_sits_on_top_of_anything_else()
    {
        using var form = NewSettings();

        var laid = Every(form).Where(c => c.Parent == form).ToList();

        var overlapping =
            from a in laid
            from b in laid
            where !ReferenceEquals(a, b) && a.Bounds.IntersectsWith(b.Bounds)
            select $"'{a.Text}' {a.Bounds} over '{b.Text}' {b.Bounds}";

        Assert.Empty(overlapping.ToList());
    }

    [WinFormsFact]
    public void The_settings_choices_are_shown_in_the_catalogue_s_words()
    {
        // Read off the combo as it would draw each item, which is the only place the Format event
        // shows up — and it isn't raised at all unless formatting is switched on.
        using var form = NewSettings();
        var combos = Every(form).OfType<ComboBox>().ToList();
        var theme = combos.Single(c => c.Items.Contains(ThemePreference.Dark));
        var sync = combos.Single(c => c.Items.Contains(SyncMode.Manual));

        // Asked outright as well, since the English names happen to match the enum's, so the item
        // text alone would read the same with formatting off — and wrong in any other language.
        Assert.True(theme.FormattingEnabled && sync.FormattingEnabled);
        Assert.Equal(
            [Strings.ThemeSystem, Strings.ThemeLight, Strings.ThemeDark],
            theme.Items.Cast<object>().Select(theme.GetItemText));
        Assert.Equal(
            [Strings.SyncAutomatic, Strings.SyncManual],
            sync.Items.Cast<object>().Select(sync.GetItemText));
        Assert.Equal(ThemePreference.Light, Assert.IsType<ThemePreference>(theme.Items[1]));
    }

    [WinFormsFact]
    public void The_dialog_leaves_room_for_the_longest_thing_it_says()
    {
        // The line that appears when the chosen combination won't register is the widest text in
        // the window, and it is the one with least room to spare.
        using var form = NewSettings();

        var warning = Every(form).OfType<Label>().Single(l => l.Text.Length == 0);
        var longest = TextRenderer.MeasureText(
            string.Format(CultureInfo.CurrentCulture, Strings.SettingsHotkeyInvalid, HotkeyBinding.Default),
            form.Font);

        Assert.True(warning.Width >= longest.Width, $"the warning has {warning.Width} and needs {longest.Width}");
    }

    [WinFormsFact]
    public void The_warning_shows_for_exactly_the_combinations_the_binding_turns_down()
    {
        // Every combination of the four boxes, held to the binding's own answer rather than to a
        // copy of its rule. Saving one it turns down gets the default instead, so a warning that
        // disagreed would either cry wolf or let the hotkey be swapped without a word.
        using var form = NewSettings();
        var boxes = Every(form).OfType<CheckBox>().ToList();
        var warning = Every(form).OfType<Label>().Single(l => l.Text.Length == 0);

        boxes.Single(b => b.Text == "Global quick-add hotkey").Checked = true;
        var modifiers = new (string Box, HotkeyModifiers Flag)[]
        {
            ("Ctrl", HotkeyModifiers.Control),
            ("Alt", HotkeyModifiers.Alt),
            ("Shift", HotkeyModifiers.Shift),
            ("Win", HotkeyModifiers.Meta),
        };

        for (var combination = 0; combination < 1 << modifiers.Length; combination++)
        {
            var chosen = HotkeyModifiers.None;
            for (var i = 0; i < modifiers.Length; i++)
            {
                var ticked = (combination & (1 << i)) != 0;
                boxes.Single(b => b.Text == modifiers[i].Box).Checked = ticked;
                if (ticked)
                    chosen |= modifiers[i].Flag;
            }

            var turnedDown = !new HotkeyBinding(chosen, HotkeyBinding.Default.Key).IsValid;
            Assert.True(turnedDown == warning.Text.Length > 0, $"{chosen}: warning {(warning.Text.Length > 0 ? "shown" : "not shown")}");
        }
    }

    [WinFormsFact]
    public void The_warning_stays_when_the_hotkey_is_switched_off()
    {
        // Save swaps a combination the binding turns down for the default whether the hotkey is on
        // or not, so switching it off mustn't hide that. It used to, and the swap then went unsaid.
        using var form = NewSettings();
        var boxes = Every(form).OfType<CheckBox>().ToList();
        var warning = Every(form).OfType<Label>().Single(l => l.Text.Length == 0);

        foreach (var box in boxes.Where(b => b.Text is "Ctrl" or "Alt" or "Win"))
            box.Checked = false;
        Assert.NotEmpty(warning.Text);

        boxes.Single(b => b.Text == "Global quick-add hotkey").Checked = false;

        Assert.NotEmpty(warning.Text);
    }

    [WinFormsFact]
    public void Save_keeps_a_combination_that_registers_and_swaps_one_that_wont_for_the_default()
    {
        using var form = NewSettings();
        var boxes = Every(form).OfType<CheckBox>().ToList();

        boxes.Single(b => b.Text == "Shift").Checked = true;
        Assert.Equal("Ctrl+Alt+Shift+A", form.Apply(new AppSettings()).Hotkey);

        // Shift and a letter would take that letter from every other application.
        foreach (var box in boxes.Where(b => b.Text is "Ctrl" or "Alt" or "Win"))
            box.Checked = false;
        Assert.Equal(HotkeyBinding.Default.ToString(), form.Apply(new AppSettings()).Hotkey);
    }

    [WinFormsFact]
    public void The_priority_tooltip_box_opens_as_saved_and_saves_as_ticked()
    {
        using var form = new SettingsForm(new AppSettings { ShowPriorityTips = false }, AnyTheme);
        form.CreateControl();

        var box = Every(form).OfType<CheckBox>().Single(b => b.Text == "Show a tooltip on priority dots");
        Assert.False(box.Checked);

        box.Checked = true;
        Assert.True(form.Apply(new AppSettings { ShowPriorityTips = false }).ShowPriorityTips);

        box.Checked = false;
        Assert.False(form.Apply(new AppSettings()).ShowPriorityTips);
    }

    [WinFormsFact]
    public void The_priority_number_box_opens_as_saved_and_saves_as_ticked()
    {
        using var form = new SettingsForm(new AppSettings { ShowPriorityNumbers = true }, AnyTheme);
        form.CreateControl();

        var box = Every(form).OfType<CheckBox>().Single(b => b.Text == "Show the priority number next to the dot");
        Assert.True(box.Checked);

        box.Checked = false;
        Assert.False(form.Apply(new AppSettings { ShowPriorityNumbers = true }).ShowPriorityNumbers);

        box.Checked = true;
        Assert.True(form.Apply(new AppSettings()).ShowPriorityNumbers);
    }

    [WinFormsFact]
    public void The_show_after_downloading_box_opens_as_saved_and_saves_as_ticked()
    {
        using var form = new SettingsForm(new AppSettings { ShowAfterDownloading = false }, AnyTheme);
        form.CreateControl();

        var box = Every(form).OfType<CheckBox>().Single(b => b.Text == "Show attachments after downloading");
        Assert.False(box.Checked);

        box.Checked = true;
        Assert.True(form.Apply(new AppSettings { ShowAfterDownloading = false }).ShowAfterDownloading);

        box.Checked = false;
        Assert.False(form.Apply(new AppSettings()).ShowAfterDownloading);
    }

    [WinFormsTheory]
    [InlineData(0, "0 files removed")]
    [InlineData(1, "1 file removed")]
    [InlineData(2, "2 files removed")]
    public void Clearing_the_downloads_says_how_many_files_went(int removed, string expected)
    {
        // Shown, since a button on a form that isn't takes no clicks.
        using var form = new SettingsForm(new AppSettings(), AnyTheme) { ClearDownloads = () => removed };
        TestWindow.ShowOffScreen(form);

        var button = Every(form).OfType<Button>().Single(b => b.Text == "Clear downloaded files");
        button.PerformClick();

        Assert.Equal(expected, button.Text);
    }

    [WinFormsFact]
    public void The_history_gives_each_time_the_way_the_region_writes_one()
    {
        var was = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var at = new DateTime(2026, 10, 5, 14, 30, 0, DateTimeKind.Local);

            Assert.Equal("2:30 PM   Completed “Buy milk”", HistoryForm.Line(new HistoryEntry(at, "Completed “Buy milk”")));
        }
        finally
        {
            CultureInfo.CurrentCulture = was;
        }
    }
}
