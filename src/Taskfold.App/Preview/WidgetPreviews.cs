using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Widgets;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// Off-screen previews of the widgets: every widget's card data (from the fixture workspace, through the same builder the app publishes
/// with) drawn at the board's sizes, the "choose" cards, the empty states, and the taskbar count badge.
/// </summary>
public static class WidgetPreviews
{
    static string Dir(string name) => Path.Combine(Path.GetTempPath(), "taskfold-preview-widgets-" + name + Environment.ProcessId);

    /// <summary>Fixed clock so a capture does not depend on when it runs.</summary>
    static WidgetInputs Inputs(AppHost host, bool withFocus = true)
    {
        var now = new DateTimeOffset(host.Today.ToDateTime(new TimeOnly(10, 0)), TimeZoneInfo.Local.GetUtcOffset(host.Today.ToDateTime(new TimeOnly(10, 0))));
        var read = WidgetData.Read(host, now);
        return new WidgetInputs
        {
            Source = read.Source, Today = read.Today, Zone = read.Zone, Now = now, HideTitles = false,
            CapacityToday = new WidgetCapacityInput(480, 90, 150, 2, 1, true),
            Focus = withFocus && read.Source.Tasks.FirstOrDefault(t => t.StrOr("title") == "Review homepage copy") is { } t ? FocusSession.Start(t.Id(), 45, now.AddMinutes(-10)) : null,
        };
    }

    static Window Frame(Control content, double width, double height)
    {
        var border = new Border { Child = content, Padding = new Thickness(16) };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Ground"));
        return new Window { Width = width, Height = height, Content = border, CanResize = false };
    }

    static Control Labeled(string label, Control card)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 16, 16) };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12 }.Bind2("TextSecondary"));
        panel.Children.Add(card);
        return panel;
    }

    static TextBlock Bind2(this TextBlock block, string key) { block.Bind(TextBlock.ForegroundProperty, block.GetResourceObservable(key)); return block; }

    static Control Board(AppHost host, WidgetSize size, bool includeChoices)
    {
        var inputs = Inputs(host);
        var snapshot = WidgetCardBuilder.Snapshot(inputs);
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var d in WidgetCatalog.All)
        {
            if (!d.Sizes.Contains(size)) continue;
            WidgetCard card;
            if (d.NeedsChoice)
            {
                var set = snapshot.Choosable[d.Id];
                if (includeChoices) card = WidgetCardBuilder.ChooseCard(d.Kind, set.Choices, false);
                else card = set.Cards.Values.FirstOrDefault() ?? WidgetCardBuilder.ChooseCard(d.Kind, set.Choices, false);
                if (d.Kind == WidgetKind.PinnedNote && !includeChoices) card = set.Cards.Values.FirstOrDefault(c => c.State == WidgetState.Ready) ?? card;
            }
            else card = snapshot.Cards[d.Id];
            wrap.Children.Add(Labeled(d.Title, WidgetCardView.Build(card, size)));
        }
        return wrap;
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("widgets-medium", () => { var host = Fixtures.DailyHost(Dir("m")); return Frame(Board(host, WidgetSize.Medium, false), 880, 900); });
        yield return ("widgets-small", () => { var host = Fixtures.DailyHost(Dir("s")); return Frame(Board(host, WidgetSize.Small, false), 880, 640); });
        yield return ("widgets-large", () => { var host = Fixtures.DailyHost(Dir("l")); return Frame(Board(host, WidgetSize.Large, false), 880, 880); });
        yield return ("widgets-choose", () => { var host = Fixtures.DailyHost(Dir("c")); return Frame(Board(host, WidgetSize.Medium, true), 880, 420); });
        yield return ("widgets-empty", () =>
        {
            var host = Fixtures.Host(Dir("e"));
            host.Snapshot.RowsOf("tasks").ToList(); // keep the fixture, then clear the tasks below
            TaskActions.Current.DeleteAsync(host.Rows("tasks").ToList()).GetAwaiter().GetResult();
            var inputs = Inputs(host, withFocus: false);
            var wrap = new WrapPanel();
            foreach (var kind in new[] { WidgetKind.Today, WidgetKind.Focus, WidgetKind.Deadline, WidgetKind.SmallWindow, WidgetKind.InboxReset, WidgetKind.FocusSession, WidgetKind.DayCapacity })
                wrap.Children.Add(Labeled(WidgetCatalog.Get(kind).Title, WidgetCardView.Build(WidgetCardBuilder.Card(kind, inputs), WidgetSize.Medium)));
            wrap.Children.Add(Labeled("Before the first publish", WidgetCardView.Build(WidgetCardBuilder.OpenApp(WidgetKind.Today), WidgetSize.Medium)));
            return Frame(wrap, 880, 620);
        });
        // One screen per widget at its first size: the package's screenshots (packaging/widgets/Build-WidgetPackage.ps1 captures these).
        foreach (var definition in WidgetCatalog.All)
        {
            var d = definition;
            yield return ("widget-" + d.Id, () =>
            {
                var host = Fixtures.DailyHost(Dir("w" + d.Id));
                var snapshot = WidgetCardBuilder.Snapshot(Inputs(host));
                var card = d.NeedsChoice ? snapshot.Choosable[d.Id].Cards.Values.FirstOrDefault(c => c.State == WidgetState.Ready) ?? WidgetCardBuilder.ChooseCard(d.Kind, snapshot.Choosable[d.Id].Choices, false) : snapshot.Cards[d.Id];
                var size = d.Sizes.Contains(WidgetSize.Medium) ? WidgetSize.Medium : d.Sizes[0];
                var view = WidgetCardView.Build(card, size);
                return Frame(view, view.Width + 32, view.Height + 32);
            });
        }
        yield return ("taskbar-badge", () =>
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
            foreach (var count in new[] { 1, 7, 12, 99, 120 })
            {
                var text = TaskbarBadge.Text(count);
                var cell = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
                cell.Children.Add(new Image { Source = BadgeImage.Render(text, 128), Width = 64, Height = 64 });
                cell.Children.Add(new Image { Source = BadgeImage.Render(text, 32), Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center });
                cell.Children.Add(new TextBlock { Text = TaskbarBadge.Description(count), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center }.Bind2("TextSecondary"));
                row.Children.Add(cell);
            }
            return Frame(row, 700, 190);
        });
    }
}
