using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A parsed proposal. It is read-only: its reference binding is checked again when it enters the editor
/// and when that editor explicitly saves the filter (Swift <c>FilterSuggestion</c>).
/// </summary>
public sealed class FilterSuggestion
{
    /// <summary>The bounded expression text.</summary>
    public string Expression { get; }
    /// <summary>The parsed rule.</summary>
    public FilterRule Rule { get; }
    readonly JsonObject _references;

    /// <summary>Validates length (4,000 characters / 16,000 bytes) and control characters.</summary>
    public static string BoundedExpression(string input)
    {
        var text = input.Trim();
        if (text.Length == 0 || new System.Globalization.StringInfo(text).LengthInTextElements > 4000 || Encoding.UTF8.GetByteCount(text) > 16000
            || text.EnumerateRunes().Any(r => System.Text.Rune.GetUnicodeCategory(r) == System.Globalization.UnicodeCategory.Control && r.Value is not ('\n' or '\t' or '\r')))
            throw new FilterFailure("Enter a filter expression within 4,000 characters.");
        return text;
    }

    /// <summary>Parses an expression and binds every exact target and name pattern.</summary>
    public FilterSuggestion(string expression, FilterContext context)
    {
        Expression = BoundedExpression(expression);
        Rule = new FilterParser(Expression, context).Parse();
        var projects = context.ProjectReferences;
        var exact = new JsonArray();
        void Visit(FilterRule rule)
        {
            switch (rule.Kind)
            {
                case FilterRule.RuleKind.And or FilterRule.RuleKind.Or or FilterRule.RuleKind.Sections: foreach (var c in rule.Children) Visit(c); return;
                case FilterRule.RuleKind.Not: Visit(rule.Child!); return;
            }
            var field = rule.Field; var value = rule.Value;
            if (field is "project" or "project_tree" or "section" or "label")
            {
                var rows = field == "section" ? context.Sections : field == "label" ? context.Labels : context.Projects;
                var found = rows.Where(r => r.Id() == value).ToList();
                if (found.Count != 1) throw new FilterFailure("This target is unavailable or ambiguous. Refresh the preview and choose a current target.");
                if (field is "project" or "project_tree" && !projects.Any(p => p.Id == value && !p.Unavailable)) throw new FilterFailure("This project is unavailable. Refresh the preview.");
                var row = found[0];
                exact.Add(new JsonObject { ["field"] = field, ["id"] = value, ["name"] = TaskRow.Name(row), ["project"] = row["project_id"]?.DeepClone(), ["parent"] = row["parent_id"]?.DeepClone() });
            }
            if (field is "assignee" or "assigned_by" && TaskRow.IsUuid(value))
            {
                if (value.Equals(context.UserId, StringComparison.OrdinalIgnoreCase)) exact.Add(new JsonObject { ["field"] = field, ["self"] = context.UserId });
                else
                {
                    var people = context.People.Where(p => p.Id().Equals(value, StringComparison.OrdinalIgnoreCase)).Select(row =>
                        new FilterReference(row.Id(), row.StrOr("display_name").Length == 0 ? row.StrOr("email") : row.StrOr("display_name"), row.StrOr("project_id").Length == 0 ? null : row.StrOr("project_id"))).ToList();
                    if (people.Count == 0) throw new FilterFailure("This person is unavailable. Load the project members and check the preview again.", true);
                    exact.Add(new JsonObject { ["field"] = field, ["people"] = PeopleJson(people) });
                }
            }
        }
        Visit(Rule);
        var bindings = Rule.NameBindings(projects, context.Sections.Select(s => new FilterReference(s.Id(), TaskRow.Name(s), s.StrOr("project_id"))).ToList(), context.LabelReferences, context.PersonReferences);
        JsonNode Markers(FilterNameBinding b)
        {
            IEnumerable<FilterReference> refs = b.Field switch
            {
                "section_name" => context.Sections.Select(s => new FilterReference(s.Id(), TaskRow.Name(s), s.StrOr("project_id"))),
                "label_name" => context.LabelReferences,
                "assignee_name" => context.PersonReferences,
                _ => projects,
            };
            var ids = b.AvailableIds ?? b.Ids;
            return PeopleJson(refs.Where(r => ids.Contains(r.Id)).ToList());
        }
        var patterns = new JsonArray();
        foreach (var b in bindings)
            patterns.Add(new JsonObject
            {
                ["field"] = b.Field, ["value"] = b.Value, ["ids"] = Strings(b.Ids), ["names"] = Strings(b.Names), ["people"] = PeopleJson(b.People.ToList()), ["markers"] = Markers(b),
                ["available"] = b.AvailableIds is null ? null : Strings(b.AvailableIds),
            });
        _references = new JsonObject { ["exact"] = exact, ["patterns"] = patterns, ["dates"] = Rule.UsesDatePreferences ? context.DatePreferences?.Document() : null };
    }

    static JsonArray Strings(IEnumerable<string> values)
    {
        var a = new JsonArray();
        foreach (var v in values.OrderBy(s => s, StringComparer.Ordinal)) a.Add(JsonValue.Create(v));
        return a;
    }

    static JsonArray PeopleJson(List<FilterReference> values)
    {
        string[] Key(FilterReference r) => [r.Id, r.ProjectId is null ? "0" : "1" + r.ProjectId, r.ParentId is null ? "0" : "1" + r.ParentId, r.Name, r.Unavailable ? "1" : "0", r.Shared is null ? "0" : r.Shared.Value ? "2" : "1"];
        var ordered = values.Select(r => (Key(r), r)).ToList();
        ordered.Sort((a, b) => { for (int i = 0; i < a.Item1.Length; i++) { var c = string.CompareOrdinal(a.Item1[i], b.Item1[i]); if (c != 0) return c; } return 0; });
        var arr = new JsonArray();
        foreach (var (_, r) in ordered)
            arr.Add(new JsonObject { ["id"] = r.Id, ["name"] = r.Name, ["project"] = r.ProjectId, ["parent"] = r.ParentId, ["unavailable"] = r.Unavailable, ["shared"] = r.Shared });
        return arr;
    }

    /// <summary>True when the rule names a collaborator that needs the member directory.</summary>
    public bool NeedsPeopleDirectory
    {
        get
        {
            bool Needs(FilterRule r) => r.Kind switch
            {
                FilterRule.RuleKind.And or FilterRule.RuleKind.Or or FilterRule.RuleKind.Sections => r.Children.Any(Needs),
                FilterRule.RuleKind.Not => Needs(r.Child!),
                _ => r.Field == "assignee_name" || (r.Field is "assignee" or "assigned_by" && TaskRow.IsUuid(r.Value)),
            };
            return Needs(Rule);
        }
    }

    /// <summary>Re-parses against the current catalogs; throws when the rule or its bindings changed.</summary>
    public FilterSuggestion Revalidated(FilterContext context)
    {
        var current = new FilterSuggestion(Expression, context);
        if (!Rec.Same(Rule.Document(), current.Rule.Document()) || !Rec.Same(_references, current._references))
            throw new FilterFailure("The filter’s targets or date settings changed. Check the preview again before using this expression.");
        return current;
    }

    /// <summary>True when both contexts hold identical inputs (user, preferences, assignments and every catalog).</summary>
    public static bool SameInputs(FilterContext a, FilterContext b)
    {
        static bool Rows(IReadOnlyList<JsonObject>? x, IReadOnlyList<JsonObject>? y)
        {
            if (x is null || y is null) return x is null && y is null;
            return x.Count == y.Count && x.Zip(y).All(p => Rec.Same(p.First, p.Second));
        }
        return a.UserId == b.UserId && Equals(a.DatePreferences, b.DatePreferences) && a.Assignments.SameAs(b.Assignments)
            && Rows(a.Projects, b.Projects) && Rows(a.Sections, b.Sections) && Rows(a.Labels, b.Labels) && Rows(a.People, b.People) && Rows(a.Collaborators, b.Collaborators);
    }
}

/// <summary>One assistance run: a token fences stale results (Swift <c>FilterAssistanceRun</c>).</summary>
public sealed class FilterAssistanceRun
{
    /// <summary>The user's request description.</summary>
    public string Expression { get; }
    /// <summary>Current token, null when stopped.</summary>
    public Guid? Token { get; private set; }
    /// <summary>True once closed.</summary>
    public bool Closed { get; private set; }
    /// <summary>Creates a run.</summary>
    public FilterAssistanceRun(string expression) { Expression = expression; }
    /// <summary>Starts a new attempt; null when closed.</summary>
    public Guid? Begin() { if (Closed) return null; var v = Guid.NewGuid(); Token = v; return v; }
    /// <summary>True when the token belongs to the live attempt.</summary>
    public bool Accepts(Guid value) => !Closed && Token == value;
    /// <summary>Invalidates the current attempt.</summary>
    public void Stop() => Token = null;
    /// <summary>Stops and refuses further attempts.</summary>
    public void Close() { Stop(); Closed = true; }
}

/// <summary>
/// Local, bounded description grammar ("show open tasks in project Work with priority 1") that produces an
/// expression for the ordinary parser. Unknown or ambiguous wording returns null rather than dropping it.
/// </summary>
public static class LocalFilterDescription
{
    const int MaximumGoalBytes = 2000;
    sealed record Tok(string Text, bool Quoted) { public string Word => Quoted ? "" : Text.ToLowerInvariant(); }
    sealed record Atom(string Text, string? Facet, bool RequiresJoinAfter = false);

    /// <summary>The expression for a plain-language description, or null.</summary>
    public static string? Expression(string input)
    {
        var goal = input.Trim();
        if (goal.Length == 0 || Encoding.UTF8.GetByteCount(goal) > MaximumGoalBytes || goal.Contains('\0')) return null;
        var tokens = Tokenize(goal);
        if (tokens is null || tokens.Count > 200) return null;
        var parser = new Parser(tokens);
        var result = parser.Description();
        if (result is null || parser.Offset != tokens.Count) return null;
        try { return FilterSuggestion.BoundedExpression(result); } catch (FilterFailure) { return null; }
    }

    static List<Tok>? Tokenize(string input)
    {
        var chars = input.ToCharArray(); int index = 0; var result = new List<Tok>();
        bool End(int i) => i == chars.Length - 1 && chars[i] is '.' or '!' or '?';
        while (index < chars.Length)
        {
            if (char.IsWhiteSpace(chars[index])) { index++; continue; }
            if (chars[index] == '"')
            {
                index++; var value = new StringBuilder(); bool closed = false;
                while (index < chars.Length)
                {
                    var c = chars[index]; index++;
                    if (c == '"') { closed = true; break; }
                    if (c == '\\')
                    {
                        if (index >= chars.Length || chars[index] is not ('"' or '\\')) return null;
                        value.Append(chars[index]); index++;
                    }
                    else value.Append(c);
                }
                if (!closed || value.Length == 0) return null;
                result.Add(new Tok(value.ToString(), true));
            }
            else if (chars[index] is '(' or ')' or ',' || End(index)) { result.Add(new Tok(chars[index].ToString(), false)); index++; }
            else
            {
                int start = index;
                while (index < chars.Length && !char.IsWhiteSpace(chars[index]) && chars[index] is not ('"' or '(' or ')' or ',') && !End(index)) index++;
                if (index <= start) return null;
                result.Add(new Tok(new string(chars, start, index - start), false));
            }
        }
        return result;
    }

    static string Quote(string v) => FilterText.Quote(v);

    sealed class Parser
    {
        readonly List<Tok> _t; public int Offset; int _depth;
        public Parser(List<Tok> tokens) { _t = tokens; }
        string Word => Offset < _t.Count ? _t[Offset].Word : "";
        bool Take(params string[] words)
        {
            if (Offset + words.Length > _t.Count) return false;
            for (int i = 0; i < words.Length; i++) if (_t[Offset + i].Word != words[i]) return false;
            Offset += words.Length; return true;
        }
        public string? Description()
        {
            Take("please");
            if (Take("show") || Take("find") || Take("list")) Take("me");
            _ = Take("only") || Take("anything");
            return Clause();
        }
        void Nouns()
        {
            if (Take("the", "tasks") || Take("the", "task") || Take("tasks") || Take("task") || Take("items") || Take("item")) return;
            if (Word == "work" && Offset + 1 < _t.Count && _t[Offset + 1].Word == "in") Offset++;
        }
        string? Clause()
        {
            if (_depth >= 12) return null;
            _depth++;
            try
            {
                Nouns();
                var terms = new List<Atom>();
                while (Offset < _t.Count && Word != ")")
                {
                    if (Word is "." or "!" or "?" && Offset == _t.Count - 1)
                    {
                        if (terms.Count == 0 || terms[^1].RequiresJoinAfter) return null;
                        Offset++; break;
                    }
                    bool joined = terms.Count == 0;
                    if (terms.Count > 0)
                    {
                        joined = Take("and");
                        if (joined) Nouns();
                        if (Word == ",")
                        {
                            if (!(Offset + 1 < _t.Count && _t[Offset + 1].Word is "excluding" or "except")) return null;
                            Offset++; joined = true;
                        }
                        if (Word is "excluding" or "except") joined = true;
                        if (Word == "or" || (terms[^1].RequiresJoinAfter && !joined)) return null;
                    }
                    var term = Term();
                    if (term is null) return null;
                    if (!joined && terms.Count > 0 && terms[^1].Facet is { } prev && prev == term.Facet) return null;
                    terms.Add(term);
                    if (!term.RequiresJoinAfter) Nouns();
                }
                if (terms.Count == 0) return null;
                return terms.Count == 1 ? terms[0].Text : "(" + string.Join(" AND ", terms.Select(a => a.Text)) + ")";
            }
            finally { _depth--; }
        }
        Atom? Term()
        {
            bool excluding = Take("excluding") || Take("except");
            if (excluding) { Take("those"); Nouns(); }
            var first = AtomAt(null);
            if (first is null) return null;
            var values = new List<string> { first.Text }; bool requires = first.RequiresJoinAfter;
            while (Word == "or")
            {
                int before = Offset; Offset++;
                var next = AtomAt(first.Facet);
                if (next is null || first.Facet is null || first.Facet != next.Facet) { Offset = before; break; }
                values.Add(next.Text); requires = next.RequiresJoinAfter;
            }
            var value = values.Count == 1 ? values[0] : "(" + string.Join(" OR ", values) + ")";
            return new Atom(excluding ? "NOT (" + value + ")" : value, first.Facet, requires);
        }
        Atom? AtomAt(string? inheriting)
        {
            if (Take("("))
            {
                var text = Clause();
                if (text is null || !Take(")")) return null;
                return new Atom(text, null);
            }
            int start = Offset;
            if (Take("not", "done") || Take("not", "completed")) return new Atom("open", "completion");
            if (Word is "open" or "unfinished" or "incomplete" or "pending") { Offset++; return new Atom("open", "completion"); }
            if (Word is "completed" or "finished" or "done") { Offset++; return new Atom("completed", "completion"); }
            if (Take("the", "highest", "priority") || Take("highest", "priority")) return new Atom("p1", "priority");
            if (Take("the", "lowest", "priority") || Take("lowest", "priority")) return new Atom("p4", "priority");
            if (Take("with", "priority") || Take("marked", "priority") || Take("priority"))
            {
                var v = Number(); if (v is null or < 1 or > 4) return null;
                return new Atom($"p{v}", "priority");
            }
            if (inheriting == "priority" && Number() is { } pv && pv is >= 1 and <= 4) return new Atom($"p{pv}", "priority");
            Offset = start;
            (string[] words, string field)[] fields =
            [
                (["with", "no", "planned", "date"], "no date"), (["without", "a", "planned", "date"], "no date"),
                (["with", "no", "deadline"], "no deadline"), (["without", "a", "deadline"], "no deadline"),
                (["with", "no", "estimate"], "no estimate"), (["without", "an", "estimate"], "no estimate"),
                (["with", "no", "labels"], "no labels"), (["without", "labels"], "no labels"),
            ];
            foreach (var (words, field) in fields) if (Take(words)) return new Atom(field, field);
            if (Take("with", "an", "estimate", "of") || Take("estimated") || Take("taking")) return Effort();
            if (Take("with", "a", "deadline") || Take("with", "deadline") || Take("deadline")) return DateAtom("deadline");
            if (Take("planned") || Take("scheduled")) return DateAtom("date");
            if (DateValue() is { } dv) return new Atom(dv == "overdue" ? "overdue" : "date:" + Quote(dv), "date");
            Offset = start;
            if (Take("in", "project") || Take("in", "the", "project") || Take("under", "project") || Take("under") || Take("project"))
            {
                var name = Name(); if (name is null) return null;
                int suffix = Offset; Take(",");
                bool tree = Take("including", "its", "subprojects") || Take("including", "subprojects") || Take("including", "its", "child", "projects") || Take("and", "its", "child", "projects") || Take("and", "its", "subprojects") || Take("and", "subprojects") || Take("also", "looking", "in", "nested", "projects");
                if (!tree) Offset = suffix;
                return new Atom((tree ? "project-tree:" : "project:") + Quote(name.Text), "project", !name.Quoted);
            }
            if (Take("with", "label") || Take("label"))
            {
                var name = Name(); if (name is null) return null; return new Atom("label:" + Quote(name.Text), "label", !name.Quoted);
            }
            if (Take("in", "section") || Take("section"))
            {
                var name = Name(); if (name is null) return null; return new Atom("section:" + Quote(name.Text), "section", !name.Quoted);
            }
            if (inheriting == "assigned_by" && Word is "me" or "others" or "unknown") { var v = Word; Offset++; return new Atom("assigned-by:" + v, inheriting); }
            if (Take("assigned", "by"))
            {
                var name = Name(); if (name is null || (!name.Quoted && name.Word == "unassigned")) return null;
                bool keyword = !name.Quoted && name.Word is "me" or "others" or "unknown";
                return new Atom("assigned-by:" + (keyword ? name.Word : Quote(name.Text)), "assigned_by", !name.Quoted && !keyword);
            }
            if (Take("assigned", "to"))
            {
                var name = Name(); if (name is null) return null;
                bool keyword = !name.Quoted && name.Word is "me" or "others" or "unassigned";
                return new Atom("assignee:" + (keyword ? name.Word : Quote(name.Text)), "assignee", !name.Quoted && !keyword);
            }
            if (Take("containing"))
            {
                if (!(Offset < _t.Count && _t[Offset].Quoted)) return null;
                var value = _t[Offset].Text; Offset++; return new Atom("search:" + Quote(value), "search");
            }
            if (Take("in", "inbox") || Take("in", "the", "inbox") || Take("inbox")) return new Atom("inbox", "project");
            if (Word is "recurring" or "shared" or "personal" or "subtask" or "parent" or "root") { var v = Word; Offset++; return new Atom(v, v); }
            Offset = start; return null;
        }
        Atom? Effort()
        {
            bool upperInclusive = Take("at", "most") || Take("no", "more", "than") || Take("up", "to");
            bool upperExclusive = !upperInclusive && (Take("under") || Take("less", "than"));
            bool lowerInclusive = !upperInclusive && !upperExclusive && (Take("at", "least") || Take("no", "less", "than"));
            bool lowerExclusive = !upperInclusive && !upperExclusive && !lowerInclusive && (Take("over") || Take("more", "than"));
            bool prefixed = upperInclusive || upperExclusive || lowerInclusive || lowerExclusive;
            if (!prefixed) Take("at");
            var amount = Number(); if (amount is null or <= 0) return null;
            int multiplier;
            if (Take("minutes") || Take("minute")) multiplier = 1; else if (Take("hours") || Take("hour")) multiplier = 60; else return null;
            if (amount.Value > 10080 / multiplier) return null;
            int minutes = amount.Value * multiplier;
            bool lower = lowerInclusive || lowerExclusive;
            if (!prefixed)
            {
                if (Take("or", "more") || Take("or", "longer")) lower = true;
                else if (!Take("or", "less") && !Take("or", "fewer")) return null;
            }
            if (lower)
            {
                int minimum = minutes + (lowerExclusive ? 1 : 0);
                if (minimum > 10080) return new Atom("NOT all", "estimate");
                return new Atom(minimum == 1 ? "NOT no estimate" : $"(NOT no estimate AND NOT duration<={minimum - 1})", "estimate");
            }
            int maximum = minutes - (upperExclusive ? 1 : 0);
            if (maximum <= 0) return null;
            return new Atom($"duration<={maximum}", "estimate");
        }
        int? Number()
        {
            if (Offset >= _t.Count || _t[Offset].Quoted) return null;
            switch (Word) { case "one": Offset++; return 1; case "two": Offset++; return 2; case "three": Offset++; return 3; case "four": Offset++; return 4; }
            if (!int.TryParse(_t[Offset].Text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var v) || v.ToString(System.Globalization.CultureInfo.InvariantCulture) != _t[Offset].Text) return null;
            Offset++; return v;
        }
        Tok? Name()
        {
            if (Offset >= _t.Count) return null;
            var token = _t[Offset];
            string[] reserved = ["and", "or", "not", "excluding", "including", "(", ")", ",", "tasks", "task"];
            if (!(token.Quoted || (!reserved.Contains(token.Word) && token.Text.All(c => char.IsLetterOrDigit(c) || "-_'.".Contains(c))))) return null;
            Offset++; return token;
        }
        Atom? DateAtom(string field)
        {
            _ = Take("for") || Take("on");
            var comparison = Take("before") ? " before" : Take("after") ? " after" : "";
            var value = DateValue();
            if (value is null || (value == "overdue" && !(field == "date" && comparison.Length == 0))) return null;
            if (value == "overdue") return new Atom("overdue", field);
            if (field == "date" && value == "today" && comparison.Length == 0 && Take("or", "earlier")) return new Atom("(date:\"today\" OR overdue)", field);
            return new Atom(field + comparison + ":" + Quote(value), field);
        }
        string? DateValue()
        {
            if (Take("the", "current", "day") || Take("current", "day")) return "today";
            if (Word is "today" or "tomorrow" or "yesterday" or "overdue") { var v = Word; Offset++; return v; }
            if (Offset >= _t.Count || _t[Offset].Quoted) return null;
            var value = _t[Offset].Text; var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length != 10 || bytes[4] != 45 || bytes[7] != 45 || !bytes.Select((b, i) => (b, i)).All(p => p.i is 4 or 7 || p.b is >= 48 and <= 57)) return null;
            if (CivilDay.Parse(value) is null) return null;
            Offset++; return value;
        }
    }
}
