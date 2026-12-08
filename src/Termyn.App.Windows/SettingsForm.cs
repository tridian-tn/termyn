using System.Globalization;
using Termyn.Core.Settings;
using Termyn.Presentation;

// Both namespaces have a Label, and in a form file the control is what it should mean.
using Label = System.Windows.Forms.Label;

namespace Termyn.App.Windows;

/// <summary>
/// The settings dialog: hotkey, theme, sync cadence, what Termyn does at login and on close, whether
/// the priority dots have tooltips and numbers, and what happens to downloaded attachments.
/// </summary>
/// <remarks>
/// Laid out in code like the rest of the windows here, so there is no designer file to keep in step
/// and no generated partial to read past.
/// </remarks>
internal sealed class SettingsForm : Form
{
    private readonly CheckBox _hotkeyEnabled;
    private readonly CheckBox _ctrl;
    private readonly CheckBox _alt;
    private readonly CheckBox _shift;
    private readonly CheckBox _win;
    private readonly ComboBox _key;
    private readonly ComboBox _theme;
    private readonly ComboBox _syncMode;
    private readonly NumericUpDown _interval;
    private readonly CheckBox _launchAtLogin;
    private readonly CheckBox _closeToTray;
    private readonly CheckBox _priorityTips;
    private readonly CheckBox _priorityNumbers;
    private readonly CheckBox _showDownloads;
    private readonly NumericUpDown _cacheMb;
    private readonly NumericUpDown _cacheDays;
    private readonly Button _clearDownloads;
    private readonly Label _warning;

    /// <summary>Internal rather than private so a test can lay one out without a screen to show it on.</summary>
    internal SettingsForm(AppSettings settings, Theme theme)
    {
        Text = Strings.SettingsTitle;
        Icon = AppIcon.Window;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(Width_, 596);

        var binding = settings.HotkeyBinding;

        _hotkeyEnabled = Check(Strings.SettingsHotkey, settings.HotkeyEnabled, 16);
        _ctrl = Modifier(Strings.SettingsKeyCtrl, binding.Modifiers.HasFlag(HotkeyModifiers.Control));
        _alt = Modifier(Strings.SettingsKeyAlt, binding.Modifiers.HasFlag(HotkeyModifiers.Alt));
        _shift = Modifier(Strings.SettingsKeyShift, binding.Modifiers.HasFlag(HotkeyModifiers.Shift));
        _win = Modifier(Strings.SettingsKeyWin, binding.Modifiers.HasFlag(HotkeyModifiers.Meta));

        _key = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 110,
            Margin = new Padding(8, 0, 0, 0),
        };
        foreach (var name in HotkeyBinding.AllowedKeys)
            _key.Items.Add(name);
        _key.SelectedItem = binding.Key;
        if (_key.SelectedIndex < 0)
            _key.SelectedIndex = 0;

        // Flowed rather than placed. The four boxes were positioned and sized to the pixel, which
        // held only for the font they were measured against — under anything wider "Shift" and
        // "Win" lost their last letters. Sized to their own text now, and laid end to end, so the
        // row comes out right whatever the font or the scaling.
        var modifiers = new FlowLayoutPanel
        {
            Location = new Point(38, 46),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = Padding.Empty,
        };
        modifiers.Controls.AddRange([_ctrl, _alt, _shift, _win, _key]);

        _warning = new Label
        {
            Location = new Point(16, 88),
            Size = new Size(Width_ - 32, 22),
            ForeColor = theme.Accent,
        };

        _theme = Choice(typeof(ThemePreference), settings.Theme, 134);
        _syncMode = Choice(typeof(SyncMode), settings.SyncMode, 178);

        _interval = new NumericUpDown
        {
            Location = new Point(CaptionWidth + 24, 222),
            Size = new Size(100, 26),
            Minimum = AppSettings.MinSyncIntervalSeconds,
            Maximum = AppSettings.MaxSyncIntervalSeconds,
            Value = settings.ClampedInterval,
        };

        _launchAtLogin = Check(Strings.SettingsLaunchAtLogin, settings.LaunchAtLogin, 268);

        _closeToTray = Check(Strings.SettingsCloseToTray, settings.CloseToTray, 300);

        _priorityTips = Check(Strings.SettingsPriorityTips, settings.ShowPriorityTips, 332);

        _priorityNumbers = Check(Strings.SettingsPriorityNumbers, settings.ShowPriorityNumbers, 364);

        _showDownloads = Check(Strings.SettingsShowAfterDownloading, settings.ShowAfterDownloading, 396);

        _cacheMb = new NumericUpDown
        {
            Location = new Point(CaptionWidth + 24, 428),
            Size = new Size(100, 26),
            Minimum = AppSettings.MinAttachmentCacheMb,
            Maximum = AppSettings.MaxAttachmentCacheMb,
            Value = settings.ClampedCacheMb,
        };

        _cacheDays = new NumericUpDown
        {
            Location = new Point(CaptionWidth + 24, 462),
            Size = new Size(100, 26),
            Minimum = AppSettings.MinAttachmentCacheDays,
            Maximum = AppSettings.MaxAttachmentCacheDays,
            Value = settings.ClampedCacheDays,
        };

        // Deliberately immediate rather than saved with the rest: it isn't a preference, it's an
        // action, and nothing in the cache is authoritative so there is nothing to confirm.
        _clearDownloads = new Button
        {
            Text = Strings.SettingsClearDownloads,
            Location = new Point(CaptionWidth + 24, 496),
            Size = new Size(200, 30),
        };
        _clearDownloads.Click += (_, _) =>
        {
            var removed = ClearDownloads?.Invoke() ?? 0;
            _clearDownloads.Text = Plurals.Format(Strings.ResourceManager, nameof(Strings.SettingsFilesRemoved_Other), removed);
            _clearDownloads.Enabled = false;
        };

        var ok = new Button { Text = Strings.ButtonSave, DialogResult = DialogResult.OK, Location = new Point(Width_ - 216, 544), Size = new Size(96, 32) };
        var cancel = new Button { Text = Strings.ButtonCancel, DialogResult = DialogResult.Cancel, Location = new Point(Width_ - 112, 544), Size = new Size(96, 32) };

        AcceptButton = ok;
        CancelButton = cancel;

        Controls.AddRange(
        [
            _hotkeyEnabled, modifiers, _warning,
            Caption(Strings.SettingsTheme, 138), _theme,
            Caption(Strings.SettingsBackgroundSync, 182), _syncMode,
            Caption(Strings.SettingsSyncInterval, 226), _interval,
            _launchAtLogin, _closeToTray, _priorityTips, _priorityNumbers, _showDownloads,
            Caption(Strings.SettingsDownloadsSize, 432), _cacheMb,
            Caption(Strings.SettingsDownloadsAge, 466), _cacheDays,
            _clearDownloads,
            ok, cancel,
        ]);

        _hotkeyEnabled.CheckedChanged += (_, _) => Sync();
        _syncMode.SelectedIndexChanged += (_, _) => Sync();
        // Everything the binding is made from, so the warning is asked again whenever its answer
        // could change — not only when one of the modifiers today's rule happens to look at does.
        foreach (var box in new[] { _ctrl, _alt, _shift, _win })
            box.CheckedChanged += (_, _) => Sync();
        _key.SelectedIndexChanged += (_, _) => Sync();

        theme.Apply(this);
        _warning.ForeColor = theme.Accent;
        Sync();
    }

    /// <summary>Shows the dialog and returns the amended settings, or null if cancelled.</summary>
    /// <remarks>
    /// Whether launch-at-login can actually be set is the platform layer's to know, and it says so by
    /// refusing — the caller reports that rather than the dialog second-guessing it here.
    /// </remarks>
    /// <param name="clearDownloads">Empties the download cache, returning how many files went</param>
    public static AppSettings? Edit(IWin32Window owner, AppSettings settings, Theme theme, Func<int>? clearDownloads = null)
    {
        using var form = new SettingsForm(settings, theme) { ClearDownloads = clearDownloads };
        return form.ShowDialog(owner) == DialogResult.OK ? form.Apply(settings) : null;
    }

    /// <summary>
    /// The settings as the dialog has them, which is what Save hands back.
    /// </summary>
    /// <remarks>Internal so a test can see what Save would write without showing the dialog.</remarks>
    /// <param name="settings">The settings the dialog was opened on</param>
    /// <returns>Those settings, amended with whatever the dialog now says</returns>
    internal AppSettings Apply(AppSettings settings) => settings with
    {
        Hotkey = Binding().ToString(),
        HotkeyEnabled = _hotkeyEnabled.Checked,
        Theme = (ThemePreference)_theme.SelectedItem!,
        SyncMode = (SyncMode)_syncMode.SelectedItem!,
        SyncIntervalSeconds = (int)_interval.Value,
        LaunchAtLogin = _launchAtLogin.Checked,
        CloseToTray = _closeToTray.Checked,
        ShowPriorityTips = _priorityTips.Checked,
        ShowPriorityNumbers = _priorityNumbers.Checked,
        ShowAfterDownloading = _showDownloads.Checked,
        AttachmentCacheMb = (int)_cacheMb.Value,
        AttachmentCacheDays = (int)_cacheDays.Value,
    };

    /// <summary>
    /// Empties the download cache, returning how many files went.
    /// </summary>
    /// <remarks>
    /// Supplied by the caller because the cache is the app's, not the dialog's. Unset leaves the
    /// button reporting nothing removed, which is what a dialog opened without one should say.
    /// </remarks>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<int>? ClearDownloads { get; set; }

    /// <summary>
    /// The combination to save.
    /// </summary>
    /// <remarks>
    /// Saving an unregistrable combination would leave the hotkey silently dead; the default is
    /// better than that, and the warning says so before Save is pressed.
    /// </remarks>
    private HotkeyBinding Binding() => Chosen() is { IsValid: true } chosen ? chosen : HotkeyBinding.Default;

    /// <summary>The combination the boxes and the key say, whether or not it would register.</summary>
    private HotkeyBinding Chosen()
    {
        var modifiers = HotkeyModifiers.None;
        if (_ctrl.Checked) modifiers |= HotkeyModifiers.Control;
        if (_alt.Checked) modifiers |= HotkeyModifiers.Alt;
        if (_shift.Checked) modifiers |= HotkeyModifiers.Shift;
        if (_win.Checked) modifiers |= HotkeyModifiers.Meta;

        return new HotkeyBinding(modifiers, (string)_key.SelectedItem!);
    }

    /// <summary>Keeps the dialog honest about what is in effect and what won't be accepted.</summary>
    private void Sync()
    {
        var on = _hotkeyEnabled.Checked;
        foreach (var control in new Control[] { _ctrl, _alt, _shift, _win, _key })
            control.Enabled = on;

        _interval.Enabled = (SyncMode)_syncMode.SelectedItem! == SyncMode.Automatic;

        // Asked of the binding and said in its words, so the warning can't disagree with what Binding
        // does on Save. Shown whether the hotkey is on or not: Save swaps the combination for the
        // default either way, and switching the hotkey off shouldn't hide that it's about to.
        _warning.Text = !Chosen().IsValid
            ? string.Format(CultureInfo.CurrentCulture, Strings.SettingsHotkeyInvalid, HotkeyBinding.Default)
            : string.Empty;
    }

    /// <summary>How wide the dialog is, which the things laid out in it are measured against.</summary>
    private const int Width_ = 560;

    /// <summary>Room for a caption before the control it labels.</summary>
    private const int CaptionWidth = 176;

    // Everything below sizes itself to its own text. Only where a control sits is decided here;
    // how much room its words need is the framework's to work out, and it doesn't get that wrong.

    private static CheckBox Check(string text, bool value, int top)
        => new() { Text = text, Checked = value, Location = new Point(16, top), AutoSize = true };

    /// <summary>A modifier box, whose place is the flow row's to decide rather than ours.</summary>
    private static CheckBox Modifier(string text, bool value)
        => new() { Text = text, Checked = value, AutoSize = true, Margin = new Padding(0, 5, 16, 3) };

    private static Label Caption(string text, int top)
        => new() { Text = text, Location = new Point(16, top), Size = new Size(CaptionWidth, 22), AutoEllipsis = true };

    private static ComboBox Choice(Type enumType, object selected, int top)
    {
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(CaptionWidth + 24, top),
            Size = new Size(200, 26),
        };
        foreach (var value in Enum.GetValues(enumType))
            combo.Items.Add(value);

        // The items stay the enum values, so what's picked is read back as one; only what's shown
        // for each is the catalogue's. Format is only raised with formatting switched on.
        combo.FormattingEnabled = true;
        combo.Format += (_, e) => e.Value = e.ListItem is Enum value ? ChoiceName(value) : e.Value;
        combo.SelectedItem = selected;
        return combo;
    }

    /// <summary>
    /// What a choice in one of the drop-downs is called on screen.
    /// </summary>
    /// <param name="value">A theme or a sync mode</param>
    /// <returns>Its name in the user's language</returns>
    internal static string ChoiceName(Enum value) => value switch
    {
        ThemePreference.System => Strings.ThemeSystem,
        ThemePreference.Light => Strings.ThemeLight,
        ThemePreference.Dark => Strings.ThemeDark,
        SyncMode.Automatic => Strings.SyncAutomatic,
        SyncMode.Manual => Strings.SyncManual,
        _ => value.ToString(),
    };
}
