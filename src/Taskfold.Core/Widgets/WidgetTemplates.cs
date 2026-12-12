using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The Adaptive Card (schema 1.5) the Windows widgets board renders, and the data that fills it. One template serves all twelve widgets:
/// a header (title, subtitle, big figure), an optional message and hint, task rows, a week chart, figures, a footer and buttons. What
/// appears is decided by the data (<c>hasItems</c>, <c>hasBars</c>…), so a widget is a <see cref="WidgetCard"/> and nothing more.
/// The widgets host expands the <c>${…}</c> bindings and <c>$data</c> repeats itself (Adaptive Cards templating).
/// </summary>
public static class WidgetTemplates
{
    /// <summary>The template. Static: the provider sends it with every update.</summary>
    public const string Template = """
    {
      "type": "AdaptiveCard",
      "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
      "version": "1.5",
      "selectAction": { "type": "Action.OpenUrl", "url": "${url}" },
      "body": [
        {
          "type": "ColumnSet",
          "columns": [
            {
              "type": "Column", "width": "stretch",
              "items": [
                { "type": "TextBlock", "text": "${title}", "weight": "Bolder", "size": "Medium", "wrap": true, "maxLines": 2 },
                { "type": "TextBlock", "text": "${subtitle}", "isSubtle": true, "size": "Small", "spacing": "None", "wrap": true, "$when": "${hasSubtitle}" }
              ]
            },
            {
              "type": "Column", "width": "auto", "$when": "${hasHeadline}",
              "items": [
                { "type": "TextBlock", "text": "${headline}", "size": "ExtraLarge", "weight": "Bolder", "color": "Accent", "horizontalAlignment": "Right" },
                { "type": "TextBlock", "text": "${caption}", "isSubtle": true, "size": "Small", "spacing": "None", "horizontalAlignment": "Right", "$when": "${hasCaption}" }
              ]
            }
          ]
        },
        { "type": "TextBlock", "text": "${message}", "weight": "Bolder", "size": "Medium", "wrap": true, "maxLines": 6, "spacing": "Medium", "$when": "${hasMessage}" },
        { "type": "TextBlock", "text": "${hint}", "isSubtle": true, "size": "Small", "wrap": true, "maxLines": 3, "spacing": "Small", "$when": "${hasHint}" },
        {
          "type": "Container", "spacing": "Small", "$when": "${hasItems}",
          "items": [
            {
              "type": "ColumnSet", "$data": "${items}", "spacing": "Small",
              "selectAction": { "type": "Action.OpenUrl", "url": "${url}" },
              "columns": [
                { "type": "Column", "width": "auto", "items": [ { "type": "TextBlock", "text": "●", "color": "${tone}", "size": "Small" } ] },
                {
                  "type": "Column", "width": "stretch",
                  "items": [
                    { "type": "TextBlock", "text": "${title}", "wrap": false, "maxLines": 1, "weight": "Bolder", "size": "Small" },
                    { "type": "TextBlock", "text": "${detail}", "isSubtle": true, "size": "Small", "spacing": "None", "wrap": false, "maxLines": 1, "$when": "${hasDetail}" }
                  ]
                },
                { "type": "Column", "width": "auto", "$when": "${hasTrailing}", "items": [ { "type": "TextBlock", "text": "${trailing}", "isSubtle": true, "size": "Small", "horizontalAlignment": "Right" } ] }
              ]
            }
          ]
        },
        { "type": "TextBlock", "text": "+${more} more", "isSubtle": true, "size": "Small", "spacing": "Small", "$when": "${hasMore}" },
        {
          "type": "ColumnSet", "spacing": "Medium", "$when": "${hasBars}",
          "columns": [
            {
              "type": "Column", "$data": "${bars}", "width": "stretch",
              "items": [
                { "type": "TextBlock", "text": "${count}", "size": "Small", "weight": "Bolder", "horizontalAlignment": "Center" },
                { "type": "TextBlock", "text": "${glyph}", "size": "ExtraLarge", "color": "Accent", "horizontalAlignment": "Center", "spacing": "None" },
                { "type": "TextBlock", "text": "${label}", "size": "Small", "isSubtle": true, "horizontalAlignment": "Center", "spacing": "None" }
              ]
            }
          ]
        },
        {
          "type": "ColumnSet", "spacing": "Medium", "$when": "${hasMetrics}",
          "columns": [
            {
              "type": "Column", "$data": "${metrics}", "width": "stretch",
              "items": [
                { "type": "TextBlock", "text": "${label}", "size": "Small", "isSubtle": true },
                { "type": "TextBlock", "text": "${value}", "weight": "Bolder", "spacing": "None" }
              ]
            }
          ]
        },
        { "type": "TextBlock", "text": "${footer}", "isSubtle": true, "size": "Small", "spacing": "Medium", "wrap": true, "$when": "${hasFooter}" }
      ],
      "actions": [
        { "type": "Action.OpenUrl", "$data": "${actions}", "title": "${title}", "url": "${url}" },
        { "type": "Action.Execute", "$data": "${choices}", "title": "${title}", "verb": "choose", "data": { "choice": "${id}" } }
      ]
    }
    """;

    /// <summary>Rows shown per size: the Mac shows two on its small and medium widgets and seven on its large one; the board's small and medium are both 192 px tall.</summary>
    public static int ItemLimit(WidgetSize size) => size switch { WidgetSize.Small => 2, WidgetSize.Medium => 2, _ => WidgetCardBuilder.MaxItems };

    /// <summary>Choices (buttons) shown per size on a "choose" card.</summary>
    public static int ChoiceLimit(WidgetSize size) => size switch { WidgetSize.Small => 3, WidgetSize.Medium => 4, _ => 8 };

    const string Glyphs = "▁▂▃▄▅▆▇█";

    /// <summary>The block that stands for a bar of <paramref name="percent"/> of the tallest; "·" for none.</summary>
    public static string Glyph(int percent) => percent <= 0 ? "·" : Glyphs[Math.Clamp(percent * Glyphs.Length / 101, 0, Glyphs.Length - 1)].ToString();

    /// <summary>The data the template binds to, trimmed to what fits <paramref name="size"/>.</summary>
    public static JsonObject Data(WidgetCard card, WidgetSize size)
    {
        var limit = ItemLimit(size);
        var items = card.Items.Take(limit).ToList();
        var more = Math.Max(0, card.Total - items.Count);
        var choices = card.Choices.Take(ChoiceLimit(size)).ToList();
        var bars = new JsonArray();
        foreach (var b in card.Bars) bars.Add(new JsonObject { ["label"] = b.Label, ["count"] = b.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["glyph"] = Glyph(b.Percent) });
        var itemNodes = new JsonArray();
        foreach (var t in items)
            itemNodes.Add(new JsonObject
            {
                ["title"] = t.Title, ["detail"] = t.Detail, ["trailing"] = t.Trailing, ["tone"] = t.Tone, ["url"] = t.Url,
                ["hasDetail"] = t.Detail.Length > 0 && size != WidgetSize.Small, ["hasTrailing"] = t.Trailing.Length > 0,
            });
        var metrics = new JsonArray();
        foreach (var m in card.Metrics) metrics.Add(new JsonObject { ["label"] = m.Label, ["value"] = m.Value });
        var actions = new JsonArray();
        foreach (var a in card.Actions.Take(size == WidgetSize.Small ? 1 : 2)) actions.Add(new JsonObject { ["title"] = a.Title, ["url"] = a.Url });
        var choiceNodes = new JsonArray();
        foreach (var c in choices) choiceNodes.Add(new JsonObject { ["id"] = c.Id, ["title"] = c.Title });
        // The 192 px tall small card has room for one of rows, figures or chart: rows win, then figures.
        var showMetrics = card.Metrics.Count > 0 && (size != WidgetSize.Small || card.Items.Count == 0);
        var showBars = card.Bars.Count > 0 && (size != WidgetSize.Small || (card.Items.Count == 0 && card.Metrics.Count == 0));
        return new JsonObject
        {
            ["url"] = card.Url, ["title"] = card.Title, ["subtitle"] = card.Subtitle, ["headline"] = card.Headline, ["caption"] = card.HeadlineCaption,
            ["message"] = card.Message, ["hint"] = card.Hint, ["footer"] = card.Footer,
            ["hasSubtitle"] = card.Subtitle.Length > 0, ["hasHeadline"] = card.Headline.Length > 0, ["hasCaption"] = card.HeadlineCaption.Length > 0 && size != WidgetSize.Small,
            ["hasMessage"] = card.Message.Length > 0, ["hasHint"] = card.Hint.Length > 0, ["hasFooter"] = card.Footer.Length > 0 && size != WidgetSize.Small,
            ["items"] = itemNodes, ["hasItems"] = items.Count > 0, ["more"] = more, ["hasMore"] = more > 0,
            ["bars"] = bars, ["hasBars"] = showBars, ["metrics"] = metrics, ["hasMetrics"] = showMetrics,
            ["actions"] = actions, ["choices"] = choiceNodes,
        };
    }
}
