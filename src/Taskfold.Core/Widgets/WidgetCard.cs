using System.Text.Json;
using System.Text.Json.Serialization;

namespace Taskfold.Core;

/// <summary>What a card shows.</summary>
public enum WidgetState
{
    /// <summary>Normal content.</summary>
    Ready,
    /// <summary>Nothing to show: the card carries an encouraging message.</summary>
    Empty,
    /// <summary>The app has not published data yet (or is signed out): the card asks to open Taskfold.</summary>
    OpenApp,
    /// <summary>The widget needs a list, note or project picked: the card offers the choices.</summary>
    Choose,
}

/// <summary>One task or row on a card. <see cref="Accent"/> is the project's hex colour; <see cref="Tone"/> an Adaptive Card colour name.</summary>
public sealed record WidgetItem(string Title, string Detail, string Accent, string Url, string Trailing = "", string Tone = "Accent");

/// <summary>One bar of the week chart.</summary>
public sealed record WidgetBar(string Label, int Count, int Percent);

/// <summary>One labelled figure (the capacity numbers).</summary>
public sealed record WidgetMetric(string Label, string Value);

/// <summary>A thing a widget can be pointed at: a project, label, saved filter or note.</summary>
public sealed record WidgetChoice(string Id, string Title, string Subtitle);

/// <summary>A button on a card; it opens a <c>taskfold://</c> link.</summary>
public sealed record WidgetAction(string Title, string Url);

/// <summary>
/// Everything one widget shows, already decided: text, rows, figures and links. It is the single description both the Windows widget
/// (rendered as an Adaptive Card by <see cref="WidgetTemplates"/>) and the off-screen preview draw. Built by
/// <see cref="WidgetCardBuilder"/> from the local store; it never contains more than the card prints.
/// </summary>
public sealed record WidgetCard
{
    /// <summary>The widget's definition id (<c>TaskfoldToday</c>…).</summary>
    public string Id { get; init; } = "";
    public WidgetState State { get; init; } = WidgetState.Ready;
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    /// <summary>The big figure at the top right ("4", "62%", "1h 30m", "14:35").</summary>
    public string Headline { get; init; } = "";
    public string HeadlineCaption { get; init; } = "";
    /// <summary>The main sentence: a focus task's title, a note's text, or the empty-state headline.</summary>
    public string Message { get; init; } = "";
    /// <summary>A quieter line under the message.</summary>
    public string Hint { get; init; } = "";
    public IReadOnlyList<WidgetItem> Items { get; init; } = [];
    /// <summary>How many rows matched, which can be more than <see cref="Items"/> holds (a card keeps the first seven).</summary>
    public int Total { get; init; }
    public IReadOnlyList<WidgetBar> Bars { get; init; } = [];
    public IReadOnlyList<WidgetMetric> Metrics { get; init; } = [];
    public IReadOnlyList<WidgetChoice> Choices { get; init; } = [];
    public IReadOnlyList<WidgetAction> Actions { get; init; } = [];
    public string Footer { get; init; } = "";
    /// <summary>Where tapping the card goes.</summary>
    public string Url { get; init; } = "taskfold://today";
    /// <summary>The tint of the header figure, a hex colour.</summary>
    public string Accent { get; init; } = "#2F5BD3";
    /// <summary>When the card stops being true (a focus session ends); the provider then shows <see cref="Expired"/>.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    public WidgetCard? Expired { get; init; }

    /// <summary>The card to show at <paramref name="now"/>: the expired variant once <see cref="ExpiresAt"/> has passed.</summary>
    public WidgetCard At(DateTimeOffset now) => ExpiresAt is { } at && now >= at && Expired is not null ? Expired : this;
}

/// <summary>The cards of a widget that shows one chosen thing, with the choices and a card for each.</summary>
public sealed record WidgetChoiceSet
{
    public IReadOnlyList<WidgetChoice> Choices { get; init; } = [];
    public IReadOnlyDictionary<string, WidgetCard> Cards { get; init; } = new Dictionary<string, WidgetCard>();
}

/// <summary>
/// What the app publishes for the widget provider: one file, rewritten whenever the data changes. The provider reads it and renders
/// templates; it never opens the store, so the widgets work (as of the last publish) while Taskfold is closed.
/// </summary>
public sealed record WidgetSnapshot
{
    /// <summary>The file format version.</summary>
    public const int CurrentVersion = 1;
    /// <summary>Cards older than this show "Open Taskfold to refresh" (the Mac's rule).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    public int Version { get; init; } = CurrentVersion;
    public DateTimeOffset? UpdatedAt { get; init; }
    /// <summary>One card per widget that has a single card, by definition id.</summary>
    public IReadOnlyDictionary<string, WidgetCard> Cards { get; init; } = new Dictionary<string, WidgetCard>();
    /// <summary>The widgets that show a chosen thing, by definition id.</summary>
    public IReadOnlyDictionary<string, WidgetChoiceSet> Choosable { get; init; } = new Dictionary<string, WidgetChoiceSet>();

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The snapshot as JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>Reads a snapshot; an unreadable or newer file gives <see cref="Empty"/> (the cards then ask to open Taskfold).</summary>
    public static WidgetSnapshot FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try { return JsonSerializer.Deserialize<WidgetSnapshot>(json, Options) is { Version: CurrentVersion } s ? s : Empty; }
        catch (JsonException) { return Empty; }
    }

    /// <summary>No data: every widget asks to open Taskfold.</summary>
    public static WidgetSnapshot Empty { get; } = new();

    /// <summary>The card a widget instance shows: its single card, or the card of the choice made for it (or the choose card).</summary>
    public WidgetCard CardFor(string definitionId, string? choiceId, DateTimeOffset now)
    {
        var definition = WidgetCatalog.FromId(definitionId);
        if (definition is null) return WidgetCardBuilder.OpenApp(WidgetKind.Today);
        if (UpdatedAt is null) return WidgetCardBuilder.OpenApp(definition.Kind);
        WidgetCard card;
        if (definition.NeedsChoice)
        {
            if (!Choosable.TryGetValue(definitionId, out var set)) return WidgetCardBuilder.OpenApp(definition.Kind);
            card = choiceId is not null && set.Cards.TryGetValue(choiceId, out var chosen)
                ? chosen
                : WidgetCardBuilder.ChooseCard(definition.Kind, set.Choices, choiceId is not null);
        }
        else card = Cards.TryGetValue(definitionId, out var single) ? single : WidgetCardBuilder.OpenApp(definition.Kind);
        card = card.At(now);
        return now - UpdatedAt > StaleAfter && card.State != WidgetState.Choose ? card with { Footer = "Open Taskfold to refresh" } : card;
    }
}
