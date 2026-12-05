using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>
/// Tokenizer and recursive-descent parser of the filter query language (Swift <c>FilterParser</c>):
/// OR (| or "or") below AND (&amp; or "and") below NOT (! or "not"), parentheses, and a comma between
/// independent ordered queries. Failures are <see cref="FilterFailure"/> values.
/// </summary>
public sealed class FilterParser
{
    static readonly HashSet<string> OptionalColonPrefixes = FilterDateReference.Expressions.Values
        .Concat(FilterTimeReference.Expressions.Values).Concat(FilterCreationReference.Expressions.Values).Concat(FilterNamePattern.Expressions.Values)
        .Concat(["project", "project-tree", "section", "label", "assignee", "assigned-by", "search", "deadline", "due", "before", "deadline-before"]).ToHashSet();

    static readonly HashSet<string> Boundaries = ["and", "or", "&", "|", "!", "not", "(", ")", ","];

    readonly List<string> _tokens = new();
    readonly HashSet<int> _quoted = new();
    int _cursor;
    /// <summary>True when the expression named a collaborator that needs the member directory.</summary>
    public bool NeedsPeopleDirectory { get; private set; }
    /// <summary>The catalogs used to resolve targets.</summary>
    public FilterContext Context { get; }

    /// <summary>Tokenises an expression (4,000 character limit, 300 tokens).</summary>
    public FilterParser(string expression, FilterContext context)
    {
        Context = context;
        if (new System.Globalization.StringInfo(expression).LengthInTextElements > 4000) throw new FilterFailure("Keep the filter expression under 4,000 characters.");
        var token = new StringBuilder(); bool quoted = false, escaped = false, hadQuote = false;
        void Append()
        {
            if (token.Length > 0) { if (hadQuote) _quoted.Add(_tokens.Count); _tokens.Add(token.ToString()); }
            token.Clear(); hadQuote = false;
        }
        foreach (var rune in expression.EnumerateRunes())
        {
            var s = rune.ToString();
            if (escaped) { token.Append(s); escaped = false; continue; }
            if (quoted && s == "\\") { escaped = true; continue; }
            if (s == "\"") { quoted = !quoted; hadQuote = true; continue; }
            if (quoted) { token.Append(s); continue; }
            if (Rune.IsWhiteSpace(rune)) { Append(); continue; }
            if (s is "(" or ")" or "&" or "|" or "!" or ",") { Append(); _tokens.Add(s); continue; }
            token.Append(s);
        }
        if (quoted || escaped) throw new FilterFailure("Close the quoted target name.");
        Append();
        if (_tokens.Count == 0 || _tokens.Count > 300) throw new FilterFailure("Add a filter condition.");
    }

    /// <summary>Parses, canonicalises and validates the expression against the catalogs.</summary>
    public FilterRule Parse()
    {
        var queries = new List<FilterRule> { ParseOr(0) };
        while (Consume(","))
        {
            if (queries.Count >= 20) throw new FilterFailure("Keep separate query lists within 20 queries.");
            queries.Add(ParseOr(0));
        }
        var rule = queries.Count == 1 ? queries[0] : FilterRule.Sections(queries);
        if (_cursor != _tokens.Count) throw new FilterFailure($"Unexpected “{_tokens[_cursor]}”. Join conditions with AND or OR.");
        var checkedRule = FilterRule.FromJson(rule.ToJson());
        checkedRule.Validate(Context);
        return checkedRule;
    }

    /// <summary>Convenience: parse in one call.</summary>
    public static FilterRule ParseExpression(string expression, FilterContext context) => new FilterParser(expression, context).Parse();

    bool Consume(params string[] choices)
    {
        if (_cursor >= _tokens.Count || _quoted.Contains(_cursor) || !choices.Contains(_tokens[_cursor].ToLowerInvariant())) return false;
        _cursor++; return true;
    }

    FilterRule ParseOr(int depth)
    {
        var rules = new List<FilterRule> { ParseAnd(depth) };
        while (Consume("or", "|")) rules.Add(ParseAnd(depth));
        return rules.Count == 1 ? rules[0] : FilterRule.Or(rules);
    }

    FilterRule ParseAnd(int depth)
    {
        var rules = new List<FilterRule> { Atom(depth) };
        while (Consume("and", "&")) rules.Add(Atom(depth));
        return rules.Count == 1 ? rules[0] : FilterRule.And(rules);
    }

    bool Q(int index) => _quoted.Contains(index);
    static string DropFirst(string s, int n) => s.Length <= n ? "" : s[n..];

    FilterRule Atom(int depth)
    {
        if (depth >= 24 || _cursor >= _tokens.Count) throw new FilterFailure("Add a condition after the operator.");
        if (Consume("not", "!")) return FilterRule.Not(Atom(depth + 1));
        if (Consume("("))
        {
            var rule = ParseOr(depth + 1);
            if (!Consume(")")) throw new FilterFailure("Close the filter parenthesis.");
            return rule;
        }
        var token = _tokens[_cursor]; _cursor++;
        if (new[] { "date", "effective-due", "deadline", "time", "created", "project", "section", "label", "assigned", "assignee" }.Contains(token.ToLowerInvariant()) && !Q(_cursor - 1) && _cursor < _tokens.Count)
        {
            var next = _tokens[_cursor].ToLowerInvariant();
            if ((token.ToLowerInvariant() == "assigned" && next.StartsWith("by:", StringComparison.Ordinal)) || next.StartsWith("to:", StringComparison.Ordinal) || next.StartsWith("matching:", StringComparison.Ordinal)
                || next is "before:" or "after:" or "on:" || next.StartsWith("before:", StringComparison.Ordinal) || next.StartsWith("after:", StringComparison.Ordinal) || next.StartsWith("on:", StringComparison.Ordinal))
            { token += " " + _tokens[_cursor]; _cursor++; }
        }
        if (!Q(_cursor - 1))
        {
            var prefix = token.ToLowerInvariant();
            if (_cursor < _tokens.Count && !Q(_cursor) && OptionalColonPrefixes.Contains(prefix + " " + _tokens[_cursor].ToLowerInvariant()))
            { prefix += " " + _tokens[_cursor].ToLowerInvariant(); token = prefix; _cursor++; }
            if (OptionalColonPrefixes.Contains(prefix) && _cursor < _tokens.Count && (Q(_cursor) || !Boundaries.Contains(_tokens[_cursor].ToLowerInvariant())))
            { token = prefix + ":" + _tokens[_cursor]; _cursor++; }
        }
        var lower = token.ToLowerInvariant();
        bool lastQuoted = Q(_cursor - 1);
        if (token.StartsWith("##", StringComparison.Ordinal))
        {
            var target = token[2..];
            if (!(lastQuoted || !target.Contains('*'))) throw new FilterFailure("Choose one exact project for its subprojects. Quote a project name containing *.");
            return FilterRule.Pred("project_tree", Context.Resolve("project", target));
        }
        if (token.StartsWith('#'))
        {
            var target = token[1..];
            if (!lastQuoted && target.Contains('*')) return FilterRule.Pred("project_name", FilterNamePattern.Canonical(target));
            if (target.Equals("Inbox", StringComparison.OrdinalIgnoreCase)) return FilterRule.Pred("inbox", "");
            return FilterRule.Pred("project", Context.Resolve("project", target));
        }
        if (token.StartsWith('%') || token.StartsWith('@'))
        {
            var target = token[1..];
            if (!lastQuoted && target.Contains('*')) return FilterRule.Pred("label_name", FilterNamePattern.Canonical(target));
            return FilterRule.Pred("label", Context.Resolve("label", target));
        }
        if (token.StartsWith('/')) return FilterRule.Pred("section_name", FilterNamePattern.Canonical(token[1..]));
        if (!lastQuoted && lower is "all" or "inbox" or "today" or "overdue" or "recurring" or "assigned" or "root" or "subtask" or "parent" or "shared" or "personal") return FilterRule.Pred(lower, "");
        if (lower == "no" && !lastQuoted && _cursor < _tokens.Count && !Q(_cursor) && _tokens[_cursor].ToLowerInvariant() is "date" or "deadline" or "estimate" or "time" or "labels" or "priority")
        {
            var kind = _tokens[_cursor].ToLowerInvariant(); _cursor++;
            return kind == "priority" ? FilterRule.Pred("priority", "4") : FilterRule.Pred("no_" + kind, "");
        }
        if (!lastQuoted && lower == "priority")
        {
            if (!(_cursor < _tokens.Count && !Q(_cursor) && _tokens[_cursor].Length == 1 && _tokens[_cursor][0] is >= '1' and <= '4')) throw new FilterFailure("Choose a priority from 1 to 4, such as p1.");
            var number = _tokens[_cursor]; _cursor++; return FilterRule.Pred("priority", number);
        }
        if (!lastQuoted && lower is "planned" or "scheduled" && _cursor < _tokens.Count && !Q(_cursor) && _tokens[_cursor].ToLowerInvariant() is "today" or "overdue")
        {
            var day = _tokens[_cursor].ToLowerInvariant(); _cursor++; return FilterRule.Pred(day, "");
        }
        if (token.Length > 0 && (char.IsNumber(token[0]) || token[0] is '-' or '+') && !lastQuoted && _cursor < _tokens.Count && !Q(_cursor) && _tokens[_cursor].ToLowerInvariant() is "day" or "days")
        {
            var window = FilterDayWindow.Rule(token + " " + _tokens[_cursor], "planned");
            if (window is not null) { _cursor++; return window; }
        }
        if (lower == "next" && _cursor + 1 < _tokens.Count && FilterText.TryInt(_tokens[_cursor], out _) && ConsumeNumberDays()) return FilterRule.Pred("next", _tokens[_cursor - 2]);
        if (lower is "completed" or "open") return FilterRule.Pred("completed", lower == "completed" ? "true" : "false");
        if (lower.Length == 2 && lower[0] == 'p' && lower[1] is >= '1' and <= '4') return FilterRule.Pred("priority", lower[1].ToString());
        if (!lastQuoted && (lower.StartsWith("priority=", StringComparison.Ordinal) || lower.StartsWith("priority:", StringComparison.Ordinal)))
        {
            var value = DropFirst(lower, 9);
            if (!(value.Length == 1 && value[0] is >= '1' and <= '4')) throw new FilterFailure("Choose a priority from 1 to 4, such as p1.");
            return FilterRule.Pred("priority", value);
        }
        if (lower.StartsWith("duration<=", StringComparison.Ordinal)) return FilterRule.Pred("duration_max", DropFirst(lower, 10));
        var colon = token.IndexOf(':');
        if (colon >= 0)
        {
            var field = token[..colon].ToLowerInvariant();
            var value = token[(colon + 1)..];
            var nameField = FilterNamePattern.Expressions.FirstOrDefault(kv => kv.Value == field).Key;
            if (nameField is not null)
            {
                if (nameField == "assignee_name") NeedsPeopleDirectory = true;
                return FilterRule.Pred(nameField, FilterNamePattern.Canonical(ReadValue(value)));
            }
            var creationField = FilterCreationReference.Expressions.FirstOrDefault(kv => kv.Value == field || (kv.Key == "created_on" && field == "created on")).Key;
            if (creationField is not null) return FilterRule.Pred(creationField, FilterCreationReference.Canonical(ReadValue(value)));
            var dateField = FilterDateReference.Expressions.FirstOrDefault(kv => kv.Value == field).Key;
            if (dateField is not null)
            {
                var phrase = ReadValue(value);
                if (dateField is "planned_on" or "effective_due_on" or "deadline_on" && FilterDayWindow.Rule(phrase, dateField[..^3]) is { } window) return window;
                return FilterRule.Pred(dateField, FilterDateReference.Canonical(phrase, !dateField.StartsWith("deadline", StringComparison.Ordinal), FilterClockWindow.Fields.Contains(dateField)));
            }
            var timeField = FilterTimeReference.Expressions.FirstOrDefault(kv => kv.Value == field).Key;
            if (timeField is not null) return FilterRule.Pred(timeField, FilterTimeReference.Canonical(ReadValue(value)));
            if (field == "deadline" && value.ToLowerInvariant() is not ("today" or "overdue")
                && !(value.ToLowerInvariant().StartsWith("next", StringComparison.Ordinal) && FilterText.TryInt(DropFirst(value, 4), out _))
                && !(value.Length == 10 && CivilDay.Parse(value) is not null))
            {
                var phrase = ReadValue(value);
                if (FilterDayWindow.Rule(phrase, "deadline") is { } w) return w;
                return FilterRule.Pred("deadline_on", FilterDateReference.Canonical(phrase, false));
            }
            if (field == "search")
            {
                var words = value.Length == 0 ? new List<string>() : new List<string> { value };
                if (value.Length == 0 && Q(_cursor - 1)) throw new FilterFailure("Enter 1–400 characters to search for.");
                while (_cursor < _tokens.Count)
                {
                    if (!Q(_cursor) && Boundaries.Contains(_tokens[_cursor].ToLowerInvariant())) break;
                    words.Add(_tokens[_cursor]); _cursor++;
                }
                return FilterRule.Pred("search", string.Join(" ", words));
            }
            if (field == "project-tree")
            {
                int first = _cursor - 1; var target = ReadValue(value);
                if (!(Enumerable.Range(first, _cursor - first).Any(Q) || !target.Contains('*'))) throw new FilterFailure("Choose one exact project for its subprojects. Quote a project name containing *.");
                return FilterRule.Pred("project_tree", Context.Resolve("project", target));
            }
            if (field is "assigned-by" or "assigned by")
            {
                var target = ReadValue(value);
                if (target.ToLowerInvariant() is not ("me" or "others" or "unknown") && target.ToLowerInvariant() != Context.UserId.ToLowerInvariant()) NeedsPeopleDirectory = true;
                return FilterRule.Pred("assigned_by", Context.Resolve("assigned_by", target));
            }
            if (field is "project" or "section" or "label" or "assignee" or "assigned to")
            {
                var target = field == "assigned to" ? "assignee" : field;
                int first = _cursor - 1; var name = ReadValue(value);
                if (target == "assignee" && name.ToLowerInvariant() is not ("me" or "others" or "unassigned") && name.ToLowerInvariant() != Context.UserId.ToLowerInvariant()) NeedsPeopleDirectory = true;
                if (target == "assignee" && name.Contains('*') && !Enumerable.Range(first, _cursor - first).Any(Q)) return FilterRule.Pred("assignee_name", FilterNamePattern.Canonical(name));
                return FilterRule.Pred(target, Context.Resolve(target, name));
            }
            if (field is "due" or "before" or "deadline" or "deadline-before")
            {
                if (field == "deadline" && value.ToLowerInvariant() is "today" or "overdue") return FilterRule.Pred("deadline_" + value.ToLowerInvariant(), "");
                if (field == "deadline" && value.ToLowerInvariant().StartsWith("next", StringComparison.Ordinal)) return FilterRule.Pred("deadline_next", DropFirst(value, 4));
                return FilterRule.Pred(field == "deadline-before" ? "deadline_before" : field, value);
            }
        }
        throw new FilterFailure($"Unknown condition “{token}”. Use the builder or the syntax examples.");
    }

    string ReadValue(string value)
    {
        var words = value.Length == 0 ? new List<string>() : new List<string> { value };
        while (_cursor < _tokens.Count)
        {
            if (!Q(_cursor) && Boundaries.Contains(_tokens[_cursor].ToLowerInvariant())) break;
            words.Add(_tokens[_cursor]); _cursor++;
        }
        return string.Join(" ", words);
    }

    bool ConsumeNumberDays()
    {
        if (!(_cursor + 1 < _tokens.Count && _tokens[_cursor + 1].ToLowerInvariant() is "days" or "day")) return false;
        _cursor += 2; return true;
    }
}
