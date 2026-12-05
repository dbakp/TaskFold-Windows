using System.Globalization;
using System.Text;

namespace Taskfold.Core;

// The text a person copies into another app, and the wording of the activity log. Port of the Mac's Agents/AgentText.swift,
// with Windows paths. Taskfold never writes another app's configuration: a copied line is something the person can read first.

/// <summary>The copyable setup text for each kind of agent.</summary>
public static class AgentSnippet
{
    /// <summary>The flag that makes Taskfold.exe act as the MCP helper instead of opening the app.</summary>
    public const string HelperFlag = "--mcp";

    /// <summary>The heading above the snippet.</summary>
    public static string Heading(AgentKind kind) => kind switch
    {
        AgentKind.ClaudeDesktop => "Add this to Claude Desktop’s MCP settings",
        AgentKind.ClaudeCode => "Run this in a terminal",
        _ => "Use this command in the app’s MCP settings",
    };

    /// <summary>Where Claude Desktop keeps the settings the line goes into.</summary>
    public const string ClaudeDesktopConfigFile = @"%APPDATA%\Claude\claude_desktop_config.json";

    /// <summary>The line under the heading that says where it goes (null when the heading says it all).</summary>
    public static string? Hint(AgentKind kind) => kind == AgentKind.ClaudeDesktop
        ? "Claude Desktop ▸ Settings ▸ Developer ▸ Edit Config opens " + ClaudeDesktopConfigFile + ". Put the line inside \"mcpServers\", then restart Claude Desktop."
        : null;

    /// <summary>The text to copy. <paramref name="helperPath"/> is the path of the Taskfold.exe that is running now, so the line works for this copy.</summary>
    public static string Text(AgentKind kind, string code, string helperPath) => kind switch
    {
        AgentKind.ClaudeDesktop => $"\"taskfold\": {{ \"command\": {JsonString(helperPath)}, \"args\": [\"{HelperFlag}\", \"--connection\", \"{code}\"] }}",
        AgentKind.ClaudeCode => $"claude mcp add taskfold -- {Quoted(helperPath)} {HelperFlag} --connection {code}",
        _ => $"{Quoted(helperPath)} {HelperFlag} --connection {code}",
    };

    /// <summary>The path shown in demos and captures, so no real folder is ever shown.</summary>
    public const string DemoPath = @"C:\Users\you\AppData\Local\Programs\Taskfold\Taskfold.exe";

    static string JsonString(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ': sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: sb.Append(c); break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Double quotes, which every Windows shell reads. A Windows path cannot hold a quote, so none is escaped.</summary>
    static string Quoted(string text) => "\"" + text.Replace("\"", "") + "\"";
}

/// <summary>"Used 10:43", "Used yesterday", "Used 28 Nov", "Not used yet".</summary>
public static class AgentUseText
{
    /// <summary>The line for a connection's last call.</summary>
    public static string LastUsed(DateTimeOffset? date, DateTimeOffset now, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (date is not { } d) return "Not used yet";
        var local = TimeZoneInfo.ConvertTime(d, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        if (local.Date == today) return "Used " + local.ToString("t", culture);
        if (local.Date == today.AddDays(-1)) return "Used yesterday";
        return "Used " + local.ToString("d MMM", culture);
    }
}

/// <summary>The sentence for a log entry. Pure, so the wording is testable. Title pieces are shown in medium weight.</summary>
public sealed record AgentActivityLine(string Glyph, IReadOnlyList<(string Text, bool IsTitle)> Pieces)
{
    /// <summary>The line as plain text.</summary>
    public string Plain => string.Concat(Pieces.Select(p => p.Text));

    /// <inheritdoc />
    public bool Equals(AgentActivityLine? other) => other is not null && Glyph == other.Glyph && Pieces.SequenceEqual(other.Pieces);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Glyph, Pieces.Count);

    /// <summary>Words for an entry. <paramref name="projectName"/> turns a project id into its name.</summary>
    public static AgentActivityLine Make(AgentActivityEntry entry, Func<string, string> projectName, DateOnly today, CultureInfo? culture = null)
    {
        var title = string.IsNullOrEmpty(entry.TaskTitle) ? "a task" : entry.TaskTitle;
        string? Day(string? key) => key is { Length: > 0 } && Civil.Parse(key) is { } d ? DayText(d, today, culture) : null;
        var before = entry.Before; var after = entry.After;
        string Key(AgentField f) => f.Key();
        string ProjectOf(string id) => id == AgentProjectLimit.InboxId ? "Inbox" : projectName(id);
        switch (entry.Kind)
        {
            case AgentActivityKind.Read: return new("◌", [(entry.Summary ?? "Read tasks", false)]);
            case AgentActivityKind.Completed: return new("✓", [("Completed ", false), (title, true)]);
            case AgentActivityKind.Reopened: return new("↺", [("Reopened ", false), (title, true)]);
            case AgentActivityKind.Added:
            {
                var project = after.TryGetValue(Key(AgentField.Project), out var p) ? ProjectOf(p) : "Inbox";
                var pieces = new List<(string, bool)> { ("Added ", false), (title, true), (" to " + project, false) };
                if (after.TryGetValue(Key(AgentField.Due), out var due) && Day(due) is { } when) pieces.Add((", due " + when, false));
                return new("+", pieces);
            }
            default:
            {
                if (before.Count == 1 && before.TryGetValue(Key(AgentField.Title), out var oldTitle) && after.TryGetValue(Key(AgentField.Title), out var newTitle))
                    return new("✎", [("Renamed ", false), (oldTitle, true), (" to ", false), (newTitle, true)]);
                if (after.Count == 1 && after.TryGetValue(Key(AgentField.Due), out var newDue))
                {
                    var from = before.TryGetValue(Key(AgentField.Due), out var oldDue) ? Day(oldDue) : null;
                    var to = newDue.Length == 0 ? null : Day(newDue);
                    if (from is not null && to is not null) return new("↦", [("Moved ", false), (title, true), ($" from {from} to {to}", false)]);
                    if (to is not null) return new("↦", [("Set ", false), (title, true), ($" to {to}", false)]);
                    return new("↦", [("Removed the date from ", false), (title, true)]);
                }
                if (after.Count == 1 && after.TryGetValue(Key(AgentField.Priority), out var priority))
                    return new("✎", [("Set ", false), (title, true), (" to P" + priority, false)]);
                if (after.Count == 1 && after.TryGetValue(Key(AgentField.Project), out var project))
                    return new("↦", [("Moved ", false), (title, true), (" to " + ProjectOf(project), false)]);
                if (after.Count == 1 && after.ContainsKey(Key(AgentField.Notes)))
                    return new("✎", [("Edited the notes of ", false), (title, true)]);
                var names = new[] { AgentField.Title, AgentField.Notes, AgentField.Due, AgentField.Priority, AgentField.Project }
                    .Where(f => after.ContainsKey(Key(f)))
                    .Select(f => f switch { AgentField.Title => "title", AgentField.Notes => "notes", AgentField.Due => "date", AgentField.Priority => "priority", AgentField.Project => "project", _ => "status" });
                var list = names.ToList();
                return new("✎", [("Changed ", false), (title, true), (list.Count == 0 ? "" : " (" + string.Join(", ", list) + ")", false)]);
            }
        }
    }

    /// <summary>“Fri”, “Fri 4 Dec” (next week or later), “today”.</summary>
    public static string DayText(DateOnly date, DateOnly today, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (date == today) return "today";
        var gap = date.DayNumber - today.DayNumber;
        var dt = date.ToDateTime(TimeOnly.MinValue);
        return gap is >= 1 and <= 6 ? dt.ToString("ddd", culture) : dt.ToString("ddd d MMM", culture);
    }
}

/// <summary>One session's header: “Today 10:41–10:43 · 5 changes”.</summary>
public static class AgentSessionText
{
    /// <summary>The header.</summary>
    public static string Span(AgentSession session, DateTimeOffset now, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var start = TimeZoneInfo.ConvertTime(session.Start, zone); var end = TimeZoneInfo.ConvertTime(session.End, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var day = start.Date == today ? "Today" : start.Date == today.AddDays(-1) ? "Yesterday" : start.ToString("d MMM", culture);
        var a = start.ToString("t", culture); var b = end.ToString("t", culture);
        var time = a == b ? a : $"{a}–{b}";
        var count = session.ChangeCount;
        return $"{day} {time} · " + (count == 0 ? "no changes" : count == 1 ? "1 change" : $"{count} changes");
    }
}
