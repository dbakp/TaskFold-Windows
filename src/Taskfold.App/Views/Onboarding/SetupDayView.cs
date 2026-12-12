using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Taskfold.App.Views.Settings;

namespace Taskfold.App.Views.Onboarding;

/// <summary>
/// "Set up your day": working hours (30-minute steps, 09:00 to 17:00 to begin with) and where Taskfold opens. Shown once, right after a
/// new account gets its starter project; Skip leaves everything as it is. The caller saves the choices.
/// </summary>
public sealed class SetupDayView : UserControl
{
    public const int DefaultStart = 9 * 60, DefaultEnd = 17 * 60;
    /// <summary>The start views offered here (a short list: the full one lives in Settings ▸ General).</summary>
    public static readonly IReadOnlyList<(string Label, string Value)> StartViews = [("Today", "today"), ("Inbox", "inbox"), ("Upcoming", "upcoming")];

    int _start, _end;
    string _startIn;
    readonly Button _continue;
    readonly TextBlock _problem = Ui.Note("End must be later than start.");

    public SetupDayView(Action<int, int, string> accept, Action skip, int start = DefaultStart, int end = DefaultEnd, string startIn = "today")
    {
        _start = start; _end = end; _startIn = StartViews.Any(v => v.Value == startIn) ? startIn : "today";

        var from = TimeBox(0, 1410, _start, v => { _start = v; Check(); }, "Start of working hours");
        var to = TimeBox(30, 1440, _end, v => { _end = v; Check(); }, "End of working hours");
        var range = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { from, Ui.Text("to", "secondary", wrap: false), to } };
        range.Children[1].VerticalAlignment = VerticalAlignment.Center;

        _problem.IsVisible = false;
        _problem.Res(TextBlock.ForegroundProperty, "Danger");
        var card = Ui.Card(
            Ui.Row("Working hours", "Your day is planned inside these.", range),
            Ui.Row("Start in", "Where Taskfold opens each day.", Ui.Segmented(StartViews, _startIn, v => _startIn = v, 76)));

        var skipButton = Ui.Action("Skip", skip, "quiet");
        _continue = Ui.Action("Continue", () => { if (_start < _end) accept(_start, _end, _startIn); }, "primary");
        _continue.IsDefault = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { skipButton, _continue } };

        Content = new StackPanel
        {
            Spacing = 14, Margin = new Thickness(28, 24, 28, 22),
            Children =
            {
                Ui.Text("Set up your day", "inspectorTitle"),
                Ui.Text("Two quick choices so Taskfold fits your week. You can change them any time in Settings.", "secondary"),
                card, _problem, buttons,
            },
        };
    }

    void Check() { _problem.IsVisible = _start >= _end; _continue.IsEnabled = _start < _end; }

    /// <summary>"09:30" for 570 minutes.</summary>
    public static string Time(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

    static ComboBox TimeBox(int from, int to, int selected, Action<int> changed, string name)
    {
        var times = Enumerable.Range(0, 49).Select(i => i * 30).Where(m => m >= from && m <= to).Append(selected).Distinct().OrderBy(m => m).ToList();
        var box = new ComboBox { ItemsSource = times.Select(Time).ToList(), SelectedIndex = times.IndexOf(selected), Width = 96, MinWidth = 96 };
        Avalonia.Automation.AutomationProperties.SetName(box, name);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && box.SelectedIndex < times.Count) changed(times[box.SelectedIndex]); };
        return box;
    }
}
