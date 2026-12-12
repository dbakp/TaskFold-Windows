using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// The Calendars page body: the switch that makes events count as busy time, the choice of showing their titles, and the
/// iCalendar subscriptions (add by address or file, show or hide, colour, refresh, remove). Addresses are secrets: they are shown
/// only as a host name here, kept in this device's settings, and never synced or logged.
/// </summary>
public sealed class CalendarsSection : UserControl
{
    readonly StackPanel _root = new() { Spacing = 8 };
    readonly StackPanel _list = new() { Spacing = 8 };
    readonly TextBox _address = new() { Watermark = "Calendar address or .ics file path", MinWidth = 260 };
    readonly TextBox _name = new() { Watermark = "Name (optional)", MinWidth = 130 };
    readonly TextBlock _message = Ui.Note("");
    readonly Control _addCard;
    bool _queued;

    public CalendarsSection()
    {
        Content = _root;
        _message.IsVisible = false;
        _message.Res(TextBlock.ForegroundProperty, "Danger");
        var add = new Button { Content = "Add", MinWidth = 64, VerticalAlignment = VerticalAlignment.Top };
        add.Classes.Add("primary");
        add.Click += (_, _) => AddFromFields();
        _address.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; AddFromFields(); } };
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_name, 1); Grid.SetColumn(add, 2);
        fields.Children.Add(_address); fields.Children.Add(_name); fields.Children.Add(add);
        _addCard = Ui.Card(
            Ui.Body(new StackPanel { Spacing = 6, Children = { fields, _message } }),
            Ui.Body(Ui.Note("Subscriptions are read-only: Taskfold never changes the calendar. The address stays on this PC, does not sync and is never logged. Anyone with the address can read the calendar, so treat it like a password.")));
        AttachedToVisualTree += (_, _) => { CalendarServices.Changed += OnChanged; Build(); };
        DetachedFromVisualTree += (_, _) => CalendarServices.Changed -= OnChanged;
        ActualThemeVariantChanged += (_, _) => Build();
    }

    /// <summary>The address field (the self test types into it).</summary>
    public TextBox AddressBox => _address;
    /// <summary>The optional name field.</summary>
    public TextBox NameBox => _name;
    /// <summary>The message under the add row (empty when hidden).</summary>
    public string Message => _message.IsVisible ? _message.Text ?? "" : "";

    /// <summary>Adds the subscription typed in the fields, as the Add button does. Returns the refusal, or null.</summary>
    public string? AddFromFields()
    {
        var problem = CalendarServices.Add(_address.Text ?? "", _name.Text);
        _message.Text = problem ?? ""; _message.IsVisible = problem is not null;
        if (problem is null) { _address.Text = ""; _name.Text = ""; Build(); }
        return problem;
    }

    void OnChanged()
    {
        if (_queued) return;
        _queued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { _queued = false; BuildList(); }, Avalonia.Threading.DispatcherPriority.Background);
    }

    void Build()
    {
        _root.Children.Clear();
        var hub = CalendarServices.Hub;
        var busy = Ui.Row("Busy time", "Events take up time in your day: they show in the Day view and stay clear when you plan.",
            Ui.Switch(hub.CountAsBusy, v => { CalendarServices.SetCountAsBusy(v); Build(); }), icon: Symbol.CalendarClock);
        var titles = Ui.Row("Show event titles", "Off, every event reads Busy. Private events always read Busy.",
            Ui.Switch(hub.ShowTitles, v => CalendarServices.SetShowTitles(v), hub.CountAsBusy), icon: Symbol.Text);
        if (!hub.CountAsBusy) titles.Opacity = 0.5;
        _root.Children.Add(Ui.Card(busy, titles));
        _root.Children.Add(new CloudCalendarsSection());
        _root.Children.Add(Ui.Heading("Subscribed calendars"));
        _root.Children.Add(_list);
        BuildList();

        _root.Children.Add(Ui.Heading("Add a calendar"));
        _root.Children.Add(_addCard);
    }

    void BuildList()
    {
        _list.Children.Clear();
        var subs = CalendarServices.Subscriptions();
        if (subs.Count == 0)
        {
            _list.Children.Add(Ui.Card(Ui.Row("No calendars yet", "Add the address that Google Calendar, Outlook or iCloud gives you, or an .ics file on this PC.")));
            return;
        }
        foreach (var sub in subs) _list.Children.Add(Ui.Card(Header(sub), Actions(sub)));
    }

    (string Title, string Color) Identity(CalendarSubscription sub)
    {
        var infos = CalendarServices.Ics?.Calendars ?? Array.Empty<CalendarInfo>();
        var title = sub.Name.Length > 0 ? sub.Name : infos.FirstOrDefault(c => c.Id == sub.Id)?.Title ?? "Calendar";
        return (title, sub.Color ?? CalendarSubscriptions.DefaultColor(sub.Id));
    }

    /// <summary>Colour dot, name and show switch, with where it comes from and when it was last read.</summary>
    Control Header(CalendarSubscription sub)
    {
        var (title, color) = Identity(sub);
        var status = CalendarServices.Ics?.StatusOf(sub.Id) ?? new CalendarSourceStatus();
        var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 10, Height = 10, Fill = TimeGridCanvas.EventBrush(color), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, new TextBlock { Text = title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } } };
        var show = Ui.Switch(sub.Visible, v => CalendarServices.SetVisible(sub.Id, v));
        show.VerticalAlignment = VerticalAlignment.Center;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(heading);
        Grid.SetColumn(show, 1); top.Children.Add(show);

        var statusLine = Ui.Note(status.Text(CalendarServices.Clock()));
        if (status.State == CalendarSourceState.Failed) statusLine.Res(TextBlock.ForegroundProperty, "Danger");
        var describe = Ui.Note(sub.Describe());
        describe.TextWrapping = TextWrapping.NoWrap; describe.TextTrimming = TextTrimming.CharacterEllipsis; ToolTip.SetTip(describe, sub.Describe());
        var body = new StackPanel { Spacing = 2, Children = { top, describe, statusLine } };
        body.Opacity = sub.Visible ? 1 : 0.7;
        return Ui.Body(body);
    }

    /// <summary>Colour swatches on the left; Refresh and Remove on the right.</summary>
    Control Actions(CalendarSubscription sub)
    {
        var (_, color) = Identity(sub);
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var hex in CalendarSubscriptions.Palette)
        {
            var selected = string.Equals(hex, color, StringComparison.OrdinalIgnoreCase);
            var swatch = new Button
            {
                Width = 24, Height = 24, Padding = new Thickness(0), CornerRadius = new CornerRadius(12), Background = TimeGridCanvas.EventBrush(hex),
                BorderThickness = new Thickness(selected ? 2 : 0), BorderBrush = Ui.Brush("TextPrimary") ?? Brushes.Black,
            };
            ToolTip.SetTip(swatch, "Colour");
            Avalonia.Automation.AutomationProperties.SetName(swatch, "Colour " + hex);
            var chosen = hex;
            swatch.Click += (_, _) => CalendarServices.SetColor(sub.Id, chosen);
            swatches.Children.Add(swatch);
        }
        var refresh = Ui.Action("Refresh", () => _ = CalendarServices.RefreshAsync(sub.Id));
        var remove = Ui.Action("Remove", () => CalendarServices.Remove(sub.Id), "danger");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { refresh, remove } };
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        actions.Children.Add(swatches);
        Grid.SetColumn(buttons, 1); actions.Children.Add(buttons);
        return Ui.Body(actions);
    }
}

/// <summary>Settings ▸ Calendars: how events count against your day, and the subscribed calendars.</summary>
public static class CalendarsPane { public static Control Build() => Ui.TitledPage("Calendars", new CalendarsSection()); }
