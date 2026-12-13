using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Palette;

namespace Taskfold.App.Views;

/// <summary>
/// The toolbar search and the finder (the Mac's <c>ToolbarSearch</c> and <c>FinderView</c>). One field: "This list" filters the list on screen as you
/// type, "Everywhere" opens the finder with the query when Enter is pressed. The finder is a layer inside this window (a dimmed scrim with a 640 px card
/// near the top, closing on Esc or a click on the scrim), not a second top-level window, so no activation changes hands when it closes.
/// </summary>
public partial class WorkspaceView
{
    /// <summary>The finder card's width and its distance from the top of the window.</summary>
    internal const double FinderWidth = 640, FinderHeight = 460, FinderTop = 72;

    SearchScope _scopeChoice = SearchScope.List;
    bool _searchSyncing;
    PaletteView? _finder;
    IInputElement? _finderReturn;

    /// <summary>Whether the finder overlay is showing.</summary>
    internal bool FinderIsOpen => _finder is not null;

    /// <summary>The finder's content (null when closed).</summary>
    internal PaletteView? FinderContent => _finder;

    /// <summary>The toolbar search field.</summary>
    internal ToolbarSearchBox Search => SearchBox;

    void AttachSearch()
    {
        SearchBox.TextEdited += text =>
        {
            if (_searchSyncing) return;
            if (SearchBox.Scope == SearchScope.List) _model.SearchText = text;
        };
        SearchBox.ScopeChosen += ChooseScope;
        SearchBox.Submitted += query => { SearchBox.Text = ""; OpenFinder(query); };
        SearchBox.ReturnToList += FocusList;
        // A list change (navigation) clears the model's search; the field follows it while it filters the list.
        _model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellModel.SearchText)) MirrorSearch(); };
        _model.Rebuilt += UpdateSearchScope;
        FinderLayer.PointerPressed += (_, e) => { if (ReferenceEquals(e.Source, FinderLayer)) { e.Handled = true; CloseFinder(); } };
        FinderLayer.SizeChanged += (_, _) => FitFinder();
        Shell.FocusSearch = FocusSearch;
        Shell.Finder = ToggleFinder;
    }

    void MirrorSearch()
    {
        if (SearchBox.Scope != SearchScope.List || SearchBox.Text == _model.SearchText) return;
        _searchSyncing = true;
        try { SearchBox.Text = _model.SearchText; }
        finally { _searchSyncing = false; }
    }

    /// <summary>The user chose a scope: the typed text goes with them (the list filter is dropped for "Everywhere", and applied for "This list").</summary>
    void ChooseScope(SearchScope scope)
    {
        _scopeChoice = scope;
        ApplyScope(scope);
    }

    void ApplyScope(SearchScope scope)
    {
        SearchBox.SetScope(scope);
        _model.SearchText = scope == SearchScope.List ? SearchBox.Text : "";
    }

    /// <summary>"This list" only exists where a list is on screen; elsewhere (Calendar, Habits) the field searches everywhere, and goes back to the user's choice afterwards.</summary>
    void UpdateSearchScope()
    {
        var hasList = _model.IsListSection;
        SearchBox.ListAvailable = hasList;
        var wanted = hasList ? _scopeChoice : SearchScope.Everywhere;
        if (wanted == SearchBox.Scope) return;
        if (hasList) { _searchSyncing = true; try { SearchBox.Text = ""; } finally { _searchSyncing = false; } }
        ApplyScope(wanted);
    }

    /// <summary>Ctrl+F: the keyboard goes to the search field.</summary>
    bool FocusSearch()
    {
        if (!SearchBox.IsEffectivelyVisible && !SearchBox.IsVisible) return false;
        if (FinderIsOpen) CloseFinder(false);
        CloseTaskPopover(false);
        SearchBox.FocusBox();
        return true;
    }

    // ---- The finder overlay ----

    bool ToggleFinder(string? query)
    {
        if (FinderIsOpen) { CloseFinder(); return true; }
        OpenFinder(query);
        return true;
    }

    /// <summary>Shows the finder over the window, with <paramref name="query"/> typed in.</summary>
    internal void OpenFinder(string? query = null)
    {
        if (_finder is not null) { if (query is not null) CloseFinder(false); else return; }
        CloseTaskPopover(false);
        _finderReturn = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var view = new PaletteView(PaletteView.CurrentCatalog, PaletteView.CurrentCommands, string.IsNullOrWhiteSpace(query) ? null : query);
        view.Done += () => CloseFinder();
        var card = new Border
        {
            Child = view, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(0, FinderTop, 0, 0), CornerRadius = new CornerRadius(12),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 12, Blur = 40, Color = Color.FromArgb(0x55, 0, 0, 0) }),
        };
        Avalonia.Automation.AutomationProperties.SetName(card, "Search");
        _finder = view;
        FinderLayer.Children.Clear();
        FinderLayer.Children.Add(card);
        FinderLayer.IsVisible = true;
        UpdateWindowDim();
        FitFinder();
    }

    /// <summary>Closes the finder; the keyboard goes back to where it was (the list when it was in the search field).</summary>
    internal void CloseFinder(bool restoreFocus = true)
    {
        if (_finder is null) return;
        _finder = null;
        FinderLayer.Children.Clear();
        FinderLayer.IsVisible = false;
        UpdateWindowDim();
        var back = _finderReturn; _finderReturn = null;
        if (!restoreFocus) return;
        if (back is Visual v && !SearchBox.IsVisualAncestorOf(v) && v.IsEffectivelyVisible && TopLevel.GetTopLevel(v) is not null) (back as InputElement)?.Focus();
        else FocusList();
    }

    /// <summary>The card is 640 x 460 and shrinks with the window (24 px of air on every side).</summary>
    void FitFinder()
    {
        if (_finder is null) return;
        var area = FinderLayer.Bounds.Size;
        if (area.Width <= 0 || area.Height <= 0) return;
        _finder.Width = Math.Max(240, Math.Min(FinderWidth, area.Width - 48));
        _finder.Height = Math.Max(160, Math.Min(FinderHeight, area.Height - FinderTop - 24));
    }
}
