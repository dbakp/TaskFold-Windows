using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>
/// The saved-filter editor: name, the filter as text with live validation, completions and a plain-language reading, a live
/// match count with a few titles, the view settings (layout, grouping, sort, completed) and favourite.
/// </summary>
public partial class FilterEditorView : UserControl
{
    static readonly (string Value, string Title)[] Sorts =
        [("manual", "Default order"), ("priority", "Priority"), ("date", "Due date"), ("deadline", "Deadline"), ("duration", "Estimate"), ("title", "Title")];

    readonly SavedView _view;
    readonly bool _isNew;
    readonly FilterContext _context = OrganizeActions.FilterContext();
    readonly ListSource _source = OrganizeActions.Source();
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    FilterCheck _check = new(null, null, "");

    public FilterEditorView() : this(OrganizeActions.NewFilter()) { }

    public FilterEditorView(SavedView view)
    {
        InitializeComponent();
        _view = view;
        var held = AppHost.Current.Find("saved_views", view.Id);
        _isNew = held is null;
        TitleText.Text = _isNew ? "New Filter" : "Edit Filter";
        NameBox.Text = view.Name;
        QueryBox.Text = FilterEditing.ExpressionOf(held ?? view.ToRow(), _context);
        DeleteButton.IsVisible = !_isNew;
        FavoriteBox.IsChecked = OrganizeActions.IsFavorite(TaskScope.Saved(view.Id));
        CompletedBox.IsChecked = view.IncludeCompleted;

        Fill(LayoutBox, FilterEditing.Layouts, view.Layout);
        Fill(GroupBox, FilterEditing.Groupings, view.Grouping);
        Fill(SortBox, Sorts, view.SortBy);

        _debounce.Tick += (_, _) => { _debounce.Stop(); Recompute(); };
        QueryBox.TextChanged += (_, _) => { UpdateSuggestions(); QueueRecompute(); };
        QueryBox.GetObservable(TextBox.CaretIndexProperty).Subscribe(new Obs(UpdateSuggestions));
        CompletedBox.IsCheckedChanged += (_, _) => QueueRecompute();
        NameBox.TextChanged += (_, _) => { OrganizeUi.Error(NameError, null); UpdateSave(); };
        Recompute();
        UpdateSuggestions();
        AttachedToVisualTree += (_, _) => { NameBox.Focus(); NameBox.CaretIndex = NameBox.Text?.Length ?? 0; };
        DetachedFromVisualTree += (_, _) => _debounce.Stop();
    }

    sealed class Obs(Action run) : IObserver<int>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(int value) => run();
    }

    static void Fill(ComboBox box, IReadOnlyList<(string Value, string Title)> items, string current)
    {
        box.ItemsSource = items.Select(i => i.Title).ToList();
        var index = items.ToList().FindIndex(i => i.Value == current);
        box.SelectedIndex = index < 0 ? 0 : index;
    }

    void QueueRecompute() { _debounce.Stop(); _debounce.Start(); }

    void UpdateSave() => SaveButton.IsEnabled = _check.Valid && NameBox.Text?.Trim().Length > 0;

    /// <summary>Validates the text and refreshes the reading, the match count and the sample titles.</summary>
    public void Recompute()
    {
        var include = CompletedBox.IsChecked == true;
        _check = FilterEditing.Check(QueryBox.Text ?? "", _context, include);
        if (_check.Valid)
        {
            StatusIcon.Symbol = Symbol.CheckmarkCircle; StatusIcon.Foreground = OrganizeUi.Brush("Success");
            StatusText.Text = _check.Summary; StatusText.Foreground = OrganizeUi.Brush("TextSecondary");
        }
        else
        {
            StatusIcon.Symbol = Symbol.Warning; StatusIcon.Foreground = OrganizeUi.Brush("Crimson");
            StatusText.Text = _check.Error; StatusText.Foreground = OrganizeUi.Brush("Crimson");
        }
        Sample.Children.Clear();
        if (_check.Valid)
        {
            var host = AppHost.Current;
            var matches = FilterEditing.Matches(_check.Rule!, include, _source, Wire.Day(host.Today), host.ZoneId, DateTimeOffset.Now);
            CountText.Text = matches.Count.ToString();
            foreach (var task in matches.Take(5))
                Sample.Children.Add(new TextBlock { Text = task.StrOr("title"), Classes = { "secondary" }, FontSize = 12.5, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
            if (matches.Count > 5) Sample.Children.Add(new TextBlock { Text = $"and {matches.Count - 5} more", Classes = { "tertiary" }, FontSize = 12 });
            if (matches.Count == 0) Sample.Children.Add(new TextBlock { Text = "Nothing matches right now.", Classes = { "secondary" }, FontSize = 12.5 });
        }
        else { CountText.Text = "–"; Sample.Children.Add(new TextBlock { Text = "Fix the filter to see what it matches.", Classes = { "secondary" }, FontSize = 12.5 }); }
        UpdateSave();
    }

    void UpdateSuggestions()
    {
        Suggestions.Children.Clear();
        var text = QueryBox.Text ?? "";
        foreach (var completion in FilterCompletions.For(text, QueryBox.CaretIndex, _context, 8))
        {
            var chip = new Button { Classes = { "suggest" }, Content = completion.Label };
            ToolTip.SetTip(chip, completion.Detail);
            var captured = completion;
            chip.Click += (_, _) =>
            {
                var (next, caret) = FilterCompletions.Apply(QueryBox.Text ?? "", captured);
                QueryBox.Text = next; QueryBox.CaretIndex = caret; QueryBox.Focus();
            };
            Suggestions.Children.Add(chip);
        }
        Suggestions.IsVisible = Suggestions.Children.Count > 0;
    }

    void OnDescribeKey(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) { OnSuggest(sender, e); e.Handled = true; } }

    void OnSuggest(object? sender, RoutedEventArgs e)
    {
        var expression = LocalFilterDescription.Expression(DescribeBox.Text ?? "");
        if (expression is null)
        {
            StatusIcon.Symbol = Symbol.Warning; StatusIcon.Foreground = OrganizeUi.Brush("Crimson");
            StatusText.Text = "That description could not be turned into a filter. Try rewording it, or type the filter above."; StatusText.Foreground = OrganizeUi.Brush("Crimson");
            return;
        }
        QueryBox.Text = expression; QueryBox.CaretIndex = expression.Length;
        Recompute();
    }

    void OnSyntax(object? sender, RoutedEventArgs e)
    {
        SyntaxText.IsVisible = !SyntaxText.IsVisible;
        SyntaxToggle.Content = SyntaxText.IsVisible ? "Hide syntax examples" : "Show syntax examples";
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);

    static string ValueAt(ComboBox box, IReadOnlyList<(string Value, string Title)> items) => items[Math.Max(0, box.SelectedIndex)].Value;

    async void OnSave(object? sender, RoutedEventArgs e)
    {
        Recompute();
        if (!_check.Valid) return;
        _view.Name = NameBox.Text ?? "";
        _view.QueryAst = _check.Rule!.Document();
        _view.Layout = ValueAt(LayoutBox, FilterEditing.Layouts);
        _view.Grouping = ValueAt(GroupBox, FilterEditing.Groupings);
        _view.SortBy = ValueAt(SortBox, Sorts);
        _view.IncludeCompleted = CompletedBox.IsChecked == true;
        if (_view.NameFailure is { } nameFailure) { OrganizeUi.Error(NameError, nameFailure); return; }
        SaveButton.IsEnabled = false;
        var error = await OrganizeActions.SaveFilterAsync(_view, FavoriteBox.IsChecked == true);
        if (error is null) Shell.CloseDialog(this);
        else { SaveButton.IsEnabled = true; OrganizeUi.Error(SaveError, error); }
    }

    async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (await OrganizeDialogs.ConfirmDeleteFilterAsync(_view.Id, _view.Name)) Shell.CloseDialog(this);
    }
}
