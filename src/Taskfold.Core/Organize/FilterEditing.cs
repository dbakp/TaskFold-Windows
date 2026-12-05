using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The result of checking a filter expression while it is typed.</summary>
public sealed record FilterCheck(FilterRule? Rule, string? Error, string Summary)
{
    /// <summary>True when the expression parses and validates.</summary>
    public bool Valid => Rule is not null && Error is null;
}

/// <summary>Live validation, plain-language summary and match preview of a saved filter (Swift <c>SavedViewEditor</c>).</summary>
public static class FilterEditing
{
    /// <summary>Parses and validates an expression against the catalogs. Never throws.</summary>
    public static FilterCheck Check(string expression, FilterContext context, bool includeCompleted)
    {
        if (expression.Trim().Length == 0) return new FilterCheck(null, "Enter a filter, for example: today OR overdue", "");
        try
        {
            var bounded = FilterSuggestion.BoundedExpression(expression);
            var rule = new FilterParser(bounded, context).Parse();
            rule.Validate(context);
            return new FilterCheck(rule, null, rule.ReviewSummary(context, includeCompleted));
        }
        catch (FilterFailure e) { return new FilterCheck(null, e.Message, ""); }
        catch (FormatException e) { return new FilterCheck(null, e.Message, ""); }
    }

    /// <summary>The expression to show when editing a stored view; falls back to the empty text when the stored query cannot be read.</summary>
    public static string ExpressionOf(JsonObject? view, FilterContext context)
    {
        if (view is null) return "today";
        try { return FilterRule.FromDocument(view["query_ast"]).Expression(context); }
        catch (Exception e) when (e is FilterFailure or FormatException) { return ""; }
    }

    /// <summary>The tasks the rule matches right now, through the same list code the saved filter uses (so the preview equals the list).</summary>
    public static List<JsonObject> Matches(FilterRule rule, bool includeCompleted, ListSource source, string today, string timeZone, DateTimeOffset now)
    {
        const string id = "preview-filter";
        var row = new JsonObject { ["id"] = id, ["name"] = "Preview", ["query_ast"] = rule.Document(), ["include_completed"] = includeCompleted };
        var scoped = new ListSource
        {
            Tasks = source.Tasks, Projects = source.Projects, Sections = source.Sections, Labels = source.Labels, ViewOrders = [],
            SavedViews = [row], UserId = source.UserId, Context = source.Context, BlockedIds = source.BlockedIds, Pool = source.Pool,
        };
        return TaskLists.Matching(scoped, new ListQuery { Scope = TaskScope.Saved(id), IncludeCompleted = includeCompleted, Today = today, TimeZone = timeZone, Now = now });
    }

    /// <summary>Layout choices (value, title).</summary>
    public static readonly IReadOnlyList<(string Value, string Title)> Layouts = [("list", "List"), ("board", "Board")];
    /// <summary>Grouping choices (value, title).</summary>
    public static readonly IReadOnlyList<(string Value, string Title)> Groupings = [("none", "None"), ("project", "Project"), ("priority", "Priority"), ("date", "Planned date"), ("deadline", "Deadline")];
}

/// <summary>One suggested completion of the text before the caret.</summary>
public sealed record FilterCompletion(string Label, string Detail, int Start, int Length, string Replacement);

/// <summary>Completions while typing a filter: keywords, and project, section and label names.</summary>
public static class FilterCompletions
{
    static readonly (string Text, string Detail)[] Keywords =
    [
        ("today", "Planned today or earlier"), ("overdue", "Planned before today"), ("inbox", "Tasks without a project"), ("all", "Every open task"),
        ("no date", "Without a planned date"), ("recurring", "Repeating tasks"), ("assigned", "Assigned to someone"), ("root", "Main tasks"),
        ("subtask", "Subtasks"), ("parent", "Tasks with subtasks"), ("shared", "In shared projects"), ("personal", "In your own projects"),
        ("p1", "Priority 1"), ("p2", "Priority 2"), ("p3", "Priority 3"), ("p4", "Priority 4"), ("completed", "Done tasks"), ("open", "Not done"),
        ("next 7 days", "The coming week"), ("no deadline", "Without a deadline"), ("no labels", "Without labels"), ("no time", "Without a time"), ("no estimate", "Without an estimate"),
        ("deadline:today", "Deadline today"), ("deadline:overdue", "Deadline passed"), ("due:", "Planned on a day"), ("before:", "Planned before a day"),
        ("created:", "Created on a day"), ("search:", "Title or note contains"), ("project:", "In a project"), ("project-tree:", "In a project and its subprojects"),
        ("section:", "In a section"), ("label:", "With a label"),
    ];

    /// <summary>Up to <paramref name="limit"/> suggestions for the word that ends at <paramref name="caret"/>.</summary>
    public static List<FilterCompletion> For(string text, int caret, FilterContext context, int limit = 8)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var start = caret;
        while (start > 0 && !(text[start - 1] is ' ' or '(' or ')' or ',')) start--;
        var token = text[start..caret];
        var quoteAt = token.IndexOf('"');
        string field = "", prefix = token;
        var open = false;
        if (quoteAt >= 0) { open = token.Count(c => c == '"') % 2 == 1; }
        if (open)
        {
            // Inside an open quote: extend the token back to the start of the word that owns it.
            var begin = text.LastIndexOf('"', caret - 1);
            var s2 = begin;
            while (s2 > 0 && !(text[s2 - 1] is ' ' or '(' or ')' or ',')) s2--;
            start = s2; token = text[start..caret];
        }
        var result = new List<FilterCompletion>();
        string Needle(string s) => s.Trim('"').ToLowerInvariant();

        void Names(IEnumerable<JsonObject> rows, string fieldName, string needle, string replaceFrom)
        {
            foreach (var row in rows.OrderBy(r => r.StrOr("name"), StringComparer.CurrentCultureIgnoreCase))
            {
                var name = row.StrOr("name");
                if (name.Length == 0 || (needle.Length > 0 && !name.Contains(needle, StringComparison.CurrentCultureIgnoreCase))) continue;
                result.Add(new FilterCompletion(name, fieldName, start, caret - start, fieldName + ":" + FilterText.Quote(name)));
            }
        }
        IEnumerable<JsonObject> Active() => context.Projects.Where(p => !p.Bool("is_archived"));

        if (token.Length > 0 && token[0] == '#')
        {
            var tree = token.StartsWith("##", StringComparison.Ordinal);
            Names(Active(), tree ? "project-tree" : "project", Needle(token.TrimStart('#')), token);
        }
        else if (token.Length > 0 && token[0] is '@' or '%') Names(context.Labels, "label", Needle(token[1..]), token);
        else if (token.Length > 0 && token[0] == '/') Names(context.Sections, "section", Needle(token[1..]), token);
        else
        {
            var colon = token.IndexOf(':');
            if (colon > 0)
            {
                field = token[..colon].ToLowerInvariant(); prefix = token[(colon + 1)..];
                switch (field)
                {
                    case "project": Names(Active(), "project", Needle(prefix), token); break;
                    case "project-tree": Names(Active(), "project-tree", Needle(prefix), token); break;
                    case "section": Names(context.Sections, "section", Needle(prefix), token); break;
                    case "label": Names(context.Labels, "label", Needle(prefix), token); break;
                }
            }
            else if (token.Length > 0)
            {
                var lower = token.ToLowerInvariant();
                foreach (var (word, detail) in Keywords)
                    if (word.StartsWith(lower, StringComparison.Ordinal) && word != lower)
                        result.Add(new FilterCompletion(word, detail, start, caret - start, word));
            }
        }
        return result.Take(limit).ToList();
    }

    /// <summary>The text with a completion applied, and the caret after it.</summary>
    public static (string Text, int Caret) Apply(string text, FilterCompletion completion)
    {
        var next = text[..completion.Start] + completion.Replacement + text[(completion.Start + completion.Length)..];
        return (next, completion.Start + completion.Replacement.Length);
    }
}
