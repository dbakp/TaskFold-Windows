using System;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Views.Places;

/// <summary>
/// Creates or edits a saved place: a name, a latitude and longitude, and a radius. "Use current location" fills the coordinates from Windows
/// location (no map service or key is involved). Moving or resizing a place turns reminders that used it off until they are saved again.
/// </summary>
public sealed class PlaceEditorView : UserControl
{
    readonly PrivatePlace? _existing;
    readonly Func<PlaceFields, string?> _save;
    readonly Action? _delete;
    readonly TextBox _name = new() { Watermark = "Name, for example Gym", MaxLength = PrivatePlace.MaxName };
    readonly TextBox _latitude = new() { Watermark = "Latitude, for example 55.6761" };
    readonly TextBox _longitude = new() { Watermark = "Longitude, for example 12.5683" };
    readonly TextBox _radius = new() { Watermark = "Radius in metres", Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBlock _message = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
    readonly Button _locate;
    bool _locating;

    /// <summary>Creates the editor. <paramref name="save"/> stores the checked values and returns a sentence when it refuses.</summary>
    public PlaceEditorView(PrivatePlace? existing, Func<PlaceFields, string?> save, Action? delete = null)
    {
        _existing = existing; _save = save; _delete = delete;
        if (existing is not null)
        {
            _name.Text = existing.Name;
            _latitude.Text = existing.Latitude.ToString("0.######", CultureInfo.InvariantCulture);
            _longitude.Text = existing.Longitude.ToString("0.######", CultureInfo.InvariantCulture);
            _radius.Text = existing.RadiusM.ToString(CultureInfo.InvariantCulture);
        }
        else _radius.Text = "250";
        _message.Foreground = K.Brush("Crimson");
        _locate = K.Btn("Use current location", () => _ = UseCurrentAsync(), "quiet small");

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (label, metres) in new[] { ("Small · 100 m", 100), ("Medium · 250 m", 250), ("Large · 1 km", 1000) })
            presets.Children.Add(K.Btn(label, () => _radius.Text = metres.ToString(CultureInfo.InvariantCulture), "quiet small"));

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        if (existing is not null && delete is not null) footer.Children.Add(K.Btn("Delete place", () => { _delete!(); Close(); }, "quiet small"));
        var cancel = K.Btn("Cancel", Close, "quiet"); var save2 = K.Btn("Save", () => Save(), "primary");
        Grid.SetColumn(cancel, 1); Grid.SetColumn(save2, 2);
        footer.Children.Add(cancel); footer.Children.Add(save2);

        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(20) };
        panel.Children.Add(K.Text(existing is null ? "New place" : "Edit place", "sectionHeader"));
        panel.Children.Add(K.Text("Name", "meta", "TextSecondary")); panel.Children.Add(_name);
        panel.Children.Add(K.Text("Location", "meta", "TextSecondary"));
        panel.Children.Add(_latitude); panel.Children.Add(_longitude);
        panel.Children.Add(_locate);
        panel.Children.Add(K.Text("Radius", "meta", "TextSecondary")); panel.Children.Add(_radius); panel.Children.Add(presets);
        panel.Children.Add(K.Text("Places stay on this device. Their coordinates are never added to a task, a backup or a notification. Reminders fire only while Taskfold runs and Windows location is on for desktop apps. Windows can only estimate position, so a large radius is more reliable than a small one.", "meta", "TextSecondary"));
        panel.Children.Add(_message);
        panel.Children.Add(footer);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { Close(); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>The message on screen, or null.</summary>
    internal string? CurrentMessage => _message.IsVisible ? _message.Text : null;
    /// <summary>The coordinates as typed (the self test reads them).</summary>
    internal (string Latitude, string Longitude) Coordinates => (_latitude.Text ?? "", _longitude.Text ?? "");

    /// <summary>Types values as a person would (the self test).</summary>
    internal void Fill(string name, string latitude, string longitude, string radius) { _name.Text = name; _latitude.Text = latitude; _longitude.Text = longitude; _radius.Text = radius; }

    void Close() => Shell.CloseDialog(this);

    void Say(string? text) { _message.Text = text ?? ""; _message.IsVisible = !string.IsNullOrEmpty(text); }

    /// <summary>Checks the typed values and saves.</summary>
    internal bool Save()
    {
        var (fields, error) = PlaceFields.Parse(_name.Text ?? "", _latitude.Text ?? "", _longitude.Text ?? "", _radius.Text ?? "");
        if (fields is null) { Say(error); return false; }
        if (_save(fields) is { } refused) { Say(refused); return false; }
        Say(null);
        Close();
        return true;
    }

    /// <summary>Fills latitude and longitude from the device's position.</summary>
    internal Task UseCurrentAsync() => UseCurrentCore();

    async Task UseCurrentCore()
    {
        if (_locating) return;
        _locating = true; _locate.IsEnabled = false; Say(null);
        try
        {
            var source = LocationSources.Current;
            var access = await source.RequestAccessAsync();
            if (access != LocationAccess.Allowed)
            {
                Say(access == LocationAccess.Denied ? "Windows location is off for desktop apps. Turn it on in Settings \u25B8 Privacy & security \u25B8 Location, or type the coordinates." : "This device can't provide its location. Type the coordinates instead.");
                return;
            }
            if (await source.GetAsync() is not { } fix) { Say("Windows couldn\u2019t find your position. Try again, or type the coordinates."); return; }
            _latitude.Text = fix.Latitude.ToString("0.######", CultureInfo.InvariantCulture);
            _longitude.Text = fix.Longitude.ToString("0.######", CultureInfo.InvariantCulture);
            if (fix.AccuracyMeters > 0 && int.TryParse(_radius.Text, out var r) && fix.AccuracyMeters > r)
                Say("The position is only accurate to about " + (int)Math.Round(fix.AccuracyMeters) + " m. Choose a radius at least that large for reliable reminders.");
        }
        finally { _locating = false; _locate.IsEnabled = true; }
    }

    /// <summary>Opens the editor as a dialog.</summary>
    public static System.Threading.Tasks.Task ShowAsync(PrivatePlace? existing, Func<PlaceFields, string?> save, Action? delete = null)
        => Shell.ShowDialogAsync(new PlaceEditorView(existing, save, delete), existing is null ? "New place" : "Edit place", 480, 700);
}
