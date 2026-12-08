using System.Text.Json.Serialization;
using Termyn.Core.Attachments;
using Termyn.Core.Sync;

namespace Termyn.Core.Settings;

/// <summary>Whether Termyn syncs on a timer or only when asked.</summary>
public enum SyncMode
{
    Automatic,
    Manual,
}

/// <summary>
/// Everything Termyn remembers between runs, minus the token (which lives in the secret store) and
/// the task cache (which lives in the snapshot store).
/// </summary>
public sealed record AppSettings
{
    /// <summary>Bumped whenever a release changes the shape of the file, so it can be migrated.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Below Todoist's own floor a timer would just burn requests; above it feels stale.</summary>
    public const int MinSyncIntervalSeconds = 15;

    public const int MaxSyncIntervalSeconds = 300;

    /// <summary>Nought would sweep every download the moment it arrived.</summary>
    public const int MinAttachmentCacheMb = 1;

    public const int MaxAttachmentCacheMb = 10_000;

    /// <summary>Nought would sweep every download the moment it arrived.</summary>
    public const int MinAttachmentCacheDays = 1;

    /// <summary>Ten years. The sweep counts back from today, so an age with no ceiling can't be counted.</summary>
    public const int MaxAttachmentCacheDays = 3_650;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>The global quick-add combination, written the way <see cref="HotkeyBinding"/> reads it.</summary>
    public string Hotkey { get; init; } = HotkeyBinding.Default.ToString();

    /// <summary>Off leaves the key to whatever else on the machine wants it.</summary>
    public bool HotkeyEnabled { get; init; } = true;

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    public SyncMode SyncMode { get; init; } = SyncMode.Automatic;

    /// <summary>How much room downloaded attachments may take, in megabytes.</summary>
    public int AttachmentCacheMb { get; init; } = 256;

    /// <summary>How long a downloaded attachment is kept after it was last opened, in days.</summary>
    public int AttachmentCacheDays { get; init; } = 14;

    /// <summary>The cache size held within the range the dialog offers, whatever the file said.</summary>
    [JsonIgnore]
    public int ClampedCacheMb => Math.Clamp(AttachmentCacheMb, MinAttachmentCacheMb, MaxAttachmentCacheMb);

    /// <summary>The cache age held within the range the dialog offers, whatever the file said.</summary>
    [JsonIgnore]
    public int ClampedCacheDays => Math.Clamp(AttachmentCacheDays, MinAttachmentCacheDays, MaxAttachmentCacheDays);

    /// <summary>The two caps above, in the form the cache sweeps against.</summary>
    [JsonIgnore]
    public CacheLimits AttachmentCache => new(ClampedCacheMb * 1024L * 1024, TimeSpan.FromDays(ClampedCacheDays));

    public int SyncIntervalSeconds { get; init; } = 45;

    public bool LaunchAtLogin { get; init; }

    /// <summary>Closing the window leaves Termyn in the tray, which keeps the global hotkey live.</summary>
    public bool CloseToTray { get; init; } = true;

    /// <summary>Resting the pointer on a task's priority dot says which priority it is.</summary>
    public bool ShowPriorityTips { get; init; } = true;

    /// <summary>A task's priority is written as a number, 1 to 4, next to its dot.</summary>
    public bool ShowPriorityNumbers { get; init; }

    /// <summary>Once an attachment's been saved to Downloads, Explorer opens there with it selected.</summary>
    public bool ShowAfterDownloading { get; init; } = true;

    public ViewState View { get; init; } = new();

    /// <summary>The hotkey as a binding, falling back to the default when the file holds nonsense.</summary>
    /// <remarks>
    /// Not written to the file. These three are derived from the settings above, and persisting them
    /// would give the user keys they can edit to no effect — and which contradict the real ones the
    /// moment either changes.
    /// </remarks>
    [JsonIgnore]
    public HotkeyBinding HotkeyBinding => HotkeyBinding.ParseOrDefault(Hotkey);

    /// <summary>
    /// The cadence the sync loop should run at. Manual mode still coalesces writes; it just doesn't
    /// poll, so an interval long enough to be effectively off is used rather than a special case in
    /// the loop.
    /// </summary>
    [JsonIgnore]
    public SyncCadence Cadence => new(
        SyncMode == SyncMode.Manual ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(ClampedInterval),
        SyncCadence.Default.WriteDebounce);

    /// <summary>The interval held within the range the spec allows, whatever the file said.</summary>
    [JsonIgnore]
    public int ClampedInterval => Math.Clamp(SyncIntervalSeconds, MinSyncIntervalSeconds, MaxSyncIntervalSeconds);
}

/// <summary>Where the user had the window and what they were looking at, so a restart lands there.</summary>
public sealed record ViewState
{
    /// <summary>The sidebar row that was selected, as its <c>SidebarKeys</c> key.</summary>
    public string? SelectedKey { get; init; }

    /// <summary>Sidebar branches the user had closed, so a restart doesn't reopen them all.</summary>
    public IReadOnlyList<string> CollapsedKeys { get; init; } = [];

    /// <summary>
    /// Tasks whose sub-tasks the user had put away, so a restart doesn't open them all again.
    /// </summary>
    /// <remarks>
    /// Ids rather than anything readable, because an id is what a task is known by and a rename
    /// elsewhere must not lose the fold.
    ///
    /// An id for a task that has since gone stays here. Sweeping them would mean being sure a task
    /// is really gone rather than merely not synced yet, and getting that wrong on a first start
    /// would throw the lot away — where leaving it costs one string that matches nothing.
    /// </remarks>
    public IReadOnlyList<string> CollapsedTasks { get; init; } = [];

    /// <summary>How wide the sidebar is, in pixels at 100% scale, or null until the window has saved it.</summary>
    /// <remarks>
    /// This and the other sizes are held at 100% scale and scaled to the display the window opens
    /// on, so a size saved on one monitor isn't restored at the wrong scale on another. They are
    /// null on a first start, which leaves the window to work out a default for the screen.
    /// </remarks>
    public int? SidebarWidth { get; init; }

    /// <summary>Whether the description panel under the outline is open.</summary>
    public bool ShowDescription { get; init; }

    /// <summary>Whether a project with sections is shown under a heading for each one.</summary>
    /// <remarks>
    /// One setting for every project rather than one per project, and it stays when the account is
    /// signed out: it's how the user likes a list laid out, not anything about the account.
    /// </remarks>
    public bool GroupBySection { get; init; }

    /// <summary>
    /// The column each view is grouped by, by the view's sidebar key. A view not in here isn't
    /// grouped by any column.
    /// </summary>
    /// <remarks>
    /// One per view, unlike grouping by section: grouping a project by priority says nothing about
    /// how anyone wants Upcoming laid out. The columns are held by name.
    /// </remarks>
    public IReadOnlyDictionary<string, string> GroupedViews { get; init; } = new Dictionary<string, string>();

    /// <summary>The views that show the sub-tasks of the tasks in them, by the view's sidebar key.</summary>
    /// <remarks>
    /// One per view, as the groupings are: wanting them in Today says nothing about a filter.
    /// </remarks>
    public IReadOnlyList<string> SubtaskViews { get; init; } = [];

    /// <summary>
    /// How tall the description panel is, in pixels at 100% scale off the bottom of the outline, or
    /// null until the window has saved it.
    /// </summary>
    public int? DescriptionHeight { get; init; }

    /// <summary>Null means "wherever the window manager puts it" — the first run, or a lost monitor.</summary>
    public int? WindowX { get; init; }

    public int? WindowY { get; init; }

    /// <summary>The window's width in pixels, or null until it has been saved.</summary>
    public int? WindowWidth { get; init; }

    /// <summary>The window's height in pixels, or null until it has been saved.</summary>
    public int? WindowHeight { get; init; }

    /// <summary>
    /// How wide each of the outline's columns is, in pixels at 100% scale, by the column's name.
    /// </summary>
    /// <remarks>
    /// Empty until the window has saved them, which leaves the window to fit them to the outline it
    /// opens with. Named rather than listed in order, so a column added or taken away later doesn't
    /// hand its neighbours each other's widths.
    /// </remarks>
    public IReadOnlyDictionary<string, int> ColumnWidths { get; init; } = new Dictionary<string, int>();

    /// <summary>
    /// Whether each of the outline's columns is showing, by the column's name.
    /// </summary>
    /// <remarks>
    /// Empty until the window has saved it, which leaves every column at its default. Named for the
    /// same reason the widths are, and a yes or no for each rather than a list of the ones showing:
    /// a column added in a later version isn't in here, so it takes its own default rather than
    /// reading as one the user hid.
    /// </remarks>
    public IReadOnlyDictionary<string, bool> ShownColumns { get; init; } = new Dictionary<string, bool>();

    public bool Maximized { get; init; }

    /// <summary>
    /// The same window with nothing left in it that belongs to the account.
    /// </summary>
    /// <remarks>
    /// For signing out. The selection, the folds, the groupings and the views showing sub-tasks
    /// point at the account's projects, labels and tasks, labels by name, and none of it means
    /// anything to whoever signs in next. Where the window sat and how its panels were sized belong
    /// to the machine, so they stay.
    /// </remarks>
    /// <returns>This state with the selection, every fold and everything kept for a view cleared</returns>
    public ViewState WithoutAccount() => this with
    {
        SelectedKey = null,
        CollapsedKeys = [],
        CollapsedTasks = [],
        GroupedViews = new Dictionary<string, string>(),
        SubtaskViews = [],
    };

    /// <summary>
    /// Compares by what the state holds, not by which list instance holds it. A record compares a
    /// collection by reference, so two view states read back from the same file would otherwise be
    /// unequal — which is exactly the comparison anything checking for changes would want to make.
    /// The collapsed keys are compared as a set, since that is what they are built from.
    /// </summary>
    public bool Equals(ViewState? other)
        => other is not null
           && SelectedKey == other.SelectedKey
           && SidebarWidth == other.SidebarWidth
           && ShowDescription == other.ShowDescription
           && GroupBySection == other.GroupBySection
           && DescriptionHeight == other.DescriptionHeight
           && WindowX == other.WindowX
           && WindowY == other.WindowY
           && WindowWidth == other.WindowWidth
           && WindowHeight == other.WindowHeight
           && Maximized == other.Maximized
           && SameByName(ColumnWidths, other.ColumnWidths)
           && SameByName(ShownColumns, other.ShownColumns)
           && SameGroupings(GroupedViews, other.GroupedViews)
           && CollapsedKeys.Count == other.CollapsedKeys.Count
           && !CollapsedKeys.Except(other.CollapsedKeys, StringComparer.Ordinal).Any()
           && CollapsedTasks.Count == other.CollapsedTasks.Count
           && !CollapsedTasks.Except(other.CollapsedTasks, StringComparer.Ordinal).Any()
           && SubtaskViews.Count == other.SubtaskViews.Count
           && !SubtaskViews.Except(other.SubtaskViews, StringComparer.Ordinal).Any();

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SelectedKey);
        hash.Add(SidebarWidth);
        hash.Add(ShowDescription);
        hash.Add(GroupBySection);
        hash.Add(DescriptionHeight);
        hash.Add(WindowX);
        hash.Add(WindowY);
        hash.Add(WindowWidth);
        hash.Add(WindowHeight);
        hash.Add(Maximized);

        // Order-independent, to match the comparison: the keys come from a set walked in sidebar
        // order, so renaming a project reorders them without changing what is collapsed. The task
        // ids come out of a set as well, which has an order of its own and no promise about it.
        hash.Add(Unordered(CollapsedKeys));
        hash.Add(Unordered(CollapsedTasks));
        hash.Add(Unordered(SubtaskViews));
        hash.Add(UnorderedByName(ColumnWidths));
        hash.Add(UnorderedByName(ShownColumns));
        hash.Add(UnorderedGroupings(GroupedViews));

        return hash.ToHashCode();
    }

    /// <summary>
    /// Something said of each column, keyed by name however it's cased, which is how the file is read.
    /// </summary>
    /// <remarks>
    /// Compared and hashed through this rather than as they come: a set built in code is
    /// case-sensitive and one read from the file isn't, and comparing through whichever the other
    /// side happened to be made a comparison that could answer differently each way round.
    /// </remarks>
    /// <typeparam name="T">What's said of each, a width or whether it's showing</typeparam>
    /// <param name="columns">The columns as held</param>
    /// <returns>The same, one per name</returns>
    private static Dictionary<string, T> ByName<T>(IReadOnlyDictionary<string, T> columns)
    {
        var byName = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in columns) byName[name] = value;

        return byName;
    }

    /// <summary>Whether two sets of columns say the same, whatever case their names are in.</summary>
    /// <typeparam name="T">What's said of each, a width or whether it's showing</typeparam>
    /// <param name="first">One set</param>
    /// <param name="second">The other</param>
    /// <returns>True when each says the same of the same columns</returns>
    private static bool SameByName<T>(IReadOnlyDictionary<string, T> first, IReadOnlyDictionary<string, T> second)
        where T : IEquatable<T>
    {
        var a = ByName(first);
        var b = ByName(second);

        return a.Count == b.Count && a.All(c => b.TryGetValue(c.Key, out var value) && value.Equals(c.Value));
    }

    /// <summary>A hash of a set of columns that agrees with <see cref="SameByName{T}"/>.</summary>
    /// <typeparam name="T">What's said of each, a width or whether it's showing</typeparam>
    /// <param name="columns">The columns to fold together</param>
    /// <returns>The same answer for sets that compare the same</returns>
    private static int UnorderedByName<T>(IReadOnlyDictionary<string, T> columns)
    {
        var byName = ByName(columns);
        var folded = byName.Count;
        foreach (var (name, value) in byName)
        {
            folded ^= HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(name), value);
        }

        return folded;
    }

    /// <summary>Whether two sets of groupings name the same column for the same views.</summary>
    /// <remarks>
    /// The views are keys with ids and label names in them, so their case counts. The column names
    /// don't, since the file is read however they're cased.
    /// </remarks>
    /// <param name="first">One set of groupings</param>
    /// <param name="second">The other</param>
    /// <returns>True when each groups the same views by the same columns</returns>
    private static bool SameGroupings(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second)
        => first.Count == second.Count
           && first.All(g => second.TryGetValue(g.Key, out var column) && string.Equals(column, g.Value, StringComparison.OrdinalIgnoreCase));

    /// <summary>A hash of groupings that agrees with <see cref="SameGroupings"/>.</summary>
    /// <param name="groupings">The groupings to fold together</param>
    /// <returns>The same answer for groupings that compare the same</returns>
    private static int UnorderedGroupings(IReadOnlyDictionary<string, string> groupings)
    {
        var folded = groupings.Count;
        foreach (var (view, column) in groupings)
        {
            folded ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(view), StringComparer.OrdinalIgnoreCase.GetHashCode(column));
        }

        return folded;
    }

    /// <summary>A hash of what a list holds, taking no notice of the order it holds it in.</summary>
    /// <param name="values">The strings to fold together</param>
    /// <returns>The same answer for the same contents, however they are arranged</returns>
    private static int Unordered(IReadOnlyList<string> values)
    {
        var folded = values.Count;
        foreach (var value in values)
            folded ^= StringComparer.Ordinal.GetHashCode(value);

        return folded;
    }
}
