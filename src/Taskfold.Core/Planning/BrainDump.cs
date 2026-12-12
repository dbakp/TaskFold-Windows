using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A user-facing failure of Brain dump.</summary>
public sealed class BrainDumpFailure : Exception
{
    /// <summary>Creates the failure.</summary>
    public BrainDumpFailure(string message) : base(message) { }
}

/// <summary>Where a recognised phrase is filed: This Evening or Someday.</summary>
public enum BrainDumpSlot
{
    /// <summary>This Evening.</summary>
    Evening,
    /// <summary>Someday.</summary>
    Someday
}

/// <summary>One piece of a phrase that Quick Add recognised (group such as due_date, priority, project_id).</summary>
public sealed record BrainDumpToken(string Group, string Label, int Start = -1, int Length = 0);

/// <summary>
/// Seam result of the Quick Add parser for one phrase: the task with the recognised fields applied, the
/// recognised pieces, warnings and the planning slot (QuickEntry.planning). The caller supplies the base draft.
/// </summary>
public sealed record BrainDumpEntry(JsonObject Task, IReadOnlyList<BrainDumpToken> Tokens, IReadOnlyList<string> Warnings, BrainDumpSlot? Planning);

/// <summary>Seam for the Quick Add parser, run with planning words enabled (context.planning = true).</summary>
public delegate BrainDumpEntry BrainDumpQuickEntry(string text, JsonObject draft);

/// <summary>A chip shown for a recognised piece.</summary>
public sealed record BrainDumpChip(string Group, string Label)
{
    /// <summary>Group plus label.</summary>
    public string Id => Group + ":" + Label;
}

/// <summary>Cleaned phrases and how many were dropped for the 25-task limit.</summary>
public sealed record BrainDumpPhrases(IReadOnlyList<string> Phrases, int Omitted = 0)
{
    /// <inheritdoc />
    public bool Equals(BrainDumpPhrases? other) => other is not null && Omitted == other.Omitted && Phrases.SequenceEqual(other.Phrases);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Phrases.Count, Omitted);
}

/// <summary>One phrase as Quick Add would read it. The task is a draft: no write has happened.</summary>
public sealed record BrainDumpParsed(JsonObject Task, IReadOnlyList<BrainDumpChip> Chips, IReadOnlyList<string> Warnings, BrainDumpSlot? Planning, IReadOnlyList<BrainDumpToken> Tokens)
{
    /// <summary>True when the parsed title is not empty.</summary>
    public bool IsValid => Task.StrOr("title").Trim().Length > 0;
}

/// <summary>A reviewed line ready for the ordinary Quick Add commit path.</summary>
public sealed record BrainDumpLine(int Number, JsonObject Task, IReadOnlyList<string> Warnings, BrainDumpSlot? Planning);

/// <summary>
/// Brain dump, deterministic path: a messy paragraph becomes a reviewed list of separate tasks. The on-device
/// model engine is not ported; callers use <see cref="Split"/>. Self-contained.
/// </summary>
public static class BrainDump
{
    /// <summary>Longest accepted input, in characters.</summary>
    public const int MaximumInputCharacters = 8_000;
    /// <summary>Most tasks proposed.</summary>
    public const int MaximumTasks = 25;
    /// <summary>Longest phrase, in characters.</summary>
    public const int MaximumPhraseCharacters = 200;

    private static readonly string[] ChipOrder = { "due_date", "due_time", "recurrence", "deadline_date", "priority", "project_id", "section_id", "labels", "duration_minutes", "assigned_to", "planning" };
    private static readonly Regex Markers = new(@"^(?:(?:[-*•–—▪◦·]|\d{1,3}[.)]|\[[ xX]?\])\s+|\[[ xX]?\])+", RegexOptions.CultureInvariant);
    private static readonly Regex Separators = new(@"(?:;\s+|\s+and then\s+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Runs = new(@"\s{2,}", RegexOptions.CultureInvariant);

    private static int Graphemes(string s) => new StringInfo(s).LengthInTextElements;

    /// <summary>The text a person typed or dictated, bounded before any parser sees it.</summary>
    public static string Input(string text)
    {
        var value = text.Replace("\r\n", "\n").Trim();
        if (value.Length == 0) throw new BrainDumpFailure("Write or dictate something to sort into tasks first.");
        if (Graphemes(value) > MaximumInputCharacters || Encoding.UTF8.GetByteCount(value) > MaximumInputCharacters * 8)
            throw new BrainDumpFailure("Brain dump handles up to 8,000 characters at a time. Shorten the text and try again.");
        if (value.Contains('\0')) throw new BrainDumpFailure("Remove unsupported control characters and try again.");
        return value;
    }

    /// <summary>
    /// Trim, drop control characters and empty entries, clip each phrase, remove duplicates (ignoring case,
    /// accents and width) and keep at most 25. Order is preserved.
    /// </summary>
    public static BrainDumpPhrases Sanitize(IEnumerable<string> input)
    {
        var seen = new HashSet<string>(); var result = new List<string>(); var omitted = 0;
        foreach (var raw in input)
        {
            var sb = new StringBuilder();
            foreach (var rune in raw.EnumerateRunes())
            {
                var cat = Rune.GetUnicodeCategory(rune);
                var v = rune.Value;
                if (v is 0x0A or 0x0D or 0x0B or 0x0C or 0x85 or 0x2028 or 0x2029 or 0x09) sb.Append(' ');
                else if (cat == UnicodeCategory.Control || (cat == UnicodeCategory.Format && v != 0x200D)) continue;
                else sb.Append(rune.ToString());
            }
            var text = Runs.Replace(sb.ToString(), " ").Trim();
            if (Graphemes(text) > MaximumPhraseCharacters) text = Prefix(text, MaximumPhraseCharacters).Trim();
            if (text.Length == 0 || !seen.Add(Key(text))) continue;
            if (result.Count >= MaximumTasks) { omitted++; continue; }
            result.Add(text);
        }
        return new BrainDumpPhrases(result, omitted);
    }

    private static string Prefix(string s, int count)
    {
        var e = StringInfo.GetTextElementEnumerator(s); var sb = new StringBuilder();
        while (count-- > 0 && e.MoveNext()) sb.Append((string)e.Current);
        return sb.ToString();
    }

    private static string Key(string text)
    {
        var d = text.Normalize(NormalizationForm.FormKD); var sb = new StringBuilder();
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().ToLowerInvariant();
    }

    /// <summary>Split on newlines, bullets and numbered lines, and on "; " and " and then ". A checkbox marker is removed.</summary>
    public static BrainDumpPhrases Split(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\u2028", "\n").Replace("\u2029", "\n");
        var pieces = new List<string>();
        foreach (var line in normalized.Split('\n'))
        {
            var item = TrimSpaces(line);
            item = Markers.Replace(item, "");
            item = Separators.Replace(item, "\n");
            item = item.Trim(';', ' ', '\t', ' ');
            pieces.AddRange(item.Split('\n'));
        }
        return Sanitize(pieces);
    }

    private static string TrimSpaces(string s) => s.Trim(' ', '\t', ' ', ' ', ' ', '　');

    /// <summary>
    /// Reads one phrase through the Quick Add parser seam. <paramref name="plannedDay"/> is TaskPlanner.plannedDay
    /// (empty when undated) and <paramref name="today"/> the current day key.
    /// </summary>
    public static BrainDumpParsed Parse(string text, string account, BrainDumpQuickEntry quickEntry, Func<JsonObject, string> plannedDay, string today, string project = "", DateTimeOffset? now = null)
    {
        var baseTask = NewTask(account, project, now ?? DateTimeOffset.UtcNow);
        baseTask["title"] = text;
        var entry = quickEntry(text, baseTask);
        var chips = entry.Tokens.Select(t => new BrainDumpChip(t.Group.StartsWith("reminder_specs", StringComparison.Ordinal) ? "reminder_specs" : t.Group, t.Label))
            .Select((c, i) => (c, i)).OrderBy(p => { var k = Array.IndexOf(ChipOrder, p.c.Group); return k < 0 ? ChipOrder.Length : k; }).ThenBy(p => p.i).Select(p => p.c).ToList();
        var task = entry.Task; var planning = entry.Planning; var warnings = entry.Warnings.ToList();
        if (planning == BrainDumpSlot.Evening)
        {
            // This Evening holds work due today or earlier, so an undated task is planned for today.
            var day = plannedDay(task);
            if (day.Length == 0) task["due_date"] = today;
            else if (string.CompareOrdinal(day, today) > 0) { planning = null; warnings.Add("This Evening is for tasks due today or earlier, so this task keeps its date."); }
        }
        return new BrainDumpParsed(task, chips, warnings, planning, entry.Tokens);
    }

    private static JsonObject NewTask(string user, string project, DateTimeOffset now) => new()
    {
        ["id"] = Guid.NewGuid().ToString("D").ToLowerInvariant(), ["user_id"] = user, ["title"] = "", ["description"] = "",
        ["completed"] = false, ["completion_version"] = 0, ["task_generation"] = Guid.NewGuid().ToString("D").ToLowerInvariant(),
        ["priority"] = 4, ["project_id"] = project.Length == 0 ? null : project, ["due_date"] = null,
        ["created_at"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["labels"] = new JsonArray(), ["comments"] = new JsonArray(), ["attachments"] = new JsonArray(),
        ["reminders"] = new JsonArray(), ["is_recurring"] = false
    };

    /// <summary>
    /// The This Evening / Someday list rows for the new tasks, built one after another so each sees the ones before.
    /// <paramref name="file"/> is Planning.filingNewTask(task, slot, tasks, rows). Changes to the same row merge, keeping the first method.
    /// </summary>
    public static List<Mutation> Filing(IEnumerable<(JsonObject Task, BrainDumpSlot Slot)> items, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> rows,
        Func<JsonObject, BrainDumpSlot, IReadOnlyList<JsonObject>, IReadOnlyList<JsonObject>, IEnumerable<Mutation>> file)
    {
        var known = tasks.ToList(); var state = rows.ToList(); var result = new List<Mutation>();
        foreach (var (task, slot) in items)
        {
            known.RemoveAll(t => t.Id() == task.Id()); known.Add(task);
            foreach (var change in file(task, slot, known, state))
            {
                state.RemoveAll(r => r.Id() == change.RecordId);
                if (change.Method != Mutation.Delete) { var row = change.Fields.Clone(); if (!row.ContainsKey("id")) row["id"] = change.RecordId; state.Add(row); }
                var index = result.FindIndex(m => m.Table == change.Table && m.RecordId == change.RecordId);
                if (index >= 0) { change.Method = result[index].Method; result[index] = change; }
                else result.Add(change);
            }
        }
        return result;
    }

    /// <summary>"Proposed task 3 of 7, Call Anna tomorrow, Work project".</summary>
    public static string AccessibilityLabel(int position, int count, string title, IEnumerable<BrainDumpChip> chips)
    {
        var parts = new List<string> { $"Proposed task {position} of {count}", title.Length == 0 ? "Empty" : title };
        parts.AddRange(chips.Select(c => c.Group == "project_id" ? c.Label + " project" : c.Label));
        return string.Join(", ", parts);
    }

    /// <summary>"Add 1 task" or "Add N tasks".</summary>
    public static string Summary(int count) => count == 1 ? "Add 1 task" : $"Add {count} tasks";
}

/// <summary>Transient review row. Identity stays with an edit, an inclusion choice and a move.</summary>
public sealed class BrainDumpReviewRow
{
    /// <summary>Stable identity.</summary>
    public Guid Id { get; } = Guid.NewGuid();
    /// <summary>Editable phrase.</summary>
    public string Text { get; set; }
    /// <summary>Whether the row will be added.</summary>
    public bool Included { get; set; } = true;
    /// <summary>Creates a row.</summary>
    public BrainDumpReviewRow(string text) { Text = text; }
}

/// <summary>Operations on the review rows.</summary>
public static class BrainDumpReview
{
    /// <summary>Moves a row by exactly one place; returns the new index or null.</summary>
    public static int? Move(Guid id, int offset, IList<BrainDumpReviewRow> rows)
    {
        if (offset != -1 && offset != 1) return null;
        var source = rows.ToList().FindIndex(r => r.Id == id);
        if (source < 0 || source + offset < 0 || source + offset >= rows.Count) return null;
        (rows[source], rows[source + offset]) = (rows[source + offset], rows[source]);
        return source + offset;
    }

    /// <summary>Lines for the ordinary Quick Add commit path, in the order shown. A row that parses to no title is never added.</summary>
    public static List<BrainDumpLine> Items(IEnumerable<BrainDumpReviewRow> rows, Func<string, BrainDumpParsed> parsed)
    {
        var result = new List<BrainDumpLine>();
        foreach (var row in rows.Where(r => r.Included))
        {
            var item = parsed(row.Text);
            if (item.IsValid) result.Add(new BrainDumpLine(result.Count + 1, item.Task, item.Warnings, item.Planning));
        }
        return result;
    }
}

/// <summary>The workspace incarnation a Brain dump belongs to.</summary>
public sealed record BrainDumpWorkspace(string Account, Guid Generation);

/// <summary>The request is bound to the workspace it was opened in.</summary>
public sealed class BrainDumpRequest
{
    /// <summary>Request identity.</summary>
    public Guid Id { get; } = Guid.NewGuid();
    /// <summary>Workspace.</summary>
    public BrainDumpWorkspace Workspace { get; }
    /// <summary>Session id.</summary>
    public Guid Session { get; }
    /// <summary>Destination project; Inbox when empty.</summary>
    public string Project { get; }
    /// <summary>Text already typed in Quick Add.</summary>
    public string InitialText { get; }

    /// <summary>Creates a request; throws when no workspace is open.</summary>
    public BrainDumpRequest(BrainDumpWorkspace workspace, Guid session, string project = "", string initialText = "")
    {
        if (workspace.Account.Length == 0) throw new BrainDumpFailure("Open your workspace before using Brain dump.");
        Workspace = workspace; Session = session; Project = project;
        InitialText = Graphemes(initialText) > BrainDump.MaximumInputCharacters ? Prefix(initialText, BrainDump.MaximumInputCharacters) : initialText;
    }
    private static int Graphemes(string s) => new StringInfo(s).LengthInTextElements;
    private static string Prefix(string s, int n) { var e = StringInfo.GetTextElementEnumerator(s); var sb = new StringBuilder(); while (n-- > 0 && e.MoveNext()) sb.Append((string)e.Current); return sb.ToString(); }
}

/// <summary>A cancelled or superseded generation can never repopulate a review.</summary>
public sealed class BrainDumpSession
{
    /// <summary>The request.</summary>
    public BrainDumpRequest Request { get; }
    /// <summary>Live generation token.</summary>
    public Guid? Token { get; private set; }
    /// <summary>True once closed.</summary>
    public bool Closed { get; private set; }
    /// <summary>Creates the session.</summary>
    public BrainDumpSession(BrainDumpRequest request) { Request = request; }

    /// <summary>Starts a generation, superseding any earlier one; null when closed or for another workspace.</summary>
    public Guid? Begin(BrainDumpWorkspace workspace, Guid session)
    {
        if (Closed || Request.Workspace != workspace || Request.Session != session) return null;
        var value = Guid.NewGuid(); Token = value; return value;
    }

    /// <summary>Cleaned phrases for the live generation (a token works once), or null when stale.</summary>
    public BrainDumpPhrases? Receive(IEnumerable<string> phrases, Guid token, BrainDumpWorkspace workspace, Guid session)
    {
        if (Closed || Token != token || Request.Workspace != workspace || Request.Session != session) return null;
        var checkedPhrases = BrainDump.Sanitize(phrases);
        if (checkedPhrases.Phrases.Count == 0) throw new BrainDumpFailure("No tasks were found in that text.");
        Token = null;
        return checkedPhrases;
    }

    /// <summary>Discards the live generation.</summary>
    public void Stop() => Token = null;
    /// <summary>Stops and closes for good.</summary>
    public void Close() { Stop(); Closed = true; }
}
