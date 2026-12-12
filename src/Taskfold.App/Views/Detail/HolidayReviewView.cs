using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// "Holiday dates": review the public holidays of a country (or an all-day .ics file) for a year, choose what a reminder does on them,
/// and apply (Mac: <c>HolidayCalendarReview</c>). Nothing is stored until the dates are reviewed. All state lives in
/// <see cref="HolidayReviewDraft"/>; this view binds to it and does the loading.
/// </summary>
public sealed class HolidayReviewView : UserControl
{
    readonly HolidayReviewDraft _draft;
    readonly Action<ReminderHolidayPolicy?> _apply;
    readonly Func<Task<byte[]?>> _pickFile;
    readonly StackPanel _body = new() { Spacing = 10 };
    readonly TextBlock _message = new() { Foreground = K.Brush("Crimson"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    readonly Button _applyButton;
    CancellationTokenSource? _loading;
    List<HolidayCountry>? _countries;
    bool _building;

    /// <summary>Creates the review. <paramref name="apply"/> receives the reviewed policy, or null to go back to ordinary calendar dates.</summary>
    /// <param name="pickFile">Chooses a calendar file and returns its bytes (null when cancelled); defaults to the file picker.</param>
    public HolidayReviewView(HolidayReviewDraft draft, Action<ReminderHolidayPolicy?> apply, Func<Task<byte[]?>>? pickFile = null)
    {
        _draft = draft; _apply = apply; _pickFile = pickFile ?? PickFileAsync;
        _applyButton = K.Btn("Apply", Apply, "primary");
        var cancel = K.Btn("Cancel", Close, "quiet");
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        if (draft.Initial is not null) { var remove = K.Btn("Use ordinary calendar dates", () => { _apply(null); Close(); }, "quiet"); footer.Children.Add(remove); }
        Grid.SetColumn(cancel, 1); Grid.SetColumn(_applyButton, 2);
        footer.Children.Add(cancel); footer.Children.Add(_applyButton);

        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        panel.Children.Add(K.Text("Holiday dates", "sectionHeader"));
        panel.Children.Add(_body);
        panel.Children.Add(_message);
        panel.Children.Add(footer);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { Close(); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => _loading?.Cancel();
        Build();
        // A new reminder starts from the default country and fetches its dates straight away.
        if (draft.Initial is null && draft.SourceKind == HolidaySourceKind.Country && draft.Country.Length > 0 && draft.CountryCalendar is null) _ = FetchCountryAsync();
    }

    /// <summary>The draft (for the self test).</summary>
    internal HolidayReviewDraft Draft => _draft;
    /// <summary>True when Apply is available.</summary>
    internal bool CanApply => _applyButton.IsEnabled;
    /// <summary>The message on screen, or null.</summary>
    internal string? CurrentMessage => _message.IsVisible ? _message.Text : null;
    /// <summary>True while dates are loading.</summary>
    internal bool Loading { get; private set; }
    /// <summary>The task of the last load (the self test waits on it).</summary>
    internal Task LastLoad { get; private set; } = Task.CompletedTask;

    void Close() => Shell.CloseDialog(this);

    void Apply()
    {
        if (!_draft.CanApply || Loading) return;
        _apply(_draft.Proposal);
        Close();
    }

    void Say(string? text) { _message.Text = text ?? ""; _message.IsVisible = !string.IsNullOrEmpty(text); }

    // ---- Controls ----

    static string Display(string key)
        => ReminderCivilDay.Parse(key) is { } day ? day.ToDateOnly().ToString("dddd, d MMMM yyyy", CultureInfo.CurrentCulture) : key;

    void Build()
    {
        _building = true;
        _body.Children.Clear();

        var kinds = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var (kind, name) in new[] { (HolidaySourceKind.Country, "Country calendar"), (HolidaySourceKind.File, "Calendar file") })
        {
            var button = new Avalonia.Controls.Primitives.ToggleButton { Content = name, IsChecked = _draft.SourceKind == kind, MinWidth = 130, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => { Cancel(); _draft.ChooseSourceKind(kind); Say(null); Build(); };
            kinds.Children.Add(button);
        }
        var year = new TextBox { Text = _draft.YearText, Width = 100, HorizontalAlignment = HorizontalAlignment.Left, MaxLength = 6, Watermark = "Year" };
        year.LostFocus += (_, _) => { if (!_building && year.Text != _draft.YearText) YearChanged(year.Text ?? ""); };
        year.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter && !_building && year.Text != _draft.YearText) { YearChanged(year.Text ?? ""); e.Handled = true; } };

        _body.Children.Add(K.Text("Holiday calendar", "meta", "TextSecondary"));
        _body.Children.Add(kinds);
        _body.Children.Add(K.Text("Year", "meta", "TextSecondary")); _body.Children.Add(year);
        if (_draft.Year is null) _body.Children.Add(K.Text("Choose a year from 1 to 9999.", null, "Crimson"));

        if (_draft.SourceKind == HolidaySourceKind.Country) BuildCountry(); else BuildFile();

        _body.Children.Add(K.Divider());
        BuildPolicy();
        BuildDates();
        _building = false;
        Refresh();
    }

    void BuildCountry()
    {
        var chosen = K.Text(_draft.Country.Length == 0 ? "Choose country" : _draft.CountryName, null, weight: Weight.Medium);
        var choose = K.Btn("Choose country…", () => { }, "quiet small");
        choose.Flyout = CountryPicker();
        _body.Children.Add(K.Split(K.Stack(0, K.Text("Country", "meta", "TextSecondary"), chosen), choose));
        if (_draft.CountryCalendar is null && !_draft.SourceChanged && _draft.Initial is { Origin: not null } initial)
            _body.Children.Add(K.Text(initial.Region, "meta", "TextSecondary"));
        if (_draft.CountryCalendar is { } calendar && calendar.Subdivisions.Count > 0)
        {
            var options = new List<string> { "" }; options.AddRange(calendar.Subdivisions);
            var box = new ComboBox { ItemsSource = options.Select(o => o.Length == 0 ? "Nationwide only" : o).ToList(), SelectedIndex = Math.Max(0, options.IndexOf(_draft.Subdivision)), MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Left };
            box.SelectionChanged += (_, _) => { if (_building || box.SelectedIndex < 0) return; _draft.ChooseSubdivision(options[box.SelectedIndex]); Build(); };
            _body.Children.Add(K.Text("Region", "meta", "TextSecondary")); _body.Children.Add(box);
            _body.Children.Add(K.Text("Regional codes follow ISO 3166-2. A selected region includes nationwide holidays; nationwide only excludes regional holidays.", "meta", "TextSecondary"));
        }
        if (_draft.Country.Length > 0)
        {
            var refresh = K.Btn("Refresh holiday dates", () => _ = FetchCountryAsync(), "quiet small");
            refresh.IsEnabled = _draft.Year is not null && !Loading;
            _body.Children.Add(refresh);
        }
        if (Loading) _body.Children.Add(K.Text("Fetching public holidays…", "meta", "TextSecondary"));
        _body.Children.Add(K.Text("Public holidays from Nager.Holidays load when you choose a country or year. Only that country and year are sent to the service. Review the dates before applying; the saved calendar works offline, and later years load by themselves.", "meta", "TextSecondary"));
    }

    void BuildFile()
    {
        var import = K.Btn("Import holiday calendar…", () => _ = ImportFileAsync(), "quiet small");
        import.IsEnabled = _draft.Year is not null && !Loading;
        _body.Children.Add(import);
        if (Loading) _body.Children.Add(K.Text("Reading calendar…", "meta", "TextSecondary"));
        var name = new TextBox { Text = _draft.Source, Watermark = "Calendar name" };
        name.TextChanged += (_, _) => { if (!_building) { _draft.Source = name.Text ?? ""; _draft.Reviewed = false; Refresh(); } };
        var region = new TextBox { Text = _draft.Region, Watermark = "Region or organization" };
        region.TextChanged += (_, _) => { if (!_building) { _draft.Region = region.Text ?? ""; _draft.Reviewed = false; Refresh(); } };
        _body.Children.Add(K.Text("Calendar name", "meta", "TextSecondary")); _body.Children.Add(name);
        _body.Children.Add(K.Text("Region or organization", "meta", "TextSecondary")); _body.Children.Add(region);
        _body.Children.Add(K.Text("Choose an all-day .ics calendar for the selected year. No account connection or calendar access is needed. Importing updates this draft only. A calendar name and a region or organization are required.", "meta", "TextSecondary"));
    }

    void BuildPolicy()
    {
        var mode = new ComboBox { ItemsSource = new[] { "Skip alert", "Move to next available day" }, SelectedIndex = _draft.Mode == ReminderHolidayMode.Skip ? 0 : 1, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        mode.SelectionChanged += (_, _) => { if (_building) return; _draft.Mode = mode.SelectedIndex == 1 ? ReminderHolidayMode.NextDay : ReminderHolidayMode.Skip; _draft.Reviewed = false; Refresh(); };
        var weekends = new ToggleSwitch { IsChecked = _draft.AvoidWeekends, OnContent = null, OffContent = null };
        weekends.IsCheckedChanged += (_, _) => { if (_building) return; _draft.AvoidWeekends = weekends.IsChecked == true; _draft.Reviewed = false; Refresh(); };
        _body.Children.Add(K.Text("On an excluded date", "meta", "TextSecondary")); _body.Children.Add(mode);
        _body.Children.Add(K.Split(K.Text("Also avoid Saturday and Sunday"), weekends));
        _body.Children.Add(K.Text("The saved reminder’s time zone defines each date. Skipped dates still use the repeat count. Moves keep the clock time, merge alerts that reach the same day, and never pass the repeat end or the last reviewed date.", "meta", "TextSecondary"));
    }

    readonly StackPanel _dates = new() { Spacing = 6 };

    void BuildDates()
    {
        _body.Children.Add(K.Divider());
        _body.Children.Add(_dates);
    }

    /// <summary>Redraws the date list and the Apply button after any change.</summary>
    void Refresh()
    {
        if (_building) return;
        _dates.Children.Clear();
        _dates.Children.Add(K.Text("Review dates", "sectionHeader"));
        if (_draft.Days is { } days)
        {
            _dates.Children.Add(K.Text(days.Count + (days.Count == 1 ? " excluded date in " : " excluded dates in ") + _draft.YearText, null, weight: Weight.Medium));
            foreach (var day in days)
            {
                var row = K.Stack(0, K.Text(Display(day.Date)));
                if (day.Names.Count > 0) row.Children.Add(K.Text(string.Join(" · ", day.Names), "meta", "TextSecondary"));
                _dates.Children.Add(row);
            }
            if (days.Count == 0) _dates.Children.Add(K.Text("This calendar has no matching public holidays in this year. Confirm that the calendar covers the entire year before using it.", "meta", "TextSecondary"));
            var reviewed = new CheckBox { Content = "I reviewed this calendar’s coverage for " + _draft.YearText, IsChecked = _draft.Reviewed };
            reviewed.IsCheckedChanged += (_, _) => { if (_building) return; _draft.Reviewed = reviewed.IsChecked == true; Refresh(); };
            _dates.Children.Add(reviewed);
            _dates.Children.Add(K.Text(_draft.SourceKind == HolidaySourceKind.Country
                ? "Later years load automatically, so alerts keep skipping holidays without another review."
                : "Alerts are scheduled only within this reviewed year. Review a new calendar to continue after it.", "meta", "TextSecondary"));
        }
        else _dates.Children.Add(K.Text("Choose a country or import a calendar for this year to review its dates.", "meta", "TextSecondary"));
        _applyButton.IsEnabled = _draft.CanApply && !Loading;
    }

    // ---- Country list ----

    Flyout CountryPicker()
    {
        var search = new TextBox { Watermark = "Search countries" };
        var list = new ListBox { MaxHeight = 300, Width = 320 };
        _countries ??= HolidayServices.Countries();
        void Fill()
        {
            var query = (search.Text ?? "").Trim();
            list.ItemsSource = _countries.Where(c => query.Length == 0 || c.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) || c.Code.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        Fill();
        search.TextChanged += (_, _) => Fill();
        var flyout = new Flyout { Content = K.Stack(6, search, list) };
        list.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<HolidayCountry>((c, _) => new TextBlock { Text = c.Name });
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not HolidayCountry chosen) return;
            list.SelectedItem = null;
            flyout.Hide();
            ChooseCountry(chosen);
        };
        return flyout;
    }

    /// <summary>Chooses a country and loads its dates (as the country picker does).</summary>
    internal void ChooseCountry(HolidayCountry country)
    {
        Cancel();
        _draft.ChooseCountry(country.Code, country.Name);
        Say(null);
        _ = FetchCountryAsync();
    }

    void YearChanged(string text)
    {
        Cancel();
        _draft.ChooseYear(text);
        Say(null);
        if (_draft.SourceKind == HolidaySourceKind.Country && _draft.Country.Length > 0 && _draft.Year is not null) _ = FetchCountryAsync(); else Build();
    }

    // ---- Loading ----

    void Cancel() { _loading?.Cancel(); _loading = null; Loading = false; }

    /// <summary>Loads the chosen country's public holidays for the year.</summary>
    internal Task FetchCountryAsync() => LastLoad = FetchAsync();

    async Task FetchAsync()
    {
        _draft.ClearLoaded();
        if (_draft.Year is not { } year || _draft.Country.Length == 0) { Build(); return; }
        var code = _draft.Country;
        Cancel();
        var source = _loading = new CancellationTokenSource();
        Loading = true; Say(null); Build();
        try
        {
            var snapshot = await HolidayFetching.SnapshotAsync(HolidayServices.Service, code, year, source.Token);
            if (source.IsCancellationRequested || _draft.Year != year || _draft.Country != code || _draft.SourceKind != HolidaySourceKind.Country) return;
            _draft.ApplyCountryCalendar(snapshot);
        }
        catch (Exception) when (!source.IsCancellationRequested)
        {
            Loading = false; Say("Couldn’t fetch public holidays. Check your connection and try again, or choose Calendar file. Your saved reminder is unchanged.");
            Build(); return;
        }
        catch (OperationCanceledException) { return; }
        Loading = false; Build();
    }

    async Task ImportFileAsync()
    {
        if (_draft.Year is not { } year) return;
        byte[]? bytes;
        try { bytes = await _pickFile(); }
        catch (HolidayFailure e) { Say(e.Message); return; }
        if (bytes is null) return;
        var previous = _draft.Source;
        Cancel();
        var source = _loading = new CancellationTokenSource();
        Loading = true; Say(null); Build();
        LastLoad = Task.CompletedTask;
        try
        {
            var file = await Task.Run(() => HolidayCalendarFile.Parse(bytes, year), source.Token);
            if (source.IsCancellationRequested || _draft.Year != year) return;
            _draft.ApplyFile(file, previous);
        }
        catch (HolidayFailure e) when (!source.IsCancellationRequested) { Loading = false; Say(e.Message); Build(); return; }
        catch (OperationCanceledException) { return; }
        Loading = false; Build();
    }

    /// <summary>Reviews calendar bytes as the file import does (the self test).</summary>
    internal Task ImportAsync() => LastLoad = ImportFileAsync();

    async Task<byte[]?> PickFileAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return null;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a holiday calendar", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("iCalendar") { Patterns = ["*.ics"] }],
        });
        if (files.Count == 0) return null;
        await using var stream = await files[0].OpenReadAsync();
        using var buffer = new System.IO.MemoryStream();
        var chunk = new byte[65536]; int n;
        while ((n = await stream.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > HolidayCalendarFile.MaximumBytes) throw new HolidayFailure("Choose a holiday calendar no larger than 1 MB.");
        }
        return buffer.ToArray();
    }

    /// <summary>Opens the review as a dialog over the window that holds <paramref name="owner"/>.</summary>
    public static async Task ShowAsync(Control owner, HolidayReviewDraft draft, Action<ReminderHolidayPolicy?> apply)
    {
        var view = new HolidayReviewView(draft, apply);
        var dialog = new Window
        {
            Title = "Holiday dates", Content = view, Width = 540, Height = 720, WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = true, ShowInTaskbar = false,
        };
        if (TopLevel.GetTopLevel(owner) is Window parent) await dialog.ShowDialog(parent); else dialog.Show();
    }
}
