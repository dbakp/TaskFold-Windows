using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Row builders shared by the port of the Swift parity tests.</summary>
public static class R
{
    /// <summary>Builds a row from key/value tuples.</summary>
    public static JsonObject O(params (string Key, JsonNode? Value)[] fields)
    {
        var o = new JsonObject();
        foreach (var (k, v) in fields) o[k] = v?.DeepClone();
        return o;
    }

    /// <summary>A task row with the Swift fixture defaults.</summary>
    public static JsonObject Task(string id, params (string Key, JsonNode? Value)[] fields)
    {
        var row = O(("id", id), ("title", id), ("completed", false), ("priority", 4));
        foreach (var (k, v) in fields) row[k] = v?.DeepClone();
        return row;
    }

    /// <summary>A named catalog row.</summary>
    public static JsonObject Named(string id, string name, params (string Key, JsonNode? Value)[] fields)
    {
        var row = O(("id", id), ("name", name));
        foreach (var (k, v) in fields) row[k] = v?.DeepClone();
        return row;
    }

    /// <summary>A string array node.</summary>
    public static JsonArray A(params string[] items) { var a = new JsonArray(); foreach (var i in items) a.Add(JsonValue.Create(i)); return a; }

    /// <summary>Ids of rows.</summary>
    public static List<string> Ids(IEnumerable<JsonObject> rows) => rows.Select(r => r.Id()).ToList();

    /// <summary>Parses an ISO instant.</summary>
    public static DateTimeOffset T(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Context shared by the filter tests (mirrors the Swift FilterTests fixtures).</summary>
public abstract class FilterTestBase
{
    /// <summary>Work project, one section, one label, user "owner".</summary>
    protected FilterContext Ctx = new()
    {
        Projects = { R.Named("work-id", "Work") }, Sections = { R.Named("section-id", "Next steps") }, Labels = { R.Named("waiting-id", "waiting") }, UserId = "owner",
    };

    /// <summary>Parses with the fixture or a supplied context.</summary>
    protected FilterRule Parse(string input, FilterContext? context = null) => new FilterParser(input, context ?? Ctx).Parse();

    /// <summary>Evaluates with today 2026-10-05 for owner.</summary>
    protected bool Matches(FilterRule rule, JsonObject row, IReadOnlyList<FilterReference>? labels = null, string zone = "Europe/Copenhagen")
        => rule.Matches(row, "2026-10-05", "owner", labels ?? [new FilterReference("waiting-id", "waiting")], zone);

    /// <summary>Plain fixture task.</summary>
    protected static JsonObject Task(string id, params (string Key, JsonNode? Value)[] fields) => R.Task(id, fields);

    /// <summary>Asserts a parse fails with FilterFailure.</summary>
    protected void Fails(string input, FilterContext? context = null) => Assert.Throws<FilterFailure>(() => Parse(input, context));

    /// <summary>Document round trip and expression round trip.</summary>
    protected void RoundTrips(FilterRule rule, FilterContext? context = null)
    {
        Assert.Equal(rule, FilterRule.FromDocument(rule.Document()));
        Assert.Equal(rule, Parse(rule.Expression(context ?? Ctx), context));
    }
}
