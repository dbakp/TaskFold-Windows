using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Versioned query AST shared by app lists, exported backups and widget projections
/// (Swift <c>FilterRule</c>): predicate, and, or, not, or top-level sections.
/// </summary>
public sealed class FilterRule : IEquatable<FilterRule>
{
    /// <summary>Node kinds.</summary>
    public enum RuleKind { Predicate, And, Or, Not, Sections }

    /// <summary>Kind of this node.</summary>
    public RuleKind Kind { get; }
    /// <summary>Predicate field.</summary>
    public string Field { get; } = "";
    /// <summary>Predicate value.</summary>
    public string Value { get; } = "";
    /// <summary>Children of and/or/sections.</summary>
    public IReadOnlyList<FilterRule> Children { get; } = Array.Empty<FilterRule>();
    /// <summary>The single child of a not node.</summary>
    public FilterRule? Child { get; }

    FilterRule(RuleKind kind, string field = "", string value = "", IReadOnlyList<FilterRule>? children = null, FilterRule? child = null)
    { Kind = kind; Field = field; Value = value; Children = children ?? Array.Empty<FilterRule>(); Child = child; }

    /// <summary>A predicate node.</summary>
    public static FilterRule Pred(string field, string value = "") => new(RuleKind.Predicate, field, value);
    /// <summary>An AND node.</summary>
    public static FilterRule And(params FilterRule[] rules) => new(RuleKind.And, children: rules);
    /// <summary>An AND node.</summary>
    public static FilterRule And(IEnumerable<FilterRule> rules) => new(RuleKind.And, children: rules.ToList());
    /// <summary>An OR node.</summary>
    public static FilterRule Or(params FilterRule[] rules) => new(RuleKind.Or, children: rules);
    /// <summary>An OR node.</summary>
    public static FilterRule Or(IEnumerable<FilterRule> rules) => new(RuleKind.Or, children: rules.ToList());
    /// <summary>A NOT node.</summary>
    public static FilterRule Not(FilterRule rule) => new(RuleKind.Not, child: rule);
    /// <summary>Independent ordered queries (top level only).</summary>
    public static FilterRule Sections(params FilterRule[] rules) => new(RuleKind.Sections, children: rules);
    /// <summary>Independent ordered queries (top level only).</summary>
    public static FilterRule Sections(IEnumerable<FilterRule> rules) => new(RuleKind.Sections, children: rules.ToList());

    /// <summary>True for a predicate with this field (and optionally value).</summary>
    public bool Is(string field, string? value = null) => Kind == RuleKind.Predicate && Field == field && (value is null || Value == value);

    static readonly string[] BaseFields = ["all", "inbox", "today", "overdue", "next", "no_date", "priority", "project", "project_tree", "section", "label", "completed", "assignee", "due", "before", "deadline_today", "deadline_overdue", "deadline_next", "no_deadline", "deadline", "deadline_before", "duration_max", "no_estimate", "search", "recurring", "no_time", "no_labels", "assigned", "root", "subtask", "parent", "shared", "personal", "assigned_by"];
    /// <summary>Every supported predicate field.</summary>
    public static readonly IReadOnlyList<string> Fields = BaseFields
        .Concat(FilterDayWindow.Expressions.Keys.OrderBy(k => k, StringComparer.Ordinal))
        .Concat(FilterDateReference.Expressions.Keys.OrderBy(k => k, StringComparer.Ordinal))
        .Concat(FilterTimeReference.Expressions.Keys.OrderBy(k => k, StringComparer.Ordinal))
        .Concat(FilterCreationReference.Expressions.Keys.OrderBy(k => k, StringComparer.Ordinal))
        .Concat(FilterNamePattern.Expressions.Keys.OrderBy(k => k, StringComparer.Ordinal)).ToList();

    // ---------- JSON ----------

    /// <summary>The node as <c>{op,...}</c> JSON.</summary>
    public JsonObject ToJson() => Kind switch
    {
        RuleKind.Predicate => new JsonObject { ["op"] = "predicate", ["field"] = Field, ["value"] = Value },
        RuleKind.And => new JsonObject { ["op"] = "and", ["children"] = ChildArray() },
        RuleKind.Or => new JsonObject { ["op"] = "or", ["children"] = ChildArray() },
        RuleKind.Not => new JsonObject { ["op"] = "not", ["child"] = Child!.ToJson() },
        _ => new JsonObject { ["op"] = "sections", ["children"] = ChildArray() },
    };
    JsonArray ChildArray() { var a = new JsonArray(); foreach (var c in Children) a.Add(c.ToJson()); return a; }

    /// <summary>The stored <c>query_ast</c> document <c>{version:1,root:{}}</c>.</summary>
    public JsonObject Document() => new() { ["version"] = 1, ["root"] = ToJson() };

    /// <inheritdoc/>
    public bool Equals(FilterRule? other) => other is not null && Rec.Same(ToJson(), other.ToJson());
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as FilterRule);
    /// <inheritdoc/>
    public override int GetHashCode() => Rec.Text(ToJson()).GetHashCode();
    /// <inheritdoc/>
    public override string ToString() => Rec.Text(ToJson());

    /// <summary>Decodes a stored document. Unknown keys or versions are refused (the row itself is never rewritten).</summary>
    public static FilterRule FromDocument(JsonNode? document)
    {
        if (document is not JsonObject doc || TaskRow.NumberOf(doc["version"]) != 1 || doc["root"] is null)
            throw new FilterFailure("This filter version is unsupported. Update Taskfold before editing it.");
        RequireKnownKeys(doc, "version", "root");
        return FromJson(doc["root"], 0);
    }

    static void RequireKnownKeys(JsonObject o, params string[] allowed)
    {
        if (!o.Select(kv => kv.Key).All(allowed.Contains)) throw new FilterFailure("This filter has unsupported settings. Update Taskfold before editing it.");
    }

    /// <summary>Decodes and canonicalises one node.</summary>
    public static FilterRule FromJson(JsonNode? json, int depth = 0)
    {
        if (depth >= 24) throw new FilterFailure("This filter is nested too deeply.");
        var row = json as JsonObject ?? new JsonObject();
        switch (row.StrOr("op"))
        {
            case "predicate": return DecodePredicate(row);
            case "sections":
            {
                RequireKnownKeys(row, "op", "children");
                if (depth != 0 || row["children"] is not JsonArray nodes || nodes.Count is < 2 or > 20) throw new FilterFailure("Separate query lists need 2–20 queries at the top level.");
                return Sections(nodes.Select(n => FromJson(n, depth + 1)).ToList());
            }
            case "and" or "or":
            {
                RequireKnownKeys(row, "op", "children");
                if (row["children"] is not JsonArray nodes || nodes.Count is 0 or > 20) throw new FilterFailure("A filter group needs 1–20 conditions.");
                var rules = nodes.Select(n => FromJson(n, depth + 1)).ToList();
                return row.StrOr("op") == "and" ? And(rules) : Or(rules);
            }
            case "not":
                RequireKnownKeys(row, "op", "child");
                return Not(FromJson(row["child"], depth + 1));
            default: throw new FilterFailure("This filter has an invalid operator.");
        }
    }

    static FilterRule DecodePredicate(JsonObject row)
    {
        RequireKnownKeys(row, "op", "field", "value");
        var field = row.StrOr("field"); var value = row.StrOr("value");
        bool valueIsString = TaskRow.IsString(row["value"]);
        if (!Fields.Contains(field)) throw new FilterFailure($"Unsupported filter field: {field}.");
        if (field is "priority" or "next" or "deadline_next" or "duration_max")
        {
            var max = field == "priority" ? 4 : field == "duration_max" ? 10080 : 3650;
            if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < 1 || n > max) throw new FilterFailure($"Enter a valid number for {field}.");
        }
        if (field is "due" or "before" or "deadline" or "deadline_before" && CivilDay.Parse(value) is null) throw new FilterFailure("Enter a valid YYYY-MM-DD date.");
        if (field == "assigned_by" && !(valueIsString && (value is "me" or "others" or "unknown" || TaskRow.IsUuid(value)))) throw new FilterFailure("Choose who made the assignment, or Unknown history.");
        if (field == "assignee" && value is not ("me" or "unassigned" or "others") && !TaskRow.IsUuid(value)) throw new FilterFailure("Choose an available collaborator.");
        if (field == "completed" && value is not ("true" or "false")) throw new FilterFailure("Choose a valid completion state.");
        if (field is "project" or "project_tree" or "section" or "label" or "assignee" && value.Length == 0) throw new FilterFailure($"Choose a {field} target.");
        if (field == "project_tree" && !(valueIsString && value.Trim().Length > 0 && TaskRow.Scalars(value) <= 400 && !TaskRow.HasControl(value))) throw new FilterFailure("Choose one available project.");
        if (field == "search" && (value.Trim().Length == 0 || TaskRow.Scalars(value) > 400)) throw new FilterFailure("Enter 1–400 characters to search for.");
        if (field is "recurring" or "no_time" or "no_labels" or "assigned" or "root" or "subtask" or "parent" or "shared" or "personal" && !(valueIsString && value.Length == 0))
            throw new FilterFailure("This condition does not take a value.");
        if (FilterDayWindow.Expressions.ContainsKey(field))
        {
            if (!valueIsString || !FilterText.Digits(value) || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > 3650) throw new FilterFailure("Enter 1–3650 days.");
            return Pred(field, n.ToString(CultureInfo.InvariantCulture));
        }
        if (FilterNamePattern.Expressions.ContainsKey(field))
        {
            if (!valueIsString) throw new FilterFailure("Enter a name pattern.");
            return Pred(field, FilterNamePattern.Canonical(value));
        }
        if (FilterCreationReference.Expressions.ContainsKey(field))
        {
            if (!valueIsString) throw new FilterFailure("Enter a creation date or a short date phrase.");
            return Pred(field, FilterCreationReference.Canonical(value));
        }
        if (FilterDateReference.Expressions.ContainsKey(field))
        {
            if (!valueIsString) throw new FilterFailure("Enter a date or a short date phrase.");
            return Pred(field, FilterDateReference.Canonical(value, !field.StartsWith("deadline", StringComparison.Ordinal), FilterClockWindow.Fields.Contains(field)));
        }
        if (FilterTimeReference.Expressions.ContainsKey(field))
        {
            if (!valueIsString) throw new FilterFailure("Enter a time such as 14:00.");
            return Pred(field, FilterTimeReference.Canonical(value));
        }
        return Pred(field, value);
    }

    // ---------- Validation ----------

    /// <summary>Checks the rule against the current catalogs (references, assignment history, sharing, preferences).</summary>
    public void Validate(FilterContext context)
    {
        if (UsesAssignmentHistory && (context.UserId.Length == 0 || !context.Assignments.Available))
            throw new FilterFailure("Assignment history is unavailable. Refresh your workspace before using this filter. Your saved query is unchanged.");
        if (Kind == RuleKind.Predicate && Field is "shared" or "personal")
        {
            if (context.UserId.Length == 0) throw new FilterFailure("Open a workspace before filtering shared or personal work.");
            if (!context.ProjectReferences.Where(p => !p.Unavailable).All(p => p.Shared is not null)) throw new FilterFailure("Sync project sharing before using this filter. Your saved query is unchanged.");
        }
        if (UsesDatePreferences && context.DatePreferences is null) throw new FilterFailure("These date preferences are unsupported. Update Taskfold before editing this filter.");
        switch (Kind)
        {
            case RuleKind.Predicate:
                if (Field == "project_tree" && !FilterProjectTree.Binding(Value, context.ProjectReferences).Ids.Contains(Value))
                    throw new FilterFailure("This project or its hierarchy is unavailable. Choose another project or refresh your projects.");
                if (Field is "project" or "section" or "label")
                {
                    var rows = Field == "project" ? context.Projects : Field == "section" ? context.Sections : context.Labels;
                    if (!rows.Any(r => r.Id() == Value)) throw new FilterFailure("A referenced " + Field + " was deleted or is no longer accessible. Edit the filter to choose another target.");
                }
                break;
            case RuleKind.And or RuleKind.Or or RuleKind.Sections: foreach (var r in Children) r.Validate(context); break;
            case RuleKind.Not: Child!.Validate(context); break;
        }
    }

    // ---------- Structure queries ----------

    /// <summary>True when the rule is an independent query list.</summary>
    public bool HasQuerySections => Kind == RuleKind.Sections;

    bool Any(Func<FilterRule, bool> predicate, Func<FilterRule, bool> leaf)
    {
        return Kind switch
        {
            RuleKind.Predicate => leaf(this),
            RuleKind.Not => predicate(Child!),
            _ => Children.Any(predicate),
        };
    }

    /// <summary>True when a date phrase depends on the account preferences.</summary>
    public bool UsesDatePreferences => Any(r => r.UsesDatePreferences, r => (FilterDateReference.Expressions.ContainsKey(r.Field) || FilterCreationReference.Expressions.ContainsKey(r.Field))
        && FilterDatePhrases.UsesDatePreferences(FilterTimeReference.Split(r.Value)?.Day ?? r.Value));
    /// <summary>True when an elapsed window needs the injected clock.</summary>
    public bool UsesClockWindow => Any(r => r.UsesClockWindow, r => FilterClockWindow.Fields.Contains(r.Field) && FilterClockWindow.Offset(r.Value) is not null);
    /// <summary>True when assignment history is read.</summary>
    public bool UsesAssignmentHistory => Any(r => r.UsesAssignmentHistory, r => r.Field == "assigned_by");
    /// <summary>True when project sharing is read.</summary>
    public bool UsesProjectSharing => Any(r => r.UsesProjectSharing, r => r.Field is "shared" or "personal");
    /// <summary>True when root/subtask/parent are used.</summary>
    public bool UsesTaskHierarchy => Any(r => r.UsesTaskHierarchy, r => r.Field is "root" or "subtask" or "parent");
    /// <summary>True when ordinary query sections use productive work.</summary>
    public bool HasProductiveBranches => Kind == RuleKind.Sections ? Children.Any(r => !r.UsesTaskHierarchy) : !UsesTaskHierarchy;
    /// <summary>True when the parent predicate is used.</summary>
    public bool UsesParentPredicate => Any(r => r.UsesParentPredicate, r => r.Field == "parent");
    /// <summary>True when the query names completion explicitly.</summary>
    public bool IncludesCompletion => Any(r => r.IncludesCompletion, r => r.Field == "completed");

    /// <summary>True when child rows must be offered as candidates.</summary>
    public bool NeedsChildCandidates
    {
        get
        {
            if (Kind == RuleKind.Sections) return Children.Any(r => r.NeedsChildCandidates);
            if (!UsesTaskHierarchy) return false;
            return ChildValue(this) != false;
        }
    }
    static bool? ChildValue(FilterRule rule)
    {
        switch (rule.Kind)
        {
            case RuleKind.Predicate: return rule.Field == "root" ? false : rule.Field is "subtask" or "all" ? true : null;
            case RuleKind.Not: { var v = ChildValue(rule.Child!); return v.HasValue ? !v.Value : null; }
            case RuleKind.And:
            {
                var values = rule.Children.Select(ChildValue).ToList();
                if (values.Contains(false)) return false;
                return values.All(v => v == true) ? true : null;
            }
            default:
            {
                var values = rule.Children.Select(ChildValue).ToList();
                if (values.Contains(true)) return true;
                return values.All(v => v == false) ? false : null;
            }
        }
    }

    /// <summary>Stable per-query keys <c>query:sha256:ordinal</c> for ordering identity.</summary>
    public IReadOnlyList<string> QuerySectionKeys
    {
        get
        {
            if (Kind != RuleKind.Sections) return Array.Empty<string>();
            var occurrences = new Dictionary<string, int>();
            var keys = new List<string>();
            foreach (var query in Children)
            {
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson(query.ToJson())))).ToLowerInvariant();
                occurrences.TryGetValue(digest, out var ordinal); occurrences[digest] = ordinal + 1;
                keys.Add("query:" + digest + ":" + ordinal);
            }
            return keys;
        }
    }

    /// <summary>Compact JSON with sorted keys and escaped slashes, matching Foundation's sorted-keys encoder.</summary>
    public static string CanonicalJson(JsonNode? node)
    {
        var sb = new StringBuilder(); Write(sb, node); return sb.ToString();
    }
    static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null: sb.Append("null"); break;
            case JsonObject o:
                sb.Append('{'); bool first = true;
                foreach (var kv in o.OrderBy(k => k.Key, StringComparer.Ordinal)) { if (!first) sb.Append(','); first = false; WriteString(sb, kv.Key); sb.Append(':'); Write(sb, kv.Value); }
                sb.Append('}'); break;
            case JsonArray a:
                sb.Append('['); for (int i = 0; i < a.Count; i++) { if (i > 0) sb.Append(','); Write(sb, a[i]); } sb.Append(']'); break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String: WriteString(sb, v.GetValue<string>()); break;
            default: sb.Append(node.ToJsonString()); break;
        }
    }
    static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '/': sb.Append("\\/"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); else sb.Append(c); break;
            }
        }
        sb.Append('"');
    }

    // ---------- Name bindings ----------

    /// <summary>Resolves each name pattern / sharing / tree predicate once per catalog.</summary>
    public List<FilterNameBinding> NameBindings(IReadOnlyList<FilterReference> projects, IReadOnlyList<FilterReference> sections, IReadOnlyList<FilterReference> labels, IReadOnlyList<FilterReference>? people = null)
    {
        people ??= Array.Empty<FilterReference>();
        switch (Kind)
        {
            case RuleKind.And or RuleKind.Or or RuleKind.Sections: return Children.SelectMany(c => c.NameBindings(projects, sections, labels, people)).ToList();
            case RuleKind.Not: return Child!.NameBindings(projects, sections, labels, people);
        }
        if (Field is "shared" or "personal")
        {
            var known = projects.GroupBy(p => p.Id).Where(g => g.Count() == 1 && !g.First().Unavailable && g.First().Shared is not null).ToDictionary(g => g.Key, g => g.First());
            return [new FilterNameBinding { Field = Field, Value = Value, Ids = known.Values.Where(p => p.Shared == (Field == "shared")).Select(p => p.Id).ToHashSet(), AvailableIds = known.Keys.ToHashSet() }];
        }
        if (Field == "project_tree") return [FilterProjectTree.Binding(Value, projects)];
        if (!FilterNamePattern.Expressions.ContainsKey(Field)) return [];
        var rows = Field == "project_name" ? projects : Field == "section_name" ? sections : Field == "assignee_name" ? people : labels;
        var matching = rows.Where(r => FilterNamePattern.Matches(r.Name, Value)).ToList();
        return [new FilterNameBinding { Field = Field, Value = Value, Ids = matching.Select(r => r.Id).ToHashSet(), Names = matching.Select(r => r.Name).ToHashSet(), People = Field == "assignee_name" ? matching.ToHashSet() : new() }];
    }

    // ---------- Evaluation ----------

    /// <summary>Completion visibility belongs to each independent query, not the union.</summary>
    public bool ResultMatches(JsonObject task, FilterContext context, string today, string timeZone, bool includeCompleted = false, DateTimeOffset? now = null, IReadOnlySet<string>? parents = null)
    {
        if (Kind == RuleKind.Sections) return Children.Any(r => r.ResultMatches(task, context, today, timeZone, includeCompleted, now, parents));
        return (includeCompleted || IncludesCompletion || !TaskRow.Completed(task)) && Matches(task, today, context.UserId, context.LabelReferences, timeZone, context.ProjectReferences, context.SectionReferences, null, now,
            context.DatePreferences, context.DatePreferences is null, context.PersonReferences, null, context.Assignments, parents);
    }

    /// <summary>
    /// Evaluates the rule against a task row. Unknown (null) results never match. Pass
    /// <paramref name="parents"/> (lower-cased ids of tasks with children) to answer the <c>parent</c> predicate.
    /// </summary>
    public bool Matches(JsonObject task, string today, string userId, IReadOnlyList<FilterReference> labels, string timeZone,
        IReadOnlyList<FilterReference>? projects = null, IReadOnlyList<FilterReference>? sections = null, IReadOnlyList<FilterNameBinding>? nameBindings = null,
        DateTimeOffset? now = null, FilterDatePreferences? datePreferences = null, bool datePreferencesUnsupported = false, IReadOnlyList<FilterReference>? people = null,
        bool? productiveWork = null, AssignmentCatalog? assignments = null, IReadOnlySet<string>? parents = null)
    {
        var env = new Env(today, userId, labels, timeZone, projects ?? Array.Empty<FilterReference>(), sections ?? Array.Empty<FilterReference>(), now,
            datePreferencesUnsupported ? null : datePreferences ?? new FilterDatePreferences(), people ?? Array.Empty<FilterReference>(), assignments ?? new AssignmentCatalog(null), parents);
        return Evaluate(task, env, nameBindings, productiveWork) == true;
    }

    sealed record Env(string Today, string UserId, IReadOnlyList<FilterReference> Labels, string TimeZone, IReadOnlyList<FilterReference> Projects, IReadOnlyList<FilterReference> Sections,
        DateTimeOffset? Now, FilterDatePreferences? Prefs, IReadOnlyList<FilterReference> People, AssignmentCatalog Assignments, IReadOnlySet<string>? Parents);

    static bool IsChildRow(JsonObject t) => t.StrOr("parent_id").Length > 0;

    bool NameReferencesAvailable(JsonObject task, Env e, IReadOnlyList<FilterNameBinding> bindings)
    {
        bool userMissing = e.UserId.Length == 0;
        switch (Kind)
        {
            case RuleKind.Sections: return true;
            case RuleKind.And or RuleKind.Or: return Children.All(r => r.NameReferencesAvailable(task, e, bindings));
            case RuleKind.Not: return Child!.NameReferencesAvailable(task, e, bindings);
        }
        var field = Field; var value = Value;
        if (field is "shared" or "personal")
        {
            if (userMissing || !(task["project_id"] is null || TaskRow.IsString(task["project_id"]))) return false;
            var project = task.StrOr("project_id");
            if (project.Length == 0) return task.StrOr("user_id") == e.UserId;
            return bindings.FirstOrDefault(b => b.Field == field && b.Value == value)?.AvailableIds?.Contains(project) == true;
        }
        if (field == "project_tree")
        {
            var binding = bindings.FirstOrDefault(b => b.Field == field && b.Value == value);
            if (binding is null || !binding.Ids.Contains(value)) return false;
            var id = task.StrOr("project_id");
            return id.Length == 0 || binding.AvailableIds?.Contains(id) == true;
        }
        if (field == "assignee" && value is "me" or "others" && userMissing) return false;
        if (field == "assignee_name")
        {
            if (userMissing) return false;
            var assignee = task.StrOr("assigned_to"); var project = task.StrOr("project_id");
            if (project.Length > 0 && !e.Projects.Any(p => p.Id == project)) return false;
            if (assignee.Length == 0) return true;
            if (project.Length == 0) return false;
            return e.People.Any(p => p.Id == assignee && (p.ProjectId is null || p.ProjectId == project));
        }
        if (FilterNamePattern.Expressions.ContainsKey(field) && task.StrOr("project_id").Length > 0 && !e.Projects.Any(p => p.Id == task.StrOr("project_id"))) return false;
        if (field == "project_name") { var id = task.StrOr("project_id"); return id.Length == 0 || e.Projects.Any(p => p.Id == id); }
        if (field == "section_name") { var id = task.StrOr("section_id"); return id.Length == 0 || e.Sections.Any(s => s.Id == id && (s.ProjectId is null || s.ProjectId == task.StrOr("project_id"))); }
        if (field == "label_name")
            return TaskRow.List(task, "labels").All(stored => TaskRow.IsString(stored) && e.Labels.Any(l => l.Id == TaskRow.TextOf(stored) || l.Name == TaskRow.TextOf(stored)));
        return true;
    }

    bool? Evaluate(JsonObject task, Env e, IReadOnlyList<FilterNameBinding>? supplied, bool? productiveWork)
    {
        if (!HasQuerySections && UsesAssignmentHistory && (!e.Assignments.Available || e.UserId.Length == 0)) return null;
        if (!HasQuerySections && !UsesTaskHierarchy && productiveWork == false) return false;
        if (task.Id().StartsWith("subtask:", StringComparison.Ordinal)) return false;
        if (!HasQuerySections && UsesDatePreferences && e.Prefs is null) return false;
        if (!HasQuerySections && UsesClockWindow && e.Now is null) return false;
        var bindings = supplied ?? NameBindings(e.Projects, e.Sections, e.Labels, e.People);
        if (!NameReferencesAvailable(task, e, bindings)) return false;
        switch (Kind)
        {
            case RuleKind.Sections:
            {
                bool unknown = false;
                foreach (var rule in Children)
                {
                    var r = rule.Evaluate(task, e, bindings, productiveWork);
                    if (r == true) return true; if (r is null) unknown = true;
                }
                return unknown ? null : false;
            }
            case RuleKind.And:
            {
                bool unknown = false;
                foreach (var rule in Children)
                {
                    var r = rule.Evaluate(task, e, bindings, null);
                    if (r == false) return false; if (r is null) unknown = true;
                }
                return unknown ? null : true;
            }
            case RuleKind.Or:
            {
                bool unknown = false;
                foreach (var rule in Children)
                {
                    var r = rule.Evaluate(task, e, bindings, null);
                    if (r == true) return true; if (r is null) unknown = true;
                }
                return unknown ? null : false;
            }
            case RuleKind.Not: { var r = Child!.Evaluate(task, e, bindings, null); return r.HasValue ? !r.Value : null; }
        }
        return EvaluatePredicate(task, e, bindings);
    }

    bool? EvaluatePredicate(JsonObject task, Env e, IReadOnlyList<FilterNameBinding> bindings)
    {
        var field = Field; var value = Value; var today = e.Today; var tz = e.TimeZone;
        string? projected = null;
        string Day() => projected ??= CivilDay.PlannedDay(task, tz);
        var deadline = task.StrOr("deadline_date");
        bool Next(string date)
        {
            if (date.Length == 0 || CivilDay.Parse(today) is not { } start) return false;
            var days = int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 1;
            return string.CompareOrdinal(date, today) >= 0 && string.CompareOrdinal(date, CivilDay.Key(start.AddDays(days))) < 0;
        }
        string Candidate() => field.StartsWith("planned_", StringComparison.Ordinal) ? Day() : field.StartsWith("effective_due_", StringComparison.Ordinal) ? (Day().Length == 0 ? deadline : Day()) : deadline;

        if (FilterDayWindow.Expressions.ContainsKey(field)) return FilterDayWindow.Matches(Candidate(), field, value, today, tz);
        if (FilterTimeReference.Expressions.ContainsKey(field))
        {
            if (FilterTimeReference.Minute(task, tz) is not { } candidate) return false;
            if (field.EndsWith("_before", StringComparison.Ordinal)) return string.CompareOrdinal(candidate, value) < 0;
            if (field.EndsWith("_after", StringComparison.Ordinal)) return string.CompareOrdinal(candidate, value) > 0;
            return candidate == value;
        }
        if (FilterCreationReference.Expressions.ContainsKey(field))
        {
            if (FilterCreationReference.Day(task, tz) is not { } candidate || FilterDateReference.Day(value, today, tz, e.Prefs) is not { } boundary) return false;
            if (field == "created_before") return string.CompareOrdinal(candidate, boundary) < 0;
            if (field == "created_after") return string.CompareOrdinal(candidate, boundary) > 0;
            return candidate == boundary;
        }
        if (FilterDateReference.Expressions.ContainsKey(field))
        {
            if (FilterClockWindow.Fields.Contains(field) && FilterClockWindow.Offset(value) is not null)
            {
                if (FilterClockWindow.Boundary(value, e.Now) is not { } boundary || FilterTimeReference.Start(task, tz) is not { } candidate) return false;
                return field.EndsWith("_after", StringComparison.Ordinal) ? candidate >= boundary.AddSeconds(60) : candidate < boundary;
            }
            if (FilterTimeReference.Split(value) is not null)
            {
                if (FilterTimeReference.Boundary(value, today, tz, e.Prefs) is not { } boundary || FilterTimeReference.Start(task, tz) is not { } candidate) return false;
                if (field.Contains("_before", StringComparison.Ordinal)) return candidate < boundary;
                if (field.EndsWith("_after", StringComparison.Ordinal)) return candidate >= boundary.AddSeconds(60);
                return candidate >= boundary && candidate < boundary.AddSeconds(60);
            }
            if (FilterDateReference.Day(value, today, tz, e.Prefs) is not { } day) return false;
            var cand = Candidate();
            if (cand.Length == 0) return false;
            if (field.Contains("_before", StringComparison.Ordinal)) return string.CompareOrdinal(cand, day) < 0;
            if (field.EndsWith("_after", StringComparison.Ordinal)) return string.CompareOrdinal(cand, day) > 0;
            return cand == day;
        }
        switch (field)
        {
            case "all": return true;
            case "inbox": return task.StrOr("project_id").Length == 0;
            case "today": return Day() == today;
            case "overdue": return Day().Length > 0 && string.CompareOrdinal(Day(), today) < 0;
            case "next": return Next(Day());
            case "no_date": return Day().Length == 0;
            case "priority": return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pr) && TaskRow.Priority(task) == pr;
            case "project_name" or "section_name" or "label_name" or "assignee_name":
            {
                var binding = bindings.FirstOrDefault(b => b.Field == field && b.Value == value);
                if (binding is null) return false;
                if (field == "assignee_name") return binding.People.Any(p => p.Id == task.StrOr("assigned_to") && (p.ProjectId is null || p.ProjectId == task.StrOr("project_id")));
                if (field != "label_name") return binding.Ids.Contains(task.StrOr(field == "project_name" ? "project_id" : "section_id"));
                return TaskRow.List(task, "labels").Any(s => TaskRow.IsString(s) && (binding.Ids.Contains(TaskRow.TextOf(s)) || binding.Names.Contains(TaskRow.TextOf(s))));
            }
            case "shared" or "personal":
            {
                var project = task.StrOr("project_id");
                return project.Length == 0 ? field == "personal" : bindings.FirstOrDefault(b => b.Field == field && b.Value == value)?.Ids.Contains(project) == true;
            }
            case "root": return !IsChildRow(task);
            case "subtask": return IsChildRow(task);
            case "parent": return e.Parents?.Contains(task.Id().ToLowerInvariant()) == true;
            case "project": return task.StrOr("project_id") == value;
            case "project_tree": return bindings.FirstOrDefault(b => b.Field == field && b.Value == value)?.Ids.Contains(task.StrOr("project_id")) == true;
            case "section": return task.StrOr("section_id") == value;
            case "label":
            {
                var labels = TaskRow.List(task, "labels");
                if (labels.Any(l => TaskRow.IsString(l) && TaskRow.TextOf(l) == value)) return true;
                var named = e.Labels.FirstOrDefault(l => l.Id == value);
                return named is not null && labels.Any(l => TaskRow.IsString(l) && TaskRow.TextOf(l) == named.Name);
            }
            case "completed": return TaskRow.Completed(task) == (value == "true");
            case "assigned_by":
            {
                var res = e.Assignments.Resolution(task);
                switch (res.Kind)
                {
                    case "unassigned": return false;
                    case "known":
                        if (value == "unknown") return false;
                        if (value == "others") return !res.Actor.Equals(e.UserId, StringComparison.OrdinalIgnoreCase);
                        return res.Actor.Equals(value == "me" ? e.UserId : value, StringComparison.OrdinalIgnoreCase);
                    default:
                        if (value == "unknown" && res.Reason is AssignmentUnknown.Legacy or AssignmentUnknown.System or AssignmentUnknown.Recurrence or AssignmentUnknown.DeletedActor) return true;
                        return null;
                }
            }
            case "assigned": return task.StrOr("assigned_to").Length > 0;
            case "assignee":
            {
                var assignee = task.StrOr("assigned_to");
                if (value == "others") return assignee.Length > 0 && assignee != e.UserId;
                return assignee == (value == "me" ? e.UserId : value == "unassigned" ? "" : value);
            }
            case "due": return Day() == value;
            case "before": return Day().Length > 0 && string.CompareOrdinal(Day(), value) < 0;
            case "deadline_today": return deadline == today;
            case "deadline_overdue": return deadline.Length > 0 && string.CompareOrdinal(deadline, today) < 0;
            case "deadline_next": return Next(deadline);
            case "no_deadline": return deadline.Length == 0;
            case "deadline": return deadline == value;
            case "deadline_before": return deadline.Length > 0 && string.CompareOrdinal(deadline, value) < 0;
            case "duration_max": return TaskRow.Duration(task) is { } d && d <= (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var mx) ? mx : 0);
            case "no_estimate": return TaskRow.Duration(task) is null;
            case "search":
            {
                var content = FilterText.FoldString(TaskRow.Title(task) + " " + task.StrOr("description"));
                var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(FilterText.FoldString).ToList();
                return words.Count > 0 && words.All(w => w.Length > 0 && content.Contains(w, StringComparison.Ordinal));
            }
            case "recurring": return task.Bool("is_recurring");
            case "no_time": return task.StrOr("due_time").Length == 0;
            case "no_labels": return TaskRow.List(task, "labels").Count == 0;
            default: return false;
        }
    }

    // ---------- Capture defaults ----------

    /// <summary>
    /// Only explicit creation fields common to every OR branch become capture defaults. Relative windows,
    /// negation and estimates never invent a date or duration. A null value is JSON null.
    /// </summary>
    public Dictionary<string, JsonNode?> CaptureDefaults(FilterContext context, string today, string? timeZone = null)
    {
        timeZone ??= TimeZoneInfo.Local.Id;
        switch (Kind)
        {
            case RuleKind.Not: return new();
            case RuleKind.And:
            {
                var result = new Dictionary<string, JsonNode?>(); var conflicts = new HashSet<string>();
                foreach (var rule in Children)
                    foreach (var (field, value) in rule.CaptureDefaults(context, today, timeZone))
                    {
                        if (field == "labels" && result.TryGetValue(field, out var old))
                        {
                            var merged = new JsonArray();
                            foreach (var t in ((old as JsonArray)?.Select(TaskRow.TextOf) ?? []).Concat((value as JsonArray)?.Select(TaskRow.TextOf) ?? []).Distinct().OrderBy(s => s, StringComparer.Ordinal)) merged.Add(t);
                            result[field] = merged;
                        }
                        else if (result.TryGetValue(field, out var prev) && !Rec.Same(prev, value)) conflicts.Add(field);
                        else result[field] = value?.DeepClone();
                    }
                foreach (var f in conflicts) result.Remove(f);
                return result;
            }
            case RuleKind.Or or RuleKind.Sections:
            {
                if (Children.Count == 0) return new();
                var defaults = Children[0].CaptureDefaults(context, today, timeZone);
                foreach (var rule in Children.Skip(1))
                {
                    var branch = rule.CaptureDefaults(context, today, timeZone);
                    defaults = defaults.Where(kv => branch.TryGetValue(kv.Key, out var b) && Rec.Same(b, kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
                }
                return defaults;
            }
        }
        var d = new Dictionary<string, JsonNode?>();
        switch (Field)
        {
            case "project": d["project_id"] = Value; break;
            case "section":
            {
                var section = context.Sections.FirstOrDefault(s => s.Id() == Value);
                if (section is null) break;
                d["section_id"] = Value; d["project_id"] = section["project_id"]?.DeepClone(); break;
            }
            case "inbox": d["project_id"] = null; break;
            case "priority": d["priority"] = int.TryParse(Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 4; break;
            case "label": d["labels"] = new JsonArray(JsonValue.Create(TaskRow.TextOf(context.Labels.FirstOrDefault(l => l.Id() == Value)?["name"]) is { Length: > 0 } nm ? nm : Value)); break;
            case "planned_on" or "deadline_on":
            {
                if (FilterTimeReference.Split(Value) is not null) break;
                if (FilterDateReference.Day(Value, today, timeZone, context.DatePreferences) is not { } day) break;
                d[Field == "planned_on" ? "due_date" : "deadline_date"] = day; break;
            }
            case "today": d["due_date"] = today; break;
            case "due": d["due_date"] = Value; break;
            case "no_date": d["due_date"] = null; break;
            case "deadline_today": d["deadline_date"] = today; break;
            case "deadline": d["deadline_date"] = Value; break;
        }
        return d;
    }

    // ---------- Presentation ----------

    string Person(FilterContext c, string id) => c.People.FirstOrDefault(p => p.Id().Equals(id, StringComparison.OrdinalIgnoreCase))?.StrOr("display_name") ?? "";

    /// <summary>Native heading text; never changes the stored predicate.</summary>
    public string SectionTitle(FilterContext context)
    {
        switch (Kind)
        {
            case RuleKind.And: return string.Join(" AND ", Children.Select(r => "(" + r.SectionTitle(context) + ")"));
            case RuleKind.Or: return string.Join(" OR ", Children.Select(r => "(" + r.SectionTitle(context) + ")"));
            case RuleKind.Not: return "NOT (" + Child!.SectionTitle(context) + ")";
            case RuleKind.Sections: return Expression(context);
        }
        switch (Field)
        {
            case "assignee_name": return "Assigned name matches “" + Value + "”";
            case "shared": return "Shared projects";
            case "personal": return "Personal work";
            case "assigned": return "Assigned tasks";
            case "assigned_by":
            {
                if (Value == "me") return "Assigned by me";
                if (Value == "others") return "Assigned by others";
                if (Value == "unknown") return "Unknown assignment history";
                var name = Person(context, Value);
                return name.Length == 0 ? "Assigned by unavailable collaborator" : "Assigned by " + name;
            }
            case "assignee":
            {
                if (Value == "me") return "Assigned to me";
                if (Value == "others") return "Assigned to others";
                if (Value == "unassigned") return "Unassigned tasks";
                var person = context.People.FirstOrDefault(p => p.Id().Equals(Value, StringComparison.OrdinalIgnoreCase));
                if (person is null) return "Assigned to unavailable collaborator";
                var name = person.StrOr("display_name").Length == 0 ? person.StrOr("email") : person.StrOr("display_name");
                return name.Length == 0 ? "Assigned to unavailable collaborator" : "Assigned to " + name;
            }
            default: return Expression(context);
        }
    }

    /// <summary>The editable query expression that parses back to this rule.</summary>
    public string Expression(FilterContext context)
    {
        switch (Kind)
        {
            case RuleKind.Sections: return string.Join(", ", Children.Select(r => r.Expression(context)));
            case RuleKind.And: return string.Join(" AND ", Children.Select(r => "(" + r.Expression(context) + ")"));
            case RuleKind.Or: return string.Join(" OR ", Children.Select(r => "(" + r.Expression(context) + ")"));
            case RuleKind.Not: return "NOT (" + Child!.Expression(context) + ")";
        }
        var field = Field; var value = Value; var q = FilterText.Quote;
        if (FilterDayWindow.Expressions.TryGetValue(field, out var win)) return win + ":" + q((field.EndsWith("_past_days", StringComparison.Ordinal) ? "-" : "") + value + " days");
        if (FilterDateReference.Expressions.TryGetValue(field, out var n1) || FilterTimeReference.Expressions.TryGetValue(field, out n1) || FilterCreationReference.Expressions.TryGetValue(field, out n1) || FilterNamePattern.Expressions.TryGetValue(field, out n1))
            return n1 + ":" + q(value);
        switch (field)
        {
            case "root" or "subtask" or "parent" or "shared" or "personal": return field;
            case "assigned": return "assigned";
            case "all": return "all";
            case "inbox": return "inbox";
            case "no_date": return "no date";
            case "priority": return "p" + value;
            case "next": return $"next {value} days";
            case "project_tree": return "project-tree:" + q(context.Name("project", value));
            case "project" or "section" or "label": return field + ":" + q(context.Name(field, value));
            case "completed": return value == "true" ? "completed" : "open";
            case "assigned_by": return "assigned-by:" + value;
            case "assignee": return "assignee:" + value;
            case "deadline_today": return "deadline:today";
            case "deadline_overdue": return "deadline:overdue";
            case "deadline_next": return "deadline:next" + value;
            case "no_deadline": return "no deadline";
            case "duration_max": return "duration<=" + value;
            case "no_estimate": return "no estimate";
            case "search": return "search:" + q(value);
            case "no_time": return "no time";
            case "no_labels": return "no labels";
            case "deadline_before": return "deadline-before:" + value;
            case "due" or "before" or "deadline": return field + ":" + value;
            default: return field;
        }
    }

    /// <summary>Plain-language review summary preserving Boolean grouping and completion visibility.</summary>
    public string ReviewSummary(FilterContext context, bool includeCompleted)
    {
        if (Kind == RuleKind.Sections)
            return string.Join("; ", Children.Select((r, i) => $"List {i + 1}: (" + r.ReviewSummary(context, includeCompleted) + ")"));
        var meaning = ReviewCondition(context);
        if (!includeCompleted && !IncludesCompletion)
        {
            if (Is("all")) return "Unfinished tasks";
            return "Unfinished tasks only. " + meaning;
        }
        return meaning;
    }

    static string ReviewMinutes(int value) => value % 60 == 0 ? $"{value / 60} " + (value == 60 ? "hour" : "hours") : $"{value} " + (value == 1 ? "minute" : "minutes");

    string ReviewCondition(FilterContext context)
    {
        switch (Kind)
        {
            case RuleKind.And:
            {
                if (Children.Count == 2 && Children.Any(r => r.Kind == RuleKind.Not && r.Child!.Is("no_estimate", "")))
                {
                    var maxima = Children.Where(r => r.Kind == RuleKind.Not && r.Child!.Is("duration_max") && int.TryParse(r.Child.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _)).Select(r => int.Parse(r.Child!.Value)).ToList();
                    if (maxima.Count > 0 && maxima[0] is >= 1 and < 10080) return "Estimate at least " + ReviewMinutes(maxima[0] + 1);
                }
                return "All of: " + string.Join("; ", Children.Select(r => "(" + r.ReviewCondition(context) + ")"));
            }
            case RuleKind.Or: return "Any of: " + string.Join("; ", Children.Select(r => "(" + r.ReviewCondition(context) + ")"));
            case RuleKind.Not:
                if (Child!.Is("no_estimate", "")) return "Has an estimate";
                return "Not: (" + Child.ReviewCondition(context) + ")";
            case RuleKind.Sections: return ReviewSummary(context, true);
        }
        var field = Field; var value = Value; string Quoted(string t) => "“" + t + "”";
        var flags = new Dictionary<string, string> { ["all"] = "All tasks", ["inbox"] = "In Inbox", ["today"] = "Planned today", ["overdue"] = "Planned before today", ["no_date"] = "No planned date", ["no_deadline"] = "No deadline", ["no_estimate"] = "No estimate", ["recurring"] = "Repeating tasks", ["no_time"] = "No planned time", ["no_labels"] = "No labels", ["root"] = "Main tasks", ["subtask"] = "Subtasks", ["parent"] = "Tasks with subtasks", ["shared"] = "Shared projects", ["personal"] = "Personal work", ["assigned"] = "Assigned tasks", ["deadline_today"] = "Deadline today", ["deadline_overdue"] = "Deadline before today" };
        if (flags.TryGetValue(field, out var flag)) return flag;
        if (field == "completed") return value == "true" ? "Completed tasks" : "Unfinished tasks";
        if (field == "priority") return "Priority " + value;
        if (field == "duration_max" && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mins) && mins is >= 1 and <= 10080) return "Estimate at most " + ReviewMinutes(mins);
        if (field == "project_tree") return "In project " + Quoted(context.Name("project", value)) + " and its subprojects";
        if (field is "project" or "section" or "label") return (field == "label" ? "Has label " : "In " + field + " ") + Quoted(context.Name(field, value));
        if (field is "assignee" or "assigned_by")
        {
            bool isSelf = value == context.UserId || (field == "assigned_by" && value.Equals(context.UserId, StringComparison.OrdinalIgnoreCase));
            if (context.UserId.Length > 0 && isSelf) return field == "assignee" ? "Assigned to me" : "Assigned by me";
            return SectionTitle(context);
        }
        if (field == "search") return "Every word appears in the title or notes: " + Quoted(value);
        var names = new Dictionary<string, string> { ["project_name"] = "Project name matches", ["section_name"] = "Section name matches", ["label_name"] = "Label name matches", ["assignee_name"] = "Assigned name matches" };
        if (names.TryGetValue(field, out var nm)) return nm + " " + Quoted(value);
        if (field is "next" or "deadline_next") return (field == "next" ? "Planned" : "Deadline") + $" in a {value}-day window including today";
        if (FilterDayWindow.Expressions.ContainsKey(field))
        {
            var label = field.StartsWith("planned_", StringComparison.Ordinal) ? "Planned date" : field.StartsWith("effective_due_", StringComparison.Ordinal) ? "Effective due date" : "Deadline";
            return label + (field.EndsWith("_past_days", StringComparison.Ordinal) ? $" in the previous {value} days, excluding today" : $" in a {value}-day window including today");
        }
        var dates = new Dictionary<string, string> { ["due"] = "Planned on", ["before"] = "Planned before", ["deadline"] = "Deadline on", ["deadline_before"] = "Deadline before", ["planned_on"] = "Planned on", ["planned_before"] = "Planned before", ["planned_after"] = "Planned after", ["effective_due_on"] = "Effective due date on", ["effective_due_before"] = "Effective due date before", ["effective_due_after"] = "Effective due date after", ["deadline_on"] = "Deadline on", ["deadline_before_day"] = "Deadline before", ["deadline_after"] = "Deadline after", ["planned_time_on"] = "Planned time at", ["planned_time_before"] = "Planned time before", ["planned_time_after"] = "Planned time after", ["created_on"] = "Created on", ["created_before"] = "Created before", ["created_after"] = "Created after" };
        if (dates.TryGetValue(field, out var dl)) return dl + " " + Quoted(value);
        return "Condition " + Quoted(field) + ": " + Quoted(value);
    }
}
