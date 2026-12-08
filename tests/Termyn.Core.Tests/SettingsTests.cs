using System.Text.Json.Nodes;
using Termyn.Core.Attachments;
using Termyn.Core.Model;
using Termyn.Core.Settings;
using Termyn.Core.Sync;

namespace Termyn.Core.Tests;

public class HotkeyBindingTests
{
    [Theory]
    [InlineData("Ctrl+Alt+A", HotkeyModifiers.Control | HotkeyModifiers.Alt, "A")]
    [InlineData("ctrl+alt+a", HotkeyModifiers.Control | HotkeyModifiers.Alt, "A")]
    [InlineData(" Control + Shift + F5 ", HotkeyModifiers.Control | HotkeyModifiers.Shift, "F5")]
    [InlineData("Win+Space", HotkeyModifiers.Meta, "SPACE")]
    public void Reads_a_written_binding(string text, HotkeyModifiers modifiers, string key)
    {
        Assert.True(HotkeyBinding.TryParse(text, out var binding));
        Assert.Equal(modifiers, binding.Modifiers);
        Assert.Equal(key, binding.Key);
    }

    [Theory]
    [InlineData("A")]                 // no modifier at all
    [InlineData("Shift+A")]           // shift alone is just typing
    [InlineData("Ctrl+Alt")]          // modifiers with nothing to press
    [InlineData("Ctrl+A+B")]          // two keys is two combinations
    [InlineData("Ctrl+F13")]          // outside the offered set
    [InlineData("")]
    [InlineData(null)]
    public void Refuses_a_binding_the_desktop_could_not_take(string? text)
    {
        Assert.False(HotkeyBinding.TryParse(text, out _));
        Assert.Equal(HotkeyBinding.Default, HotkeyBinding.ParseOrDefault(text));
    }

    [Fact]
    public void Round_trips_through_its_written_form()
    {
        var binding = new HotkeyBinding(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "K");

        Assert.Equal("Ctrl+Alt+Shift+K", binding.ToString());
        Assert.True(HotkeyBinding.TryParse(binding.ToString(), out var reread));
        Assert.Equal(binding, reread);
    }

    [Fact]
    public void The_default_is_the_combination_the_spec_names()
        => Assert.Equal("Ctrl+Alt+A", HotkeyBinding.Default.ToString());
}

public class ThemePaletteTests
{
    [Theory]
    [InlineData(ThemePreference.Light, true, false)]
    [InlineData(ThemePreference.Light, false, false)]
    [InlineData(ThemePreference.Dark, true, true)]
    [InlineData(ThemePreference.Dark, false, true)]
    public void A_chosen_theme_ignores_what_the_desktop_prefers(ThemePreference preference, bool systemLight, bool expectDark)
        => Assert.Equal(expectDark, ThemePalette.For(preference, systemLight).IsDark);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Following_the_system_takes_its_answer(bool systemLight, bool expectDark)
        => Assert.Equal(expectDark, ThemePalette.For(ThemePreference.System, systemLight).IsDark);

    [Fact]
    public void Priority_colours_are_shared_by_both_themes()
    {
        // They match Todoist's, so a task reads the same here as in the web app — and the same in
        // dark as in light, which is why they don't hang off a palette.
        Assert.Equal("#E4483A", ThemePalette.ForPriority(Priority.P1).ToString());
        Assert.Equal("#9AA0AB", ThemePalette.ForPriority(Priority.P4).ToString());
    }

    [Fact]
    public void The_accent_is_amber_on_slate()
    {
        Assert.Equal("#F2A03C", ThemePalette.Dark.Accent.ToString());
        Assert.Equal("#16181D", ThemePalette.Dark.Background.ToString());
        Assert.Equal("#C77D1E", ThemePalette.Light.Accent.ToString());
    }

    [Fact]
    public void Text_on_the_accent_is_white_in_the_light_theme_and_the_background_in_the_dark()
    {
        Assert.Equal("#FFFFFF", ThemePalette.Light.OnAccent.ToString());
        Assert.Equal(ThemePalette.Dark.Background, ThemePalette.Dark.OnAccent);
    }

    [Fact]
    public void An_unfocused_selection_is_the_accent_mostly_faded_into_the_background()
    {
        // The colours the window drew before this moved out of it, so moving it changed nothing.
        Assert.Equal("#F0DFCA", ThemePalette.Light.Unfocused.ToString());
        Assert.Equal("#463624", ThemePalette.Dark.Unfocused.ToString());
    }

    [Fact]
    public void A_blend_runs_from_one_colour_to_the_other()
    {
        var from = Rgb.Parse("#000000");
        var to = Rgb.Parse("#FF8040");

        Assert.Equal(from, ThemePalette.Blend(from, to, 0));
        Assert.Equal(to, ThemePalette.Blend(from, to, 1));
        Assert.Equal("#804020", ThemePalette.Blend(from, to, 0.5).ToString());
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    [InlineData(double.NaN)]
    public void A_blend_past_either_end_is_refused_rather_than_wrapped(double amount)
    {
        // A byte past 255 comes back round from 0: black to white at 1.5 would have been grey.
        Assert.Throws<ArgumentOutOfRangeException>(() => ThemePalette.Blend(Rgb.Parse("#000000"), Rgb.Parse("#FFFFFF"), amount));
    }
}

public class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("termyn-settings").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Config => Path.Combine(_dir, "config.json");

    [Fact]
    public void With_no_file_at_all_the_defaults_apply()
    {
        var settings = new SettingsStore(Config).Load();

        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal("Ctrl+Alt+A", settings.Hotkey);
        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal(SyncMode.Automatic, settings.SyncMode);
        Assert.True(settings.CloseToTray);
        Assert.False(settings.LaunchAtLogin);
        Assert.True(settings.ShowPriorityTips);
        Assert.False(settings.ShowPriorityNumbers);
        Assert.True(settings.ShowAfterDownloading);
    }

    [Fact]
    public void Saved_settings_come_back()
    {
        var store = new SettingsStore(Config);
        store.Save(new AppSettings
        {
            Hotkey = "Ctrl+Shift+Q",
            Theme = ThemePreference.Dark,
            SyncMode = SyncMode.Manual,
            SyncIntervalSeconds = 90,
            LaunchAtLogin = true,
            View = new ViewState { SelectedKey = "project:p1", SidebarWidth = 300, CollapsedKeys = ["Projects"] },
        });

        var reread = new SettingsStore(Config).Load();

        Assert.Equal("Ctrl+Shift+Q", reread.Hotkey);
        Assert.Equal(ThemePreference.Dark, reread.Theme);
        Assert.Equal(SyncMode.Manual, reread.SyncMode);
        Assert.Equal(90, reread.SyncIntervalSeconds);
        Assert.True(reread.LaunchAtLogin);
        Assert.Equal("project:p1", reread.View.SelectedKey);
        Assert.Equal(300, reread.View.SidebarWidth);
        Assert.Equal(["Projects"], reread.View.CollapsedKeys);
    }

    [Fact]
    public void How_the_description_panel_was_left_comes_back()
    {
        // Written by the serialiser and read by hand, so a field added to one and not the other is
        // a setting that saves and never loads.
        var store = new SettingsStore(Config);
        store.Save(new AppSettings
        {
            View = new ViewState
            {
                ShowDescription = true,
                DescriptionHeight = 240,
            },
        });

        var reread = new SettingsStore(Config).Load().View;

        Assert.True(reread.ShowDescription);
        Assert.Equal(240, reread.DescriptionHeight);
    }

    [Fact]
    public void A_file_with_no_sizes_in_it_leaves_them_to_the_window()
    {
        // Unset rather than a figure in pixels, which can't be right at every display scale. The
        // window works them out for the screen it opens on.
        File.WriteAllText(Config, """{ "schemaVersion": 1, "view": { "selectedKey": "Today" } }""");

        var view = new SettingsStore(Config).Load().View;

        Assert.Null(view.WindowWidth);
        Assert.Null(view.WindowHeight);
        Assert.Null(view.SidebarWidth);
        Assert.Null(view.DescriptionHeight);
        Assert.Empty(view.ColumnWidths);
    }

    [Fact]
    public void A_column_width_that_isn_t_one_is_left_out()
    {
        // A column at nothing has no edge left to drag it back out by, and the list takes a
        // negative width as an instruction to size the column itself.
        File.WriteAllText(Config, """
            { "schemaVersion": 1,
              "view": { "columnWidths": { "Content": "wide", "Due": 0, "Labels": -2, "project": 150 } } }
            """);

        var widths = new SettingsStore(Config).Load().View.ColumnWidths;

        Assert.Equal(new KeyValuePair<string, int>("project", 150), Assert.Single(widths));
    }

    [Fact]
    public void The_download_caps_become_the_bytes_and_age_the_cache_sweeps_against()
    {
        var saved = new AppSettings { AttachmentCacheMb = 64, AttachmentCacheDays = 3 };

        Assert.Equal(64L * 1024 * 1024, saved.AttachmentCache.MaxBytes);
        Assert.Equal(TimeSpan.FromDays(3), saved.AttachmentCache.MaxAge);
    }

    [Fact]
    public void A_nonsense_download_cap_is_held_to_something_workable()
    {
        // Hand-edited, or written by a version that meant something else by it. Nought megabytes
        // would sweep every file the moment it arrived, which reads as downloads being broken.
        var saved = new AppSettings { AttachmentCacheMb = 0, AttachmentCacheDays = -5 };

        Assert.True(saved.AttachmentCache.MaxBytes > 0);
        Assert.True(saved.AttachmentCache.MaxAge > TimeSpan.Zero);
    }

    [Fact]
    public void A_hand_edited_download_cap_too_big_for_the_dialog_is_held_to_its_ceiling()
    {
        // A million days counts back past the year one, so the sweep on the way up threw and the
        // app wouldn't start until the file was fixed by hand.
        File.WriteAllText(Config, """{ "schemaVersion": 1, "attachmentCacheMb": 99999999, "attachmentCacheDays": 1000000 }""");
        var downloads = Directory.CreateDirectory(Path.Combine(_dir, "downloads")).FullName;

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(AppSettings.MaxAttachmentCacheMb, settings.ClampedCacheMb);
        Assert.Equal(AppSettings.MaxAttachmentCacheDays, settings.ClampedCacheDays);
        Assert.Equal(0, new AttachmentCache(downloads, settings.AttachmentCache).Sweep());
    }

    [Fact]
    public void A_download_cap_in_the_file_that_is_not_a_whole_number_reads_as_the_default()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "attachmentCacheMb": "lots", "attachmentCacheDays": 2.5 }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(256, settings.AttachmentCacheMb);
        Assert.Equal(14, settings.AttachmentCacheDays);
    }

    [Fact]
    public void A_config_from_before_downloads_existed_gets_the_defaults()
    {
        // Every existing user's file. It has no such keys in it, and must read as the settings it
        // does have rather than as nought of everything it doesn't.
        File.WriteAllText(Config, """{ "schemaVersion": 1, "theme": "Dark" }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(ThemePreference.Dark, settings.Theme);
        Assert.Equal(256, settings.AttachmentCacheMb);
        Assert.Equal(14, settings.AttachmentCacheDays);
    }

    [Fact]
    public void Grouping_by_section_comes_back_after_a_restart()
    {
        var store = new SettingsStore(Config);
        store.Save(new AppSettings { View = new ViewState { GroupBySection = true } });

        Assert.Contains("\"groupBySection\": true", File.ReadAllText(Config), StringComparison.Ordinal);
        Assert.True(new SettingsStore(Config).Load().View.GroupBySection);
    }

    [Fact]
    public void Grouping_by_section_starts_off_and_counts_towards_a_changed_view()
    {
        // Off, so a project looks as it always has until somebody asks otherwise.
        Assert.False(new ViewState().GroupBySection);
        Assert.NotEqual(new ViewState(), new ViewState { GroupBySection = true });
        Assert.NotEqual(new ViewState().GetHashCode(), new ViewState { GroupBySection = true }.GetHashCode());
    }

    [Fact]
    public void Signing_out_keeps_grouping_by_section()
    {
        // How somebody likes a list laid out isn't the account's, so the next one gets it too.
        Assert.True(new ViewState { GroupBySection = true }.WithoutAccount().GroupBySection);
    }

    [Fact]
    public void A_view_ungrouped_stays_ungrouped_after_a_restart()
    {
        // Saved over a file that already groups both views, by a store that read it, as the app
        // does from one start to the next.
        File.WriteAllText(Config, """{"view":{"groupedViews":{"project:p":"Priority","label:Phone":"Due"},"unknownKey":1}}""");
        var store = new SettingsStore(Config);
        var loaded = store.Load();

        store.Save(loaded with { View = loaded.View with { GroupedViews = new Dictionary<string, string> { ["project:p"] = "Priority" } } });

        Assert.Equal(
            new Dictionary<string, string> { ["project:p"] = "Priority" },
            new SettingsStore(Config).Load().View.GroupedViews);

        // Merging is still what everything else in the view gets.
        Assert.Contains("\"unknownKey\"", File.ReadAllText(Config), StringComparison.Ordinal);
    }

    [Fact]
    public void Signing_out_takes_every_grouping_out_of_the_file()
    {
        File.WriteAllText(Config, """{"view":{"groupedViews":{"project:p":"Priority"}}}""");
        var store = new SettingsStore(Config);
        var loaded = store.Load();

        store.Save(loaded with { View = loaded.View.WithoutAccount() });

        Assert.Empty(new SettingsStore(Config).Load().View.GroupedViews);
    }

    [Fact]
    public void Each_views_grouping_comes_back_after_a_restart()
    {
        var store = new SettingsStore(Config);
        store.Save(new AppSettings
        {
            View = new ViewState { GroupedViews = new Dictionary<string, string> { ["project:p"] = "Priority", ["label:Phone"] = "Due" } },
        });

        Assert.Contains("\"groupedViews\"", File.ReadAllText(Config), StringComparison.Ordinal);
        Assert.Equal(
            new Dictionary<string, string> { ["project:p"] = "Priority", ["label:Phone"] = "Due" },
            new SettingsStore(Config).Load().View.GroupedViews);
    }

    [Fact]
    public void A_grouping_that_is_not_a_name_is_left_out_and_the_rest_kept()
    {
        File.WriteAllText(Config, """{"view":{"groupedViews":{"project:p":"Labels","project:q":3,"project:r":"","project:s":null}}}""");

        Assert.Equal(
            new Dictionary<string, string> { ["project:p"] = "Labels" },
            new SettingsStore(Config).Load().View.GroupedViews);
    }

    [Fact]
    public void Views_are_matched_exactly_so_labels_differing_by_case_keep_their_own()
    {
        File.WriteAllText(Config, """{"view":{"groupedViews":{"label:home":"Priority","label:Home":"Due"}}}""");

        var grouped = new SettingsStore(Config).Load().View.GroupedViews;

        Assert.Equal("Priority", grouped["label:home"]);
        Assert.Equal("Due", grouped["label:Home"]);
    }

    [Fact]
    public void Groupings_count_towards_a_changed_view_whatever_order_they_are_in()
    {
        var one = new ViewState { GroupedViews = new Dictionary<string, string> { ["a"] = "Priority", ["b"] = "Due" } };
        var same = new ViewState { GroupedViews = new Dictionary<string, string> { ["b"] = "due", ["a"] = "Priority" } };
        var other = new ViewState { GroupedViews = new Dictionary<string, string> { ["a"] = "Labels", ["b"] = "Due" } };

        Assert.Equal(one, same);
        Assert.Equal(one.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(one, other);
        Assert.NotEqual(new ViewState(), one);
    }

    [Fact]
    public void Signing_out_forgets_each_views_grouping()
    {
        // The views are the account's projects and labels, which mean nothing to the next one.
        var view = new ViewState { GroupedViews = new Dictionary<string, string> { ["project:p"] = "Priority" } };

        Assert.Empty(view.WithoutAccount().GroupedViews);
    }

    [Fact]
    public void The_views_showing_sub_tasks_come_back_after_a_restart()
    {
        // Saved over a file that already has two, by a store that read it, as the app does from one
        // start to the next. The one turned off mustn't come back.
        File.WriteAllText(Config, """{"view":{"subtaskViews":["label:Phone","filter:f"]}}""");
        var store = new SettingsStore(Config);
        var loaded = store.Load();
        Assert.Equal(["label:Phone", "filter:f"], loaded.View.SubtaskViews);

        store.Save(loaded with { View = loaded.View with { SubtaskViews = ["label:Phone"] } });

        Assert.Equal(["label:Phone"], new SettingsStore(Config).Load().View.SubtaskViews);
    }

    [Fact]
    public void The_views_showing_sub_tasks_count_towards_a_changed_view_whatever_order_they_are_in()
    {
        var one = new ViewState { SubtaskViews = ["a", "b"] };
        var same = new ViewState { SubtaskViews = ["b", "a"] };

        Assert.Equal(one, same);
        Assert.Equal(one.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(one, new ViewState { SubtaskViews = ["a", "c"] });
        Assert.NotEqual(new ViewState(), one);
    }

    [Fact]
    public void Signing_out_forgets_which_views_show_sub_tasks()
        => Assert.Empty(new ViewState { SubtaskViews = ["label:Phone"] }.WithoutAccount().SubtaskViews);

    [Fact]
    public void The_description_panel_starts_closed()
    {
        // One more thing on screen for someone who doesn't use descriptions, so it is asked for
        // rather than arrived at.
        Assert.False(new ViewState().ShowDescription);
    }

    [Fact]
    public void Signing_out_forgets_where_the_account_was_left_but_not_where_the_window_was()
    {
        var view = new ViewState
        {
            SelectedKey = "label:followup",
            CollapsedKeys = ["header:Projects", "project:p1"],
            CollapsedTasks = ["t1", "t2"],
            SidebarWidth = 300,
            ShowDescription = true,
            DescriptionHeight = 240,
            WindowX = 40,
            WindowY = 60,
            WindowWidth = 1600,
            WindowHeight = 900,
            Maximized = true,
        };

        var forgotten = view.WithoutAccount();

        Assert.Equal(
            view with { SelectedKey = null, CollapsedKeys = [], CollapsedTasks = [] },
            forgotten);
        Assert.Null(forgotten.SelectedKey);
        Assert.Empty(forgotten.CollapsedKeys);
        Assert.Empty(forgotten.CollapsedTasks);
    }

    [Fact]
    public void A_config_from_when_the_description_panel_was_split_still_loads()
    {
        // The panel used to be two panes down a splitter, and wrote a flag and a width for the
        // second of them. Both are gone, and a file still carrying them is a file every existing
        // user has — so it has to read as the settings it does still have rather than as a fault.
        File.WriteAllText(Config, """
            { "schemaVersion": 1,
              "view": { "showDescription": true, "descriptionHeight": 240,
                        "showPreview": false, "previewWidth": 400 } }
            """);

        var view = new SettingsStore(Config).Load().View;

        Assert.True(view.ShowDescription);
        Assert.Equal(240, view.DescriptionHeight);
    }

    [Fact]
    public void The_keys_the_split_description_panel_wrote_are_kept_rather_than_dropped()
    {
        // Unknown keys survive a write, and these are now unknown. Kept for the same reason any
        // other unrecognised key is: this build is not the only thing that has ever written here,
        // and a downgrade shouldn't come back to a file we quietly stripped.
        File.WriteAllText(Config, """
            { "schemaVersion": 1, "view": { "showPreview": false, "previewWidth": 400 } }
            """);

        var store = new SettingsStore(Config);
        store.Save(store.Load() with { Theme = ThemePreference.Dark });

        var written = JsonNode.Parse(File.ReadAllText(Config))!["view"]!;

        Assert.Equal(400, written["previewWidth"]!.GetValue<int>());
        Assert.False(written["showPreview"]!.GetValue<bool>());
    }

    [Fact]
    public void Enums_are_written_as_names_so_the_file_can_be_hand_read()
    {
        new SettingsStore(Config).Save(new AppSettings { Theme = ThemePreference.Dark });

        Assert.Contains("\"Dark\"", File.ReadAllText(Config));
    }

    [Fact]
    public void Keys_this_version_does_not_know_survive_a_save()
    {
        File.WriteAllText(Config, """
        {
          "schemaVersion": 1,
          "theme": "Light",
          "somethingLater": { "nested": 7 },
          "view": { "selectedKey": "Today", "laterViewKey": "kept" }
        }
        """);

        var store = new SettingsStore(Config);
        var settings = store.Load();
        store.Save(settings with { Theme = ThemePreference.Dark });

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal("Dark", written["theme"]!.ToString());
        Assert.Equal(7, written["somethingLater"]!["nested"]!.GetValue<int>());
        Assert.Equal("kept", written["view"]!["laterViewKey"]!.ToString());
    }

    [Fact]
    public void A_file_from_a_later_version_keeps_its_version_number()
    {
        // Stamping our own number on it would tell that later version its migrations had already run.
        File.WriteAllText(Config, """{ "schemaVersion": 99, "theme": "Light" }""");

        var store = new SettingsStore(Config);
        store.Save(store.Load());

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal(99, written["schemaVersion"]!.GetValue<int>());
    }

    [Fact]
    public void A_file_predating_the_version_marker_is_brought_forward()
    {
        File.WriteAllText(Config, """{ "theme": "Dark" }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal(ThemePreference.Dark, settings.Theme);
    }

    [Fact]
    public void An_unreadable_file_is_moved_aside_rather_than_overwritten()
    {
        File.WriteAllText(Config, "{ this is not json");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(new AppSettings(), settings);
        Assert.Equal("{ this is not json", File.ReadAllText(Config + ".bad"));
    }

    [Fact]
    public void A_value_of_the_wrong_shape_falls_back_without_losing_the_file()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "syncIntervalSeconds": "forty-five", "mine": 1 }""");

        var store = new SettingsStore(Config);
        var settings = store.Load();
        Assert.Equal(45, settings.SyncIntervalSeconds); // the default, since the file's value is unusable

        store.Save(settings);
        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal(1, written["mine"]!.GetValue<int>());
    }

    [Fact]
    public void One_unreadable_value_costs_that_field_and_no_other()
    {
        File.WriteAllText(Config, """
        { "schemaVersion": 1, "theme": "Dark", "hotkey": "Ctrl+Shift+Q", "closeToTray": false,
          "syncIntervalSeconds": "forty-five", "view": { "sidebarWidth": 333 } }
        """);

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(45, settings.SyncIntervalSeconds); // the bad one falls back
        Assert.Equal(ThemePreference.Dark, settings.Theme);
        Assert.Equal("Ctrl+Shift+Q", settings.Hotkey);
        Assert.False(settings.CloseToTray);
        Assert.Equal(333, settings.View.SidebarWidth);
    }

    [Fact]
    public void An_enum_name_a_later_version_added_costs_only_that_setting()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "theme": "Neon", "hotkey": "Ctrl+Shift+Q" }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal("Ctrl+Shift+Q", settings.Hotkey);
    }

    [Fact]
    public void A_later_version_survives_a_save_of_settings_that_did_not_come_from_it()
    {
        // The version is taken from the file, not from the record being saved: a caller that hands
        // over settings it built rather than ones it loaded would otherwise stamp a later version's
        // file down to ours, and that version would then re-run migrations over its own shape.
        File.WriteAllText(Config, """{ "schemaVersion": 99, "theme": "Light", "mine": 1 }""");

        var store = new SettingsStore(Config);
        store.Load();
        Assert.True(store.Save(new AppSettings { Theme = ThemePreference.Dark }));

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal(99, written["schemaVersion"]!.GetValue<int>());
        Assert.Equal("Dark", written["theme"]!.ToString());
        Assert.Equal(1, written["mine"]!.GetValue<int>());
    }

    [Fact]
    public void A_later_version_with_an_unreadable_value_still_keeps_its_version()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 99, "syncIntervalSeconds": "forty-five", "mine": 1 }""");

        var store = new SettingsStore(Config);
        Assert.True(store.Save(store.Load()));

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal(99, written["schemaVersion"]!.GetValue<int>());
        Assert.Equal(1, written["mine"]!.GetValue<int>());
    }

    [Fact]
    public void Derived_values_are_not_written_to_the_file()
    {
        // They can't be read back, so a user editing them in the documented config file would be
        // editing something with no effect — and they contradict the real settings once either moves.
        new SettingsStore(Config).Save(new AppSettings { SyncMode = SyncMode.Manual });

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Null(written["hotkeyBinding"]);
        Assert.Null(written["cadence"]);
        Assert.Null(written["clampedInterval"]);
    }

    [Fact]
    public void The_hotkey_is_written_so_a_person_can_read_it()
    {
        new SettingsStore(Config).Save(new AppSettings());

        Assert.Contains("\"hotkey\": \"Ctrl+Alt+A\"", File.ReadAllText(Config));
    }

    [Fact]
    public void A_file_that_could_not_be_read_is_never_overwritten_with_defaults()
    {
        // A transient lock at startup would otherwise reset theme, hotkey, cadence and geometry on
        // the next window close, which saves unconditionally.
        File.WriteAllText(Config, """{ "schemaVersion": 1, "theme": "Dark", "syncIntervalSeconds": 120 }""");

        var store = new SettingsStore(Config);
        using (File.Open(Config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(new AppSettings(), store.Load());
        }

        // The lock has gone by the time the save comes — a transient lock at startup, and the save
        // that every window close performs. Only the store's own memory of having failed to read
        // stands between that and the user's whole config being replaced with defaults.
        Assert.False(store.Save(new AppSettings()));

        var reread = new SettingsStore(Config).Load();
        Assert.Equal(ThemePreference.Dark, reread.Theme);
        Assert.Equal(120, reread.SyncIntervalSeconds);
    }

    [Fact]
    public void A_save_that_cannot_be_written_says_so_and_leaves_no_temp_file()
    {
        // A directory where the file should be, rather than a read-only file. Marking the file
        // read-only stops Windows replacing it and not macOS or Linux, where a rename over a file
        // asks the directory and not the file. A directory in the way refuses the move on every
        // one of them, after the temp file has been written, which is the case this is about.
        var store = new SettingsStore(Config);
        Assert.True(store.Save(new AppSettings()));
        File.Delete(Config);
        Directory.CreateDirectory(Config);
        File.WriteAllText(Path.Combine(Config, "occupied.txt"), "in the way");

        Assert.False(store.Save(new AppSettings { Hotkey = "Ctrl+Shift+Q" }));
        Assert.False(File.Exists(Config + ".tmp"));
    }

    [Fact]
    public void Valid_json_that_is_not_an_object_is_moved_aside()
    {
        File.WriteAllText(Config, "[]");

        Assert.Equal(new AppSettings(), new SettingsStore(Config).Load());
        Assert.Equal("[]", File.ReadAllText(Config + ".bad"));
    }

    [Fact]
    public void Every_field_survives_a_round_trip()
    {
        var store = new SettingsStore(Config);
        var settings = new AppSettings
        {
            Hotkey = "Ctrl+Shift+Q",
            HotkeyEnabled = false,
            Theme = ThemePreference.Light,
            SyncMode = SyncMode.Manual,
            AttachmentCacheMb = 64,
            AttachmentCacheDays = 3,
            SyncIntervalSeconds = 120,
            LaunchAtLogin = true,
            CloseToTray = false,
            ShowPriorityTips = false,
            ShowPriorityNumbers = true,
            ShowAfterDownloading = false,
            View = new ViewState
            {
                SelectedKey = "project:p1",
                CollapsedKeys = ["Projects", "Labels"],
                CollapsedTasks = ["t1", "t2"],
                SidebarWidth = 300,
                ShowDescription = true,
                DescriptionHeight = 240,
                WindowX = -1200,
                WindowY = 40,
                WindowWidth = 1600,
                WindowHeight = 900,
                Maximized = true,
                ColumnWidths = new Dictionary<string, int> { ["Content"] = 300, ["Labels"] = 175 },
            },
        };

        store.Save(settings);
        var reread = new SettingsStore(Config).Load();

        Assert.Equal(settings, reread);
    }

    [Fact]
    public void A_non_ascii_selection_survives_a_round_trip()
    {
        var store = new SettingsStore(Config);
        store.Save(new AppSettings { View = new ViewState { SelectedKey = "project:日本語" } });

        Assert.Equal("project:日本語", new SettingsStore(Config).Load().View.SelectedKey);
    }

    [Fact]
    public void A_numeric_enum_value_is_refused_rather_than_becoming_one_the_enum_lacks()
    {
        // Enum.TryParse takes "3" happily and hands back (ThemePreference)3, which the settings
        // dialog can't show and then throws on, and which is written back as a bare number this
        // reader can't read.
        File.WriteAllText(Config, """{ "schemaVersion": 1, "theme": "3", "syncMode": "7" }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(ThemePreference.System, settings.Theme);
        Assert.Equal(SyncMode.Automatic, settings.SyncMode);
    }

    [Fact]
    public void A_hand_edited_key_is_read_whatever_its_capitalisation()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "Theme": "Dark", "Hotkey": "Ctrl+Shift+Q" }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(ThemePreference.Dark, settings.Theme);
        Assert.Equal("Ctrl+Shift+Q", settings.Hotkey);
    }

    [Fact]
    public void Saving_does_not_leave_two_spellings_of_one_key()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "Theme": "Dark" }""");

        var store = new SettingsStore(Config);
        store.Save(store.Load());

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Null(written["Theme"]);
        Assert.Equal("Dark", written["theme"]!.ToString());
    }

    [Fact]
    public void A_nested_key_is_read_whatever_its_capitalisation_too()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "View": { "SidebarWidth": 333, "SelectedKey": "project:p1" } }""");

        var settings = new SettingsStore(Config).Load();

        Assert.Equal(333, settings.View.SidebarWidth);
        Assert.Equal("project:p1", settings.View.SelectedKey);
    }

    [Theory]
    [InlineData("99.0")]
    [InlineData("\"99\"")]
    [InlineData("2147483648")]
    public void A_version_this_build_cannot_read_is_left_exactly_as_it_is(string version)
    {
        // Stamping our own number over it would tell whichever version wrote it that its migrations
        // had already run — the one thing the marker exists to prevent.
        File.WriteAllText(Config, $$"""{ "schemaVersion": {{version}}, "mine": 1 }""");

        var store = new SettingsStore(Config);
        store.Save(store.Load());

        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal(version, written["schemaVersion"]!.ToJsonString());
        Assert.Equal(1, written["mine"]!.GetValue<int>());
    }

    [Fact]
    public void A_reload_after_a_locked_read_can_save_again_once_the_file_has_gone()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "theme": "Dark" }""");
        var store = new SettingsStore(Config);

        using (File.Open(Config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.Load();
        }

        File.Delete(Config);
        store.Load();

        // "We couldn't read it" must not outlive the file it was about.
        Assert.True(store.Save(new AppSettings { Theme = ThemePreference.Light }));
        Assert.Equal(ThemePreference.Light, new SettingsStore(Config).Load().Theme);
    }

    [Fact]
    public void A_first_run_is_told_apart_from_a_later_one()
    {
        // What lets the app adopt the machine's own launch-at-login state on a first run instead of
        // asserting its default over whatever the installer just wrote.
        var store = new SettingsStore(Config);

        store.Load();
        Assert.Equal(SettingsOrigin.Defaults, store.Origin);

        store.Save(new AppSettings());
        store.Load();
        Assert.Equal(SettingsOrigin.File, store.Origin);
    }

    [Fact]
    public void A_file_moved_aside_leaves_no_file_behind_it()
    {
        // Unparseable, so it is renamed — and from that point there genuinely is no settings file,
        // which is what stops a typo in one field being read as a decision about anything else.
        File.WriteAllText(Config, """{ "theme": "Dark", this is not json""");

        var store = new SettingsStore(Config);
        store.Load();

        Assert.Equal(SettingsOrigin.Defaults, store.Origin);

        // The name of this test, actually asserted: the file is gone from where it was, its contents
        // are recoverable beside it, and the store will write again because there is nothing to lose.
        Assert.False(File.Exists(Config));
        Assert.Contains("this is not json", File.ReadAllText(Config + ".bad"));

        Assert.True(store.Save(new AppSettings { Theme = ThemePreference.Dark }));
        Assert.Equal(ThemePreference.Dark, new SettingsStore(Config).Load().Theme);
    }

    [Fact]
    public void A_file_we_could_not_even_move_aside_is_left_exactly_as_it_was()
    {
        // The half that matters most: if the rename fails the original is still sitting there full
        // of the user's settings, and calling that a first run invites the caller to save defaults
        // straight over it — losing the very thing moving it aside was meant to preserve.
        File.WriteAllText(Config, """{ "theme": "Dark", this is not json""");
        Directory.CreateDirectory(Config + ".bad");
        File.WriteAllText(Path.Combine(Config + ".bad", "occupied.txt"), "in the way");

        var store = new SettingsStore(Config);
        store.Load();

        Assert.Equal(SettingsOrigin.Unreadable, store.Origin);
        Assert.False(store.Save(new AppSettings()));
        Assert.Contains("this is not json", File.ReadAllText(Config));
    }

    [Fact]
    public void A_file_that_is_there_but_locked_is_unreadable_rather_than_absent()
    {
        // The distinction that lets a caller tell "the user has no settings" from "the user has
        // settings we could not read" — opposite answers for anything acting on them.
        File.WriteAllText(Config, """{ "schemaVersion": 1, "theme": "Dark" }""");

        var store = new SettingsStore(Config);
        using (File.Open(Config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.Load();
        }

        Assert.Equal(SettingsOrigin.Unreadable, store.Origin);
    }

    [Fact]
    public void A_half_written_file_is_never_left_behind()
    {
        var store = new SettingsStore(Config);
        store.Save(new AppSettings());

        Assert.False(File.Exists(Config + ".tmp"));
    }

    [Fact]
    public void The_directory_is_created_if_it_is_not_there_yet()
    {
        var nested = Path.Combine(_dir, "deeper", "config.json");

        new SettingsStore(nested).Save(new AppSettings());

        Assert.True(File.Exists(nested));
    }

    // ---- Which columns show ------------------------------------------------------------------------

    [Fact]
    public void A_file_from_before_columns_could_be_chosen_says_nothing_about_them()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "view": { "columnWidths": { "Content": 300 } } }""");

        Assert.Empty(new SettingsStore(Config).Load().View.ShownColumns);
    }

    [Fact]
    public void Which_columns_show_comes_back_from_the_file()
    {
        var store = new SettingsStore(Config);
        store.Save(new AppSettings { View = new ViewState { ShownColumns = new Dictionary<string, bool> { ["Section"] = true, ["Labels"] = false } } });

        Assert.Equal(
            new Dictionary<string, bool> { ["Section"] = true, ["Labels"] = false },
            new SettingsStore(Config).Load().View.ShownColumns);
    }

    [Fact]
    public void A_shown_column_that_isn_t_a_yes_or_a_no_is_left_out()
    {
        File.WriteAllText(Config, """{ "schemaVersion": 1, "view": { "shownColumns": { "Section": "yes", "Due": 1, "Created": true } } }""");

        Assert.Equal(new KeyValuePair<string, bool>("Created", true), Assert.Single(new SettingsStore(Config).Load().View.ShownColumns));
    }

    [Fact]
    public void A_width_taken_out_of_the_widths_stays_out_after_a_restart()
    {
        // Resetting the columns forgets a hidden column's width. Merged into the file, the old one
        // would come back on the next start.
        File.WriteAllText(Config, """{"view":{"columnWidths":{"Content":300,"Section":140},"unknownKey":1}}""");
        var store = new SettingsStore(Config);
        var loaded = store.Load();

        store.Save(loaded with { View = loaded.View with { ColumnWidths = new Dictionary<string, int> { ["Content"] = 320 } } });

        Assert.Equal(new Dictionary<string, int> { ["Content"] = 320 }, new SettingsStore(Config).Load().View.ColumnWidths);
        Assert.Contains("\"unknownKey\"", File.ReadAllText(Config), StringComparison.Ordinal);
    }

    [Fact]
    public void A_shown_column_from_a_later_version_stays_in_the_file()
    {
        // This version saves only the columns it knows of, so one a later version added is kept
        // because the shown columns are merged into the file rather than written whole.
        File.WriteAllText(Config, """{"view":{"shownColumns":{"Assignee":true,"Section":false}}}""");
        var store = new SettingsStore(Config);
        var loaded = store.Load();

        store.Save(loaded with { View = loaded.View with { ShownColumns = new Dictionary<string, bool> { ["Section"] = true } } });

        Assert.Equal(
            new Dictionary<string, bool> { ["Assignee"] = true, ["Section"] = true },
            new SettingsStore(Config).Load().View.ShownColumns);
    }

    [Fact]
    public void Signing_out_keeps_the_columns()
    {
        // How somebody likes the list laid out belongs to the machine, not the account.
        var view = new ViewState { ShownColumns = new Dictionary<string, bool> { ["Section"] = true } };

        Assert.Equal(view.ShownColumns, view.WithoutAccount().ShownColumns);
    }
}

public class AppSettingsTests
{
    [Theory]
    [InlineData(1, AppSettings.MinSyncIntervalSeconds)]
    [InlineData(0, AppSettings.MinSyncIntervalSeconds)]
    [InlineData(-30, AppSettings.MinSyncIntervalSeconds)]
    [InlineData(45, 45)]
    [InlineData(9999, AppSettings.MaxSyncIntervalSeconds)]
    public void The_interval_is_held_inside_the_range_the_spec_allows(int stored, int expected)
        => Assert.Equal(expected, new AppSettings { SyncIntervalSeconds = stored }.ClampedInterval);

    [Fact]
    public void Manual_mode_turns_the_timer_off_but_keeps_the_write_debounce()
    {
        var cadence = new AppSettings { SyncMode = SyncMode.Manual }.Cadence;

        Assert.Equal(Timeout.InfiniteTimeSpan, cadence.Interval);
        Assert.Equal(SyncCadence.Default.WriteDebounce, cadence.WriteDebounce);
    }

    [Fact]
    public void Automatic_mode_polls_at_the_clamped_interval()
        => Assert.Equal(TimeSpan.FromSeconds(300), new AppSettings { SyncIntervalSeconds = 100000 }.Cadence.Interval);

    [Fact]
    public void View_states_differing_only_in_a_column_s_width_are_different()
    {
        // The comparison is what the round trip through the file is checked with, so a field it
        // left out would come back from the file unchecked.
        var narrow = new ViewState { ColumnWidths = new Dictionary<string, int> { ["Content"] = 300 } };
        var wide = new ViewState { ColumnWidths = new Dictionary<string, int> { ["Content"] = 360 } };
        var same = new ViewState { ColumnWidths = new Dictionary<string, int> { ["Content"] = 300 } };

        Assert.NotEqual(narrow, wide);
        Assert.Equal(narrow, same);
        Assert.Equal(narrow.GetHashCode(), same.GetHashCode());
    }

    [Fact]
    public void Column_names_are_compared_however_they_re_cased_and_the_same_way_round_either_way()
    {
        // The file is read ignoring case and a state made in code isn't, so a comparison that went
        // by either side's own rules answered differently depending on which side asked.
        var made = new ViewState { ColumnWidths = new Dictionary<string, int> { ["Content"] = 300 } };
        var read = new ViewState
        {
            ColumnWidths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["content"] = 300 },
        };

        Assert.True(made.Equals(read));
        Assert.True(read.Equals(made));
        Assert.Equal(made.GetHashCode(), read.GetHashCode());
    }

    [Fact]
    public void View_states_differing_only_in_a_column_shown_are_different()
    {
        var shown = new ViewState { ShownColumns = new Dictionary<string, bool> { ["Section"] = true } };
        var hidden = new ViewState { ShownColumns = new Dictionary<string, bool> { ["Section"] = false } };
        var read = new ViewState
        {
            ShownColumns = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["section"] = true },
        };

        Assert.NotEqual(shown, hidden);
        Assert.True(shown.Equals(read));
        Assert.True(read.Equals(shown));
        Assert.Equal(shown.GetHashCode(), read.GetHashCode());
    }

    [Fact]
    public void A_hand_edited_hotkey_that_cannot_be_registered_falls_back_to_the_default()
        => Assert.Equal(HotkeyBinding.Default, new AppSettings { Hotkey = "Shift+A" }.HotkeyBinding);
}
