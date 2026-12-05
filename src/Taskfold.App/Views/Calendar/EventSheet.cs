using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>
/// The read-only sheet a calendar event opens (the Mac's "Calendar event" sheet): the colour dot and title, the calendar's name,
/// a "Read-only calendar event" line, and Starts / Ends / All day. Events are never edited here.
/// </summary>
public static class EventSheet
{
    /// <summary>The sheet's content.</summary>
    public static Control Build(PlannerEvent ev, TimeZoneInfo zone, Action? close = null)
    {
        var dot = Ui.Dot(TimeGridCanvas.EventBrush(ev.Color), 10);
        dot.Margin = new Thickness(0, 0, 8, 0);
        var title = new TextBlock { Text = ev.Title, Classes = { "inspectorTitle" }, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, title } };

        var rows = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        if (ev.Source.Length > 0) rows.Children.Add(Ui.Text(ev.Source, 12.5, "TextSecondary", null, false));
        rows.Children.Add(Ui.Text("Read-only calendar event", 12, "TextTertiary", null, false));
        var facts = new Grid { ColumnDefinitions = new ColumnDefinitions("80,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        void Fact(int row, string label, string value)
        {
            var l = Ui.Text(label, 12.5, "TextSecondary", null, false); l.Margin = new Thickness(0, 3);
            var v = Ui.Text(value, 12.5, "TextPrimary", null, false); v.Margin = new Thickness(0, 3);
            Grid.SetRow(l, row); Grid.SetRow(v, row); Grid.SetColumn(v, 1);
            facts.Children.Add(l); facts.Children.Add(v);
        }
        Fact(0, "Starts", CalendarEventText.Starts(ev, zone));
        Fact(1, "Ends", CalendarEventText.Ends(ev, zone));
        Fact(2, "All day", ev.AllDay ? "Yes" : "No");
        rows.Children.Add(facts);

        var panel = new StackPanel { Margin = new Thickness(24), Children = { head, rows } };
        if (close is not null)
        {
            var done = new Button { Content = "Done", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(16, 6) };
            done.Click += (_, _) => close();
            panel.Children.Add(done);
        }
        return panel;
    }

    /// <summary>Shows the sheet over the main window.</summary>
    public static Task ShowAsync(PlannerEvent ev)
    {
        var host = AppHost.Current;
        Window? window = null;
        window = new Window
        {
            Title = "Calendar event", Width = 380, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = Build(ev, host.Zone, () => window?.Close()),
        };
        window.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; window.Close(); } };
        if (Shell.Window is { IsVisible: true } owner) return window.ShowDialog(owner);
        window.Show();
        return Task.CompletedTask;
    }
}
