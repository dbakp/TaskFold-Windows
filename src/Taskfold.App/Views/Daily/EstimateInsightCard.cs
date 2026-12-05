using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// How the person's estimates compare with the time tasks took (Core <see cref="EstimateAccuracy"/>). Personal and calm: one
/// sentence and its basis, no score, no streak. Shown only once there are enough finished tasks to say something honest.
/// </summary>
public static class EstimateInsightCard
{
    /// <summary>The reading from the rows: finished tasks with an estimate and recorded Focus time, or null when it is not reliable yet.</summary>
    public static EstimateAccuracy? Reading(AppHost host, DateTimeOffset? now = null)
    {
        var totals = ActualTime.Totals(host.Rows("view_orders"), host.UserId);
        var reading = EstimateAccuracy.Reading(host.Rows("tasks"), totals, now ?? DateTimeOffset.Now);
        return reading is { IsReliable: true } ? reading : null;
    }

    public static Control? Build(EstimateAccuracy? accuracy)
    {
        if (accuracy?.Message is not { } message) return null;
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(Ui.Text("Estimates", "meta"));
        stack.Children.Add(new TextBlock { Text = message, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextPrimary"));
        if (accuracy.Detail is { } detail) stack.Children.Add(Ui.Text(detail, "secondary", size: 12.5, wrap: true));
        var card = new Border { Padding = new Thickness(18), CornerRadius = new CornerRadius(16), Child = stack, Tag = "estimateInsightCard" }.Res(Border.BackgroundProperty, "Cell");
        Avalonia.Automation.AutomationProperties.SetName(card, "Estimates. " + message + ". " + (accuracy.Detail ?? ""));
        return card;
    }
}
