using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Views.Places;

/// <summary>
/// Adds or edits a place reminder on a task: which saved place, arriving or leaving, once or every visit. The new row carries this device's id,
/// so it fires here; on other devices it shows as set elsewhere (as the Mac does). A place that isn't saved yet can be created from the sheet.
/// </summary>
public sealed class PlaceReminderSheet : UserControl
{
    readonly AppHost _host;
    readonly JsonObject _task;
    readonly PlaceReminderInfo? _editing;
    readonly Func<JsonObject, Task<string?>> _save;
    readonly StackPanel _body = new() { Spacing = 10 };
    readonly TextBlock _message = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
    PlaceBook _book;
    string? _placeId;
    PlaceTransition _transition;
    bool _repeats, _enabled = true;
    string _requestedName = "";

    /// <summary>Creates the sheet. <paramref name="save"/> stores the finished row and returns a message, or null once it is saved.</summary>
    public PlaceReminderSheet(AppHost host, JsonObject task, PlaceReminderInfo? editing, Func<JsonObject, Task<string?>> save)
    {
        _host = host; _task = task; _editing = editing; _save = save;
        _book = PlaceStore.Load(host.Settings);
        _message.Foreground = K.Brush("Crimson");
        if (editing is not null)
        {
            _transition = editing.Transition; _repeats = editing.Repeats; _enabled = editing.Enabled; _requestedName = editing.IsRequest ? editing.Name : editing.Name;
            _placeId = editing.IsRequest ? _book.Match(Account, editing.Name)?.Id : editing.PlaceId;
        }
        else _placeId = _book.For(Account).FirstOrDefault()?.Id;

        var cancel = K.Btn("Cancel", Close, "quiet");
        var done = K.Btn("Done", () => _ = DoneAsync(), "primary");
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(cancel, 1); Grid.SetColumn(done, 2);
        footer.Children.Add(cancel); footer.Children.Add(done);
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        panel.Children.Add(K.Text(editing is null ? "Add place reminder" : "Edit place reminder", "sectionHeader"));
        panel.Children.Add(_body); panel.Children.Add(_message); panel.Children.Add(footer);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { Close(); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Build();
    }

    string Account => PlaceStore.Account(_host);

    /// <summary>The place chosen (the self test).</summary>
    internal string? ChosenPlaceId => _placeId;
    /// <summary>The message on screen, or null.</summary>
    internal string? CurrentMessage => _message.IsVisible ? _message.Text : null;

    /// <summary>Chooses the place, direction and repeat as the controls do (the self test).</summary>
    internal void Choose(string? placeId, PlaceTransition transition, bool repeats) { _placeId = placeId; _transition = transition; _repeats = repeats; Build(); }

    void Close() => Shell.CloseDialog(this);
    void Say(string? text) { _message.Text = text ?? ""; _message.IsVisible = !string.IsNullOrEmpty(text); }

    void Build()
    {
        _body.Children.Clear();
        var places = _book.For(Account);
        _body.Children.Add(K.Text("Place", "meta", "TextSecondary"));
        if (places.Count == 0)
            _body.Children.Add(K.Text("No places are saved on this device yet. Create one to continue.", null, "TextSecondary"));
        else
        {
            var box = new ComboBox { ItemsSource = places.Select(p => p.Name + " \u00B7 " + p.RadiusM + " m").ToList(), SelectedIndex = Math.Max(0, places.FindIndex(p => p.Id == _placeId)), MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left };
            if (_placeId is null || places.All(p => p.Id != _placeId)) box.SelectedIndex = -1;
            box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && box.SelectedIndex < places.Count) _placeId = places[box.SelectedIndex].Id; };
            _body.Children.Add(box);
        }
        if (_editing is { IsRequest: true } && _placeId is null)
            _body.Children.Add(K.Text("This reminder asks for \u201C" + _editing.Name + "\u201D. Save a place with that name, or choose another.", "meta", "TextSecondary"));
        _body.Children.Add(K.Btn("New place\u2026", NewPlace, "quiet small"));

        _body.Children.Add(K.Text("When", "meta", "TextSecondary"));
        _body.Children.Add(Segment([("Arrive", PlaceTransition.Arrive), ("Leave", PlaceTransition.Leave)], _transition, t => { _transition = t; Build(); }));
        _body.Children.Add(K.Text("How often", "meta", "TextSecondary"));
        _body.Children.Add(Segment([("Once", false), ("Every visit", true)], _repeats, r => { _repeats = r; Build(); }));
        _body.Children.Add(K.Text(_repeats ? "The reminder stays armed and fires each time you " + (_transition == PlaceTransition.Arrive ? "arrive." : "leave.") : "The reminder fires the first time you " + (_transition == PlaceTransition.Arrive ? "arrive" : "leave") + ", then does nothing more until you save it again.", "meta", "TextSecondary"));

        var enabled = new ToggleSwitch { IsChecked = _enabled, OnContent = null, OffContent = null };
        enabled.IsCheckedChanged += (_, _) => _enabled = enabled.IsChecked == true;
        _body.Children.Add(K.Split(K.Text("Enabled"), enabled));
        _body.Children.Add(K.Text("Place reminders are checked about once a minute while Taskfold runs, using Windows location. They don\u2019t fire while Taskfold is closed. The first reading only notes where you are, so a reminder to arrive doesn\u2019t fire if you are already there.", "meta", "TextSecondary"));
    }

    static StackPanel Segment<T>((string Label, T Value)[] options, T current, Action<T> chosen) where T : notnull
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var (label, value) in options)
        {
            var button = new ToggleButton { Content = label, IsChecked = EqualityComparer<T>.Default.Equals(value, current), MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => chosen(value);
            panel.Children.Add(button);
        }
        return panel;
    }

    void NewPlace()
        => _ = PlaceEditorView.ShowAsync(null, fields =>
        {
            var place = PrivatePlace.Make(Account, fields.Name, fields.Latitude, fields.Longitude, fields.Radius);
            if (place is null) return "These values can\u2019t be used for a place.";
            var book = PlaceStore.Load(_host.Settings);
            if (book.Add(place) is { } refused) return refused;
            PlaceStore.Save(_host.Settings, book);
            _book = book; _placeId = place.Id; Build();
            return null;
        });

    /// <summary>Builds the row from the choices and saves it.</summary>
    internal async Task DoneAsync()
    {
        _book = PlaceStore.Load(_host.Settings);
        if (_placeId is null || _book.Find(Account, _placeId) is not { } place) { Say("Choose a place, or create one."); return; }
        var row = PlaceReminders.Make(_book.Device, _task, place, _transition, _repeats, _editing?.Id, enabled: _enabled, requestedName: _editing?.IsRequest == true ? _editing.Name : null);
        if (row is null) { Say("This task can\u2019t have a place reminder."); return; }
        if (await _save(row) is { } refused) { Say(refused); return; }
        Close();
    }

    /// <summary>Opens the sheet as a dialog.</summary>
    public static System.Threading.Tasks.Task ShowAsync(PlaceReminderSheet sheet, bool editing) => Shell.ShowDialogAsync(sheet, editing ? "Edit place reminder" : "Add place reminder", 480, 680);
}
