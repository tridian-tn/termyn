using System.Text.Json.Nodes;
using Termyn.Core.Model;

namespace Termyn.Core.Sync;

/// <summary>
/// The fields of a task an undo puts back, and how each is compared and sent.
/// </summary>
/// <remarks>
/// A field as Todoist gives it isn't always what can be sent to set it. It tags a deadline with a
/// language it won't take back, and keeps the words a one-off due date was typed as, which would be
/// read afresh and could mean another day by now. So only the part that says what the field was is
/// sent.
/// </remarks>
internal static class EditedFields
{
    /// <summary>The fields whose edits go on the undo stack.</summary>
    /// <remarks>
    /// Not the description. It's saved at every pause in the typing, so one sitting would be dozens
    /// of entries, and its editor has an undo of its own.
    /// </remarks>
    private static readonly HashSet<string> Undoable = new(StringComparer.Ordinal) { "content", "priority", "due", "deadline", "labels" };

    /// <summary>Whether an edit to this field goes on the undo stack.</summary>
    /// <param name="field">The field's name</param>
    /// <returns>True when undo can put it back</returns>
    public static bool IsUndoable(string field) => Undoable.Contains(field);

    /// <summary>Some of a task's fields as they stand, for putting back later.</summary>
    /// <param name="task">The task</param>
    /// <param name="fields">The fields to take. Each is in the result, as null when the task doesn't have it</param>
    /// <param name="unread">
    /// Whether its due date was last set from words Todoist hasn't read yet. The date held beside
    /// them is the one it had before, so only the words are taken
    /// </param>
    /// <returns>A copy of the fields</returns>
    public static JsonObject Take(JsonObject task, IEnumerable<string> fields, bool unread)
    {
        var taken = new JsonObject();

        foreach (var field in fields)
        {
            taken[field] = field == "due" && unread && task["due"] is JsonObject due
                ? new JsonObject { ["string"] = due["string"]?.DeepClone(), ["is_recurring"] = JsonRead.Bool(due, "is_recurring") }
                : task[field]?.DeepClone();
        }

        return taken;
    }

    /// <summary>Whether two values of a field say the same thing, whatever else they carry.</summary>
    /// <param name="field">The field's name</param>
    /// <param name="one">One value</param>
    /// <param name="other">The other</param>
    /// <returns>True when setting one over the other would change nothing</returns>
    public static bool Same(string field, JsonNode? one, JsonNode? other)
        => JsonNode.DeepEquals(ToSend(field, one), ToSend(field, other));

    /// <summary>The value to send Todoist to set a field to what it was.</summary>
    /// <param name="field">The field's name</param>
    /// <param name="value">What it was, as Todoist gave it or as it was written here</param>
    /// <returns>The value, or null to clear the field</returns>
    public static JsonNode? ToSend(string field, JsonNode? value) => field switch
    {
        "due" => Due(value as JsonObject),
        "deadline" => value is JsonObject deadline && Text(deadline, "date") is { } day ? new JsonObject { ["date"] = day } : null,

        // Missing on a task added here with no priority, and 1 is what Todoist gives one of those.
        "priority" => value is null ? 1 : JsonRead.Int(new JsonObject { ["priority"] = value.DeepClone() }, "priority"),
        "labels" => value is JsonArray labels ? labels.DeepClone() : new JsonArray(),
        _ => value?.DeepClone(),
    };

    /// <summary>Whether a due date is words Todoist has yet to make a date of.</summary>
    /// <param name="due">The task's <c>due</c>, as taken by <see cref="Take"/> or as sent</param>
    /// <returns>True when it has words and no date</returns>
    public static bool IsUnread(JsonNode? due) => due is JsonObject o && Text(o, "date") is null && Text(o, "string") is not null;

    /// <summary>
    /// The words to send ahead of a repeat's date, when putting it back starts a different repeat
    /// from the one the task is on.
    /// </summary>
    /// <remarks>
    /// The words set the repeat, and the date then moves it to the occurrence it was on. A task
    /// still on the same repeat needs only the date.
    /// </remarks>
    /// <param name="now">The task's <c>due</c> as it stands</param>
    /// <param name="goal">The <c>due</c> it's being put back to</param>
    /// <returns>The <c>due</c> to send first, or null when one write will do</returns>
    public static JsonObject? WordsFirst(JsonNode? now, JsonNode? goal)
    {
        if (IsUnread(goal) || Due(goal as JsonObject) is not { } repeat || Text(repeat, "string") is not { } words) return null;

        var language = Text(repeat, "lang");

        if (now is JsonObject held && JsonRead.Bool(held, "is_recurring") && Text(held, "string") == words && Text(held, "lang") == language)
        {
            return null;
        }

        var first = new JsonObject { ["string"] = words };
        if (language is not null) first["lang"] = language;
        return first;
    }

    /// <summary>A task's labels with one change to them taken back, or made again.</summary>
    /// <remarks>
    /// Worked out as a difference, since a task's labels are one list and another may have been
    /// added to it since. Put back whole, the list would take that one off.
    /// </remarks>
    /// <param name="now">The labels it has</param>
    /// <param name="from">The labels on the side of the change being left</param>
    /// <param name="to">The labels on the side being gone to</param>
    /// <param name="gone">Whether a label is no longer the account's, so isn't to be put back on</param>
    /// <returns>The labels it should have</returns>
    public static JsonArray Labels(JsonNode? now, JsonNode? from, JsonNode? to, Func<string, bool> gone)
    {
        var held = Names(now);
        var left = Names(from);
        var wanted = Names(to).Where(l => Has(held, l) || !gone(l)).ToList();

        // Untouched since, so it goes back as it was, in the order it was in.
        if (held.SequenceEqual(left, StringComparer.OrdinalIgnoreCase)) return Array(wanted);

        var kept = held.Where(l => Has(wanted, l) || !Has(left, l));
        var returned = wanted.Where(l => !Has(left, l) && !Has(held, l));
        return Array(kept.Concat(returned));

        static bool Has(List<string> names, string name) => names.Contains(name, StringComparer.OrdinalIgnoreCase);

        static JsonArray Array(IEnumerable<string> names) => new(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
    }

    /// <summary>The part of a due date that sets it again.</summary>
    /// <remarks>
    /// A repeat is its words, their language, and the date of the occurrence it's on. A one-off is
    /// its date alone: its words are whatever was typed when it was set, and "tomorrow" sent back
    /// today would be a different day. One that's still only words goes as the words.
    /// </remarks>
    /// <param name="due">The task's <c>due</c>, or null</param>
    /// <returns>The <c>due</c> to send, or null for none</returns>
    private static JsonObject? Due(JsonObject? due)
    {
        if (due is null) return null;

        var words = Text(due, "string");

        if (Text(due, "date") is not { } date) return words is null ? null : new JsonObject { ["string"] = words };

        var sent = new JsonObject { ["date"] = date };
        if (Text(due, "timezone") is { } zone) sent["timezone"] = zone;

        if (words is null || !JsonRead.Bool(due, "is_recurring")) return sent;

        sent["string"] = words;
        sent["is_recurring"] = true;
        if (Text(due, "lang") is { } language) sent["lang"] = language;
        return sent;
    }

    /// <summary>A field's text, or null when it's missing or empty.</summary>
    private static string? Text(JsonObject o, string key) => JsonRead.String(o, key) is { Length: > 0 } text ? text : null;

    /// <summary>The names in a task's <c>labels</c>.</summary>
    private static List<string> Names(JsonNode? labels)
        => labels is JsonArray array ? array.OfType<JsonValue>().Select(v => v.ToString()).ToList() : [];
}
