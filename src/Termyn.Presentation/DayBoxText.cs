using System.Globalization;
using Termyn.Core.Capture;

namespace Termyn.Presentation;

/// <summary>
/// What a date box says under itself about what's been typed into it, and whether OK will take it.
/// </summary>
/// <param name="Says">The line under the box</param>
/// <param name="Accepted">Whether the box's dialog can be closed with it</param>
public sealed record DayVerdict(string Says, bool Accepted);

/// <summary>
/// How the due-date box and the deadline box describe what they've read, and how the reminders
/// dialog says why it won't take a moment.
/// </summary>
/// <remarks>
/// The two read with the same grammar and differ only in what they'll take. A due date takes
/// anything, since what isn't read here goes to Todoist as the words and a repeat can only be
/// written that way. A deadline is a day and nothing else — no time, no schedule, and no words left
/// for a server that has no field to read them into — so the box says what it can't take, and OK
/// waits for something it can.
///
/// Here rather than in the dialogs, because none of it needs a window and all of it is wording.
///
/// Every example offered is one the box reads, so for an account that reads its dates in another
/// language they're in figures: the English words would be refused by the box offering them.
/// </remarks>
public static class DayBoxText
{
    /// <summary>What an empty box suggests typing, every one of which the box reads.</summary>
    /// <param name="english">Whether the account reads a typed date in English</param>
    /// <returns>The examples, between commas</returns>
    public static string Hint(bool english) => english ? "today, friday, 4 aug, in 3 days" : "25/12, 2026-12-25";

    /// <summary>What the box for a reminder's moment suggests typing while it's empty.</summary>
    /// <param name="english">Whether the account reads a typed date in English</param>
    /// <returns>The example</returns>
    public static string ReminderHint(bool english) => english ? "2026-08-03 9am" : "2026-08-03 09:00";

    /// <summary>What the due-date box says about what's been typed into it.</summary>
    /// <param name="reading">What it was read as</param>
    /// <returns>The line under the box, and whether OK takes it</returns>
    public static DayVerdict ForDue(DayReading reading) => reading.Kind switch
    {
        DayReadingKind.Blank => new(Strings.DayBoxNoDue, true),
        DayReadingKind.Day => new(Written(reading), true),
        DayReadingKind.Repeat => new(Strings.DayBoxDueRepeats, true),
        _ => new(Strings.DayBoxDueForTodoist, true),
    };

    /// <summary>What the due-date box says about what's been typed into it for several tasks.</summary>
    /// <remarks>
    /// An empty box clears a due date, so one that opened empty because the tasks are due on
    /// different days isn't accepted: Return pressed on it would wipe every one of them. And words
    /// only Todoist can read aren't taken for a task that repeats, since they could be a single day,
    /// which would end the repeat.
    ///
    /// They are for an account that reads another language, where a repeat is one of the things
    /// only Todoist can read and there'd be no other way to write one. The window asks first.
    /// </remarks>
    /// <param name="reading">What it was read as</param>
    /// <param name="shared">Whether the box opened on a day they're all due</param>
    /// <param name="repeats">Whether any of them repeats</param>
    /// <param name="english">Whether the account reads a typed date in English</param>
    /// <returns>The line under the box, and whether OK takes it</returns>
    public static DayVerdict ForDueOfSeveral(DayReading reading, bool shared, bool repeats, bool english) => reading.Kind switch
    {
        DayReadingKind.Blank when !shared => new(Strings.DayBoxSeveral, false),
        DayReadingKind.Day when repeats => new(Format(Strings.DayBoxDueKeepsRepeats, Written(reading)), true),
        DayReadingKind.Unread when repeats && english => new(Strings.DayBoxDueUnreadRepeats, false),
        _ => ForDue(reading),
    };

    /// <summary>What the deadline box says about what's been typed into it for several tasks.</summary>
    /// <param name="reading">What it was read as</param>
    /// <param name="shared">Whether the box opened on a deadline they all have</param>
    /// <param name="english">Whether the account reads a typed date in English</param>
    /// <returns>The line under the box, and whether OK takes it</returns>
    public static DayVerdict ForDeadlineOfSeveral(DayReading reading, bool shared, bool english)
        => reading.Kind is DayReadingKind.Blank && !shared ? new(Strings.DayBoxSeveral, false) : ForDeadline(reading, english);

    /// <summary>What the deadline box says about what's been typed into it.</summary>
    /// <remarks>
    /// The examples in a refusal are the grammar's, like <see cref="Hint"/>'s, so they're handed to
    /// the catalogue's sentence rather than written in it: translated, they'd be words the box
    /// refuses.
    /// </remarks>
    /// <param name="reading">What it was read as</param>
    /// <param name="english">Whether the account reads a typed date in English</param>
    /// <returns>The line under the box, and whether OK takes it</returns>
    public static DayVerdict ForDeadline(DayReading reading, bool english) => reading.Kind switch
    {
        DayReadingKind.Blank => new(Strings.DayBoxNoDeadline, true),
        DayReadingKind.Day when reading.Time is null => new(Written(reading), true),
        DayReadingKind.Day => new(Strings.DayBoxDeadlineTimed, false),
        DayReadingKind.Repeat => new(Strings.DayBoxDeadlineRepeats, false),
        _ when english => new(Format(Strings.DayBoxDeadlineUnread, "4 aug", "in 3 days"), false),
        _ => new(Format(Strings.DayBoxDeadlineUnread, "25/12", "2026-12-25"), false),
    };

    /// <summary>
    /// What the reminders dialog says about the moment typed for a reminder, and whether it's added.
    /// </summary>
    /// <remarks>
    /// Read as strictly as the date boxes read: a reminder is a moment, set once, and the API takes
    /// a date and time and nothing else. So a repeat is refused by name, and words left over mean
    /// the moment wasn't read — rather than taking the day and quietly dropping the rest, as reading
    /// it like a captured task's title did. A day with no time on it is at nine.
    /// </remarks>
    /// <param name="reading">What was typed, read as a day</param>
    /// <param name="english">Whether the account reads a typed date in English</param>
    /// <returns>Why it's refused, or the moment it's for when it isn't</returns>
    public static DayVerdict ForReminder(DayReading reading, bool english) => reading.Kind switch
    {
        DayReadingKind.Day => new(Written(reading with { Time = reading.Time ?? ReminderTime }), true),
        DayReadingKind.Repeat => new(Strings.DayBoxReminderRepeats, false),
        DayReadingKind.Unread when english => new(Format(Strings.DayBoxReminderUnread, "tomorrow 9am"), false),
        DayReadingKind.Unread => new(Format(Strings.DayBoxReminderUnread, "25/12 09:00"), false),
        _ => new(string.Empty, false),
    };

    /// <summary>When a reminder set for a day with no time on it goes off.</summary>
    public static TimeOnly ReminderTime { get; } = QuickAddParser.ReminderDefaultTime;

    /// <summary>
    /// A day read from the box, written out in full so there's no mistaking which one it is.
    /// </summary>
    /// <remarks>
    /// As the machine's region writes its long date, in its own language and calendar, as a date
    /// shown to somebody should be — unlike the box, whose words have to be ones the grammar reads
    /// back. The box reads on every keystroke, so a day the region's calendar can't hold has to be
    /// written somehow, or an old deadline would stop its dialog opening at all; see
    /// <see cref="DisplayDates"/>.
    /// </remarks>
    /// <param name="reading">A reading of a day</param>
    /// <returns>The day, with its time when it has one</returns>
    private static string Written(DayReading reading)
    {
        var written = DisplayDates.LongDay(reading.Day!.Value, CultureInfo.CurrentCulture);

        return reading.Time is { } time ? Format(Strings.DayBoxDayAtTime, written, time.ToString("t", CultureInfo.CurrentCulture)) : written;
    }

    /// <summary>A catalogue entry with its placeholders filled in, as the machine writes them.</summary>
    private static string Format(string wording, params object[] values)
        => string.Format(CultureInfo.CurrentCulture, wording, values);
}
