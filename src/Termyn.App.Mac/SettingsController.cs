using CoreGraphics;
using ObjCRuntime;
using Termyn.Core.Settings;

namespace Termyn.App.Mac;

/// <summary>
/// The Settings window: the Mac's standard one, a toolbar of panes over the one chosen.
/// </summary>
/// <remarks>
/// One pane so far, Sync. The rest of what the Windows dialog holds belongs to things the Mac
/// doesn't have yet — the quick-add hotkey, launch at login and the menu-bar item (#276), and the
/// attachment cache (#273) — and their panes come with them. The theme follows the system.
///
/// As on any Mac, a change is kept as it's made, with no Save to press: each one goes straight to
/// the settings file. The sync loop reads its cadence when it starts, so a change to it takes
/// effect next time, as it does on Windows, and the pane says so.
/// </remarks>
internal sealed class SettingsController : NSWindowController
{
    public SettingsController(Func<AppSettings> current, Func<AppSettings, bool> save)
        : base(new NSWindow(
            new CGRect(0, 0, 460, 200),
            NSWindowStyle.Titled | NSWindowStyle.Closable,
            NSBackingStore.Buffered,
            deferCreation: false))
    {
        Sync = new SyncPane(current, save);

        var tabs = new NSTabViewController { TabStyle = NSTabViewControllerTabStyle.Toolbar };
        // The view controller set on the item rather than passed to it, which would take it as the
        // item's identifier and leave it with no view to show.
        tabs.AddTabViewItem(new NSTabViewItem
        {
            ViewController = Sync,
            Label = Strings.SettingsSync,
            Image = NSImage.GetSystemSymbol("arrow.triangle.2.circlepath", Strings.SettingsSync)!,
        });

        Window.Title = Strings.SettingsTitle;
        Window.ReleaseWhenClosed(false);
        Window.ContentViewController = tabs;
        Window.Center();
    }

    /// <summary>The Sync pane, for a test.</summary>
    internal SyncPane Sync { get; }

    /// <summary>
    /// How often Termyn syncs: on a timer and after each change, or only after a change and when
    /// asked; and how long the timer is.
    /// </summary>
    internal sealed class SyncPane(Func<AppSettings> current, Func<AppSettings, bool> save) : NSViewController
    {
        private readonly NSPopUpButton _mode = new();
        private readonly NSTextField _interval = new() { Alignment = NSTextAlignment.Right };
        private readonly NSStepper _stepper = new()
        {
            MinValue = AppSettings.MinSyncIntervalSeconds,
            MaxValue = AppSettings.MaxSyncIntervalSeconds,
            Increment = 5,
            ValueWraps = false,
        };

        private readonly NSTextField _note = NSTextField.CreateWrappingLabel(Strings.SyncAtNextStart);

        /// <summary>What the pane says under the settings, for a test.</summary>
        internal string Note => _note.StringValue;

        /// <summary>The box the interval is typed in, for a test.</summary>
        internal NSTextField IntervalField => _interval;

        public override void LoadView()
        {
            _mode.AddItems([Strings.SyncAutomatically, Strings.SyncManually]);
            _mode.Target = this;
            _mode.Action = new Selector("modeChosen:");

            _interval.Formatter = new NSNumberFormatter
            {
                Minimum = AppSettings.MinSyncIntervalSeconds,
                Maximum = AppSettings.MaxSyncIntervalSeconds,
                AllowsFloats = false,
            };
            _interval.Target = this;
            _interval.Action = new Selector("intervalTyped:");

            // When the typing ends however it ends, not on Return alone: clicking the stepper or
            // closing the window after typing 60 left the old interval saved, with nothing said.
            _interval.Cell.SetSendsActionOnEndEditing(true);
            _stepper.Target = this;
            _stepper.Action = new Selector("intervalStepped:");

            _note.TextColor = NSColor.SecondaryLabel;

            var every = NSStackView.FromViews([_interval, _stepper, NSTextField.CreateLabel(Strings.SyncSeconds)]);
            every.Spacing = 6;

            var grid = NSGridView.Create(
            [
                [NSTextField.CreateLabel(Strings.SettingsSyncLabel), _mode],
                [NSTextField.CreateLabel(Strings.SyncEvery), every],
            ]);
            grid.RowSpacing = 10;
            grid.ColumnSpacing = 8;

            var stack = NSStackView.FromViews([grid, _note]);
            stack.Orientation = NSUserInterfaceLayoutOrientation.Vertical;
            stack.Alignment = NSLayoutAttribute.Leading;
            stack.Spacing = 16;
            stack.EdgeInsets = new NSEdgeInsets(20, 24, 20, 24);

            NSLayoutConstraint.ActivateConstraints(
            [
                _interval.WidthAnchor.ConstraintEqualTo(56),
                _note.WidthAnchor.ConstraintEqualTo(400),
            ]);

            View = stack;
            Show(current());
        }

        /// <summary>Syncs on a timer, or only after a change and when asked.</summary>
        internal void ChooseMode(SyncMode mode) => Keep(current() with { SyncMode = mode });

        /// <summary>Sets how long the timer is, held within what Todoist will take.</summary>
        internal void ChooseInterval(int seconds)
            => Keep(current() with { SyncIntervalSeconds = Math.Clamp(seconds, AppSettings.MinSyncIntervalSeconds, AppSettings.MaxSyncIntervalSeconds) });

        [Export("modeChosen:")]
        private void ModeChosen(NSObject sender)
            => ChooseMode(_mode.IndexOfSelectedItem == 1 ? SyncMode.Manual : SyncMode.Automatic);

        [Export("intervalTyped:")]
        private void IntervalTyped(NSObject sender) => ChooseInterval(_interval.IntValue);

        [Export("intervalStepped:")]
        private void IntervalStepped(NSObject sender) => ChooseInterval(_stepper.IntValue);

        /// <summary>Saves a change as it's made, and says when it couldn't be.</summary>
        private void Keep(AppSettings changed)
        {
            var saved = save(changed);
            _note.StringValue = saved ? Strings.SyncAtNextStart : Strings.SettingsNotSaved;
            Show(saved ? changed : current());
        }

        private void Show(AppSettings settings)
        {
            if (!ViewLoaded)
                return;

            var manual = settings.SyncMode == SyncMode.Manual;
            _mode.SelectItem(manual ? 1 : 0);

            // The timer's length means nothing without the timer.
            _interval.Enabled = _stepper.Enabled = !manual;
            _interval.IntValue = settings.ClampedInterval;
            _stepper.IntValue = settings.ClampedInterval;
        }
    }
}
