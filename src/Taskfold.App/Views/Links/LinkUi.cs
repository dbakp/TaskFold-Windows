using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Links;

/// <summary>
/// What every link shows the same way (Mac: LinkAwareTextView): a hover preview after a short delay, and a right-click menu with Open link,
/// Copy link, Load page title (when titles are not loaded on their own) and Share. Page titles arrive from <see cref="LinkService.Titles"/>.
/// </summary>
public static class LinkUi
{
    /// <summary>How long the pointer rests on a link before the preview shows (the Mac waits 0.7 s).</summary>
    public const int PreviewDelayMilliseconds = 700;

    /// <summary>Adds the hover preview and the context menu to a link control. <paramref name="autoFetch"/> is read each time it matters.</summary>
    public static void Attach(Control target, string url, Func<bool> autoFetch)
    {
        ToolTip.SetTip(target, new LinkPreviewCard(url, autoFetch));
        ToolTip.SetShowDelay(target, PreviewDelayMilliseconds);
        ToolTip.SetPlacement(target, PlacementMode.Bottom);
        target.ContextRequested += (_, e) => { Menu(target, url, autoFetch()).Open(target); e.Handled = true; };
    }

    /// <summary>The right-click menu of a link.</summary>
    public static ContextMenu Menu(Control anchor, string url, bool autoFetch)
    {
        MenuItem Item(string header, Func<System.Threading.Tasks.Task> run) => new() { Header = header, Command = new RelayCommand(() => _ = run()) };
        var menu = new ContextMenu();
        menu.Items.Add(Item("Open link", () => LinkService.OpenAsync(anchor, url)));
        menu.Items.Add(Item("Copy link", () => LinkService.CopyAsync(anchor, url)));
        if (!autoFetch && LinkService.Titles.TitleFor(url) is null && LinkTitleRules.IsFetchable(url))
            menu.Items.Add(Item("Load page title", async () => { if (await LinkService.Titles.RequestAsync(url) is null) Shell.Toast?.Invoke("No page title found"); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Share…", () => LinkService.ShareAsync(anchor, url)));
        return menu;
    }

    /// <summary>Keeps <paramref name="label"/> in step with the link's title while it is on screen.</summary>
    public static void Bind(TextBlock label, string url, Func<string> text)
    {
        Action<string>? handler = null;
        label.AttachedToVisualTree += (_, _) =>
        {
            label.Text = text();
            handler = changed => { if (changed == url) Dispatcher.UIThread.Post(() => label.Text = text()); };
            LinkService.Titles.Changed += handler;
        };
        label.DetachedFromVisualTree += (_, _) => { if (handler is not null) LinkService.Titles.Changed -= handler; handler = null; };
    }

    sealed class RelayCommand(Action run) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }
}

/// <summary>The hover preview: the page title (once known), the host and the full address. Title only: no images or page content are loaded.</summary>
public sealed class LinkPreviewCard : Border
{
    readonly string _url;
    readonly Func<bool> _autoFetch;
    readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
    readonly TextBlock _host = new() { FontSize = 12, MaxWidth = 300 };
    readonly TextBlock _address = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 };
    readonly TextBlock _hint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
    Action<string>? _handler;

    public LinkPreviewCard(string url, Func<bool> autoFetch)
    {
        _url = url; _autoFetch = autoFetch;
        foreach (var t in new[] { _host, _address, _hint }) t.Bind(TextBlock.ForegroundProperty, t.GetResourceObservable("TextSecondary"));
        var icon = new SymbolIcon { Symbol = Symbol.Globe, FontSize = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        var text = new StackPanel { Spacing = 2, Children = { _title, _host, _address, _hint } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { icon, text } };
        Child = row; Padding = new Thickness(4);
        Update();
        AttachedToVisualTree += (_, _) =>
        {
            if (_autoFetch()) LinkService.Titles.Prefetch(_url);
            _handler = changed => { if (changed == _url) Dispatcher.UIThread.Post(Update); };
            LinkService.Titles.Changed += _handler;
            Update();
        };
        DetachedFromVisualTree += (_, _) => { if (_handler is not null) LinkService.Titles.Changed -= _handler; _handler = null; };
    }

    /// <summary>The preview's lines (tests read them).</summary>
    public string TitleText => _title.Text ?? "";
    public string HostText => _host.Text ?? "";
    public string HintText => _hint.IsVisible ? _hint.Text ?? "" : "";

    void Update()
    {
        var cache = LinkService.Titles;
        var title = cache.TitleFor(_url);
        _title.Text = title ?? Linkify.ShortLabel(_url);
        _host.Text = Linkify.Host(_url);
        _address.Text = _url;
        _hint.Text = title is not null ? "" : cache.Loading(_url) ? "Loading page title…"
            : !LinkTitleRules.IsFetchable(_url) ? "This address is not a public web page, so no page title is loaded."
            : cache.HasFailed(_url) ? "No page title found." : _autoFetch() ? "" : "Right-click and choose Load page title to read it.";
        _hint.IsVisible = _hint.Text.Length > 0;
    }
}
