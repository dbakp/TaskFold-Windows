using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// A note rendered as the Mac's <c>NoteMarkupPreview</c> does: native blocks (paragraphs, three heading sizes, bullets, numbered
/// items with their own marker, quotes, code, dividers) with bold, italic, strikethrough, code and safe web links inside the text.
/// It never loads images, HTML or other resources; links open in the default browser only after <see cref="NoteMarkup.SafeUrl"/>.
/// A bare address reads as its page title and host ("Design resources · apple.com") once the title is known, as on the Mac; words the author chose are kept.
/// Titles are fetched by <see cref="LinkService"/> (title only, public pages only); a link also has a hover preview and an Open, Copy, Share menu.
/// </summary>
public sealed class NoteView : UserControl
{
    readonly StackPanel _blocks = new() { Spacing = 10 };
    readonly Dictionary<int, Control> _byBlock = new();
    CancellationTokenSource? _loading;
    string _text = "";

    /// <summary>The prepared model behind what is shown (null while loading).</summary>
    public NotePrepared? Prepared { get; private set; }

    /// <summary>Says whether page titles may load on their own for this note (the current user's own task in a project that is not shared). Null means no.</summary>
    public Func<bool>? MayAutoFetchTitles { get; set; }

    /// <summary>Raised when the user clicks the note away from a link (the inspector uses it to start editing).</summary>
    public event EventHandler? Activated;

    public NoteView() { Content = _blocks; }

    /// <summary>The note text currently shown.</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (_text == value && Prepared is not null) return;
            _text = value;
            _loading?.Cancel();
            if (value.Length <= 20_000) { Show(new NotePrepared(value)); return; }
            Prepared = null;
            _blocks.Children.Clear();
            _blocks.Children.Add(K.Text("Preparing note…", "note"));
            var source = value; var cts = _loading = new CancellationTokenSource();
            _ = Load(source, cts);
        }
    }

    async System.Threading.Tasks.Task Load(string source, CancellationTokenSource cts)
    {
        try
        {
            var prepared = await NotePrepared.LoadAsync(source, cts.Token);
            if (!cts.IsCancellationRequested && _text == source) Show(prepared);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>True when the note has anything other than plain paragraphs (and is small enough to read formatted).</summary>
    public bool Formatted => Prepared is { } p && p.Document.Formatted && !p.Document.OriginalOnly;

    /// <summary>Scrolls nothing here (the host does); returns the control of a block for "jump to section".</summary>
    public Control? BlockControl(int id) => _byBlock.GetValueOrDefault(id);

    void Show(NotePrepared prepared)
    {
        Prepared = prepared;
        _blocks.Children.Clear(); _byBlock.Clear();
        if (prepared.Document.OriginalOnly)
        {
            _blocks.Children.Add(new TextBlock { Text = prepared.Source, TextWrapping = TextWrapping.Wrap });
            return;
        }
        foreach (var block in prepared.Document.Blocks)
        {
            var control = Build(prepared, block);
            _byBlock[block.Id] = control;
            _blocks.Children.Add(control);
        }
    }

    Control Build(NotePrepared prepared, NoteBlock block)
    {
        prepared.InlineText.TryGetValue(block.Id, out var inline);
        switch (block.Kind.Type)
        {
            case NoteBlockType.Heading:
            {
                var size = block.Kind.Level switch { 1 => 20d, 2 => 17d, _ => 15d };
                return Block(inline, block.Text, size, Weight.SemiBold);
            }
            case NoteBlockType.Bullet: return Item("•", Block(inline, block.Text), block.Depth);
            case NoteBlockType.Numbered: return Item(block.Kind.Marker, Block(inline, block.Text), block.Depth);
            case NoteBlockType.Quote:
            {
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*"), ColumnSpacing = 12, Margin = new Thickness(block.Depth * 12, 0, 0, 0) };
                grid.Children.Add(new Border { Background = K.Brush("TextSecondary"), Opacity = 0.35, CornerRadius = new CornerRadius(2) });
                var text = Block(inline, block.Text); text.Foreground = K.Brush("TextSecondary");
                Grid.SetColumn(text, 1); grid.Children.Add(text);
                return grid;
            }
            case NoteBlockType.Code:
            {
                var stack = new StackPanel { Spacing = 6 };
                if (block.Kind.Info.Length > 0) stack.Children.Add(K.Text(block.Kind.Info, "meta", "TextSecondary"));
                stack.Children.Add(new TextBlock { Text = block.Text, FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"), TextWrapping = TextWrapping.Wrap });
                return new Border { Child = stack, Background = K.Brush("Tray"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12) };
            }
            case NoteBlockType.Divider: return new Border { Height = 1, Background = K.Brush("Separator"), Margin = new Thickness(0, 4) };
            case NoteBlockType.Space: return new Border { Height = 2 };
            default: return Block(inline, block.Text);
        }
    }

    Control Item(string marker, TextBlock text, int depth)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Margin = new Thickness(depth * 14, 0, 0, 0) };
        var m = K.Text(marker, null, "TextSecondary", wrap: false);
        m.MinWidth = 12; m.HorizontalAlignment = HorizontalAlignment.Right; m.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(m);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        return grid;
    }

    TextBlock Block(NoteInline? inline, string raw, double? size = null, Weight? weight = null)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (size is { } s) block.FontSize = s;
        if (weight is { } w) block.FontWeight = w;
        if (inline is null || inline.Spans.Count == 0) { block.Text = inline?.Text ?? raw; return block; }
        foreach (var span in inline.Spans)
        {
            if (span.Link is { } url) { block.Inlines!.Add(new InlineUIContainer(LinkButton(span, url))); continue; }
            var run = new Run(span.Text);
            if (span.Style.HasFlag(NoteSpanStyle.Bold)) run.FontWeight = Weight.Bold;
            if (span.Style.HasFlag(NoteSpanStyle.Italic)) run.FontStyle = FontStyle.Italic;
            if (span.Style.HasFlag(NoteSpanStyle.Strikethrough)) run.TextDecorations = TextDecorations.Strikethrough;
            if (span.Style.HasFlag(NoteSpanStyle.Code)) { run.FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"); run.Background = K.Brush("Tray"); }
            block.Inlines!.Add(run);
        }
        return block;
    }

    Control LinkButton(NoteSpan span, string url)
    {
        var auto = MayAutoFetchTitles?.Invoke() ?? false;
        var bare = LinkTitleRules.IsBare(span.Text, url);
        var label = new TextBlock { Text = bare ? LinkService.Titles.LabelFor(url) : span.Text, TextDecorations = TextDecorations.Underline, Foreground = K.Brush("Accent") };
        if (bare) { if (auto) LinkService.Titles.Prefetch(url); Links.LinkUi.Bind(label, url, () => LinkService.Titles.LabelFor(url)); }
        if (span.Style.HasFlag(NoteSpanStyle.Bold)) label.FontWeight = Weight.Bold;
        if (span.Style.HasFlag(NoteSpanStyle.Italic)) label.FontStyle = FontStyle.Italic;
        var button = new Button { Content = label, Padding = new Thickness(0), Margin = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), MinHeight = 0, MinWidth = 0 };
        button.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        Links.LinkUi.Attach(button, url, () => MayAutoFetchTitles?.Invoke() ?? false);
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            await LinkService.OpenAsync(this, url);
        };
        return button;
    }

    protected override void OnPointerReleased(Avalonia.Input.PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!e.Handled && e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left) Activated?.Invoke(this, EventArgs.Empty);
    }
}
