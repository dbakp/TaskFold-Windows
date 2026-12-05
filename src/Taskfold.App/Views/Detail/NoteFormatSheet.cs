using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>Applies the Mac's note formatting commands to the selection of a <see cref="TextBox"/>.</summary>
public static class NoteEditing
{
    /// <summary>Runs an inline or line style; returns the refusal message, or null.</summary>
    public static string? Format(TextBox box, NoteStyle style, string url = "", NoteRange? span = null)
    {
        try
        {
            var edit = NoteFormatting.Apply(style, box.Text ?? "", span ?? Selection(box), url);
            Set(box, edit);
            return null;
        }
        catch (NoteFormattingException e) { return e.Message; }
    }

    /// <summary>Sets a paragraph style (Body, Heading 1-3) on the selected lines; returns the refusal message, or null.</summary>
    public static string? Paragraph(TextBox box, NoteParagraphStyle style)
    {
        try { Set(box, NoteFormatting.Paragraph(style, box.Text ?? "", Selection(box))); return null; }
        catch (NoteFormattingException e) { return e.Message; }
    }

    /// <summary>The selection (or the caret) as a UTF-16 range.</summary>
    public static NoteRange Selection(TextBox box)
    {
        var text = box.Text ?? "";
        var a = Math.Clamp(Math.Min(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        var b = Math.Clamp(Math.Max(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        if (a == b) { a = b = Math.Clamp(box.CaretIndex, 0, text.Length); }
        return new NoteRange(a, b - a);
    }

    static void Set(TextBox box, NoteEdit edit)
    {
        box.Text = edit.Text;
        if (edit.Selection.Location == NoteRange.NotFound) return;
        var start = Math.Clamp(edit.Selection.Location, 0, edit.Text.Length);
        var end = Math.Clamp(edit.Selection.Location + edit.Selection.Length, start, edit.Text.Length);
        box.SelectionStart = start; box.SelectionEnd = end; box.CaretIndex = end;
    }

    /// <summary>The paragraph style for Ctrl+Alt+0..3 (Mac ⌥⌘0-3), or null.</summary>
    public static NoteParagraphStyle? ParagraphKey(KeyEventArgs e)
    {
        if (e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Alt)) return null;
        return e.Key switch
        {
            Key.D0 or Key.NumPad0 => NoteParagraphStyle.Body,
            Key.D1 or Key.NumPad1 => NoteParagraphStyle.Heading1,
            Key.D2 or Key.NumPad2 => NoteParagraphStyle.Heading2,
            Key.D3 or Key.NumPad3 => NoteParagraphStyle.Heading3,
            _ => null,
        };
    }
}

/// <summary>
/// The "Format notes…" sheet (Swift <c>NoteFormattingView</c>): a Write/Preview switch, the formatting toolbar (Bold, Italic,
/// Strikethrough, Text style, Bullets, Numbered list, Quote, Code, Link), the text, and Apply/Cancel. The text it applies is
/// plain Markdown-style source, byte-for-byte what the Mac writes to the task's <c>description</c>.
/// </summary>
public sealed class NoteFormatSheet : UserControl
{
    readonly string _original;
    readonly Func<string, System.Threading.Tasks.Task<string?>> _apply;
    readonly string _confirm;
    readonly TextBox _text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Watermark = "Your note starts here", MinHeight = 340, FontSize = 14 };
    readonly TextBlock _message = new() { Foreground = K.Brush("Crimson"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    readonly StackPanel _link = new() { Spacing = 6, IsVisible = false };
    readonly TextBox _url = new() { Watermark = "Web address", Text = "https://" };
    readonly WrapPanel _toolbar = new() { Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 4 };
    readonly Border _writePane = new();
    readonly ScrollViewer _previewPane = new() { IsVisible = false };
    readonly NoteView _preview = new() { Background = Brushes.Transparent };
    readonly StackPanel _discard = new() { Spacing = 6, IsVisible = false };
    readonly ToggleButton _write = new() { Content = "Write", IsChecked = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
    readonly ToggleButton _read = new() { Content = "Preview", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
    readonly Button _applyButton;
    readonly Button _contents = new() { Content = K.Wrap(6, new SymbolIcon { Symbol = Symbol.TextBulletList, FontSize = 14 }, K.Text("Jump to section", null, wrap: false)), IsVisible = false };
    NoteRange _linkSpan;

    /// <summary>Creates the sheet for <paramref name="original"/>; <paramref name="apply"/> returns a review message, or null once the text is accepted.</summary>
    public NoteFormatSheet(string original, Func<string, System.Threading.Tasks.Task<string?>> apply, string confirmation = "Apply")
    {
        _original = original; _apply = apply; _confirm = confirmation;
        _text.Text = original;
        _applyButton = K.Btn(confirmation, () => _ = ApplyAsync(), "primary");
        _applyButton.IsDefault = false;
        ToolTip.SetTip(_applyButton, confirmation + " (Ctrl+Enter)");

        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        modes.Children.Add(_write); modes.Children.Add(_read);
        _write.Click += (_, _) => Mode(false);
        _read.Click += (_, _) => Mode(true);

        Tool("Bold", Symbol.TextBold, NoteStyle.Bold, "Ctrl+B");
        Tool("Italic", Symbol.TextItalic, NoteStyle.Italic, "Ctrl+I");
        Tool("Strikethrough", Symbol.TextStrikethrough, NoteStyle.Strikethrough, "Ctrl+Shift+X");
        _toolbar.Children.Add(ParagraphMenu());
        Tool("Bullets", Symbol.TextBulletList, NoteStyle.Bullet);
        Tool("Numbered list", Symbol.TextNumberList, NoteStyle.Numbered);
        Tool("Quote", Symbol.TextQuote, NoteStyle.Quote);
        Tool("Code", Symbol.Code, NoteStyle.Code);
        var linkButton = ToolButton("Link", Symbol.Link, null);
        linkButton.Click += (_, _) => BeginLink();
        _toolbar.Children.Add(linkButton);

        _link.Children.Add(_url);
        _link.Children.Add(K.Text("The selected words become the link label. Only web links are supported.", "meta", "TextSecondary"));
        _link.Children.Add(K.Wrap(8, K.Btn("Add link", ConfirmLink, "primary small"), K.Btn("Cancel", () => { _link.IsVisible = false; Message(null); _text.Focus(); })));

        _contents.Classes.Add("ghost");
        _contents.Click += (_, _) => ShowContents();

        _writePane.Child = K.Stack(8, _toolbar, _link, _text,
            K.Text("Select words or lines, then choose a style. Preview before applying; the original text stays available.", "meta", "TextSecondary"));
        _previewPane.Content = new Border { Padding = new Thickness(4, 8), Child = _preview };

        _discard.Children.Add(K.Text("Discard your formatting changes?", null, weight: FontWeight.SemiBold));
        _discard.Children.Add(K.Wrap(8, K.Btn("Discard changes", CloseSheet, "quiet small"), K.Btn("Keep editing", () => _discard.IsVisible = false, "quiet small")));

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        var cancel = K.Btn("Cancel", Cancel, "quiet");
        Grid.SetColumn(cancel, 1); Grid.SetColumn(_applyButton, 2);
        footer.Children.Add(cancel); footer.Children.Add(_applyButton);

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(18) };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        top.Children.Add(modes);
        Grid.SetColumn(_contents, 2); top.Children.Add(_contents);
        body.Children.Add(top);
        var panes = new Grid(); panes.Children.Add(_writePane); panes.Children.Add(_previewPane);
        Grid.SetRow(panes, 1); body.Children.Add(panes);
        Grid.SetRow(_message, 2); body.Children.Add(_message);
        Grid.SetRow(_discard, 3); body.Children.Add(_discard);
        Grid.SetRow(footer, 4); body.Children.Add(footer);
        Content = body;

        AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _text.TextChanged += (_, _) => { if (_message.IsVisible && !_busy) Message(null); };
        AttachedToVisualTree += (_, _) => _text.Focus();
    }

    bool _busy;

    /// <summary>The text being edited.</summary>
    public string Text { get => _text.Text ?? ""; set => _text.Text = value; }
    /// <summary>The text box (for the self test).</summary>
    internal TextBox Editor => _text;
    /// <summary>The review or refusal message on screen, or null.</summary>
    public string? CurrentMessage => _message.IsVisible ? _message.Text : null;
    /// <summary>True while the preview is shown.</summary>
    public bool Previewing => _previewPane.IsVisible;
    internal NoteView Preview => _preview;
    internal bool Changed => !string.Equals(Text, _original, StringComparison.Ordinal);

    Button ToolButton(string title, Symbol symbol, string? tip)
    {
        var button = new Button { Content = K.Wrap(5, new SymbolIcon { Symbol = symbol, FontSize = 15 }, K.Text(title, "meta", wrap: false)) };
        button.Classes.Add("quiet"); button.Padding = new Thickness(8, 4);
        ToolTip.SetTip(button, tip is null ? title : title + " (" + tip + ")");
        AutomationProperties_Name(button, title);
        return button;
    }

    static void AutomationProperties_Name(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    void Tool(string title, Symbol symbol, NoteStyle style, string? shortcut = null)
    {
        var button = ToolButton(title, symbol, shortcut);
        button.Click += (_, _) => Format(style);
        _toolbar.Children.Add(button);
    }

    Control ParagraphMenu()
    {
        var menu = new MenuFlyout();
        foreach (var style in Enum.GetValues<NoteParagraphStyle>())
        {
            var captured = style;
            var item = new MenuItem { Header = style.Title(), InputGesture = new KeyGesture(Key.D0 + (style.Level() ?? 0), KeyModifiers.Control | KeyModifiers.Alt) };
            item.Click += (_, _) => Paragraph(captured);
            menu.Items.Add(item);
        }
        var button = ToolButton("Text style", Symbol.TextFont, null);
        button.Flyout = menu;
        ToolTip.SetTip(button, "Choose a heading level or return to body text");
        return button;
    }

    // ---- Commands ----

    /// <summary>Runs an inline or line style on the selection.</summary>
    public void Format(NoteStyle style, string url = "", NoteRange? span = null)
    {
        if (_previewPane.IsVisible || (_link.IsVisible && style != NoteStyle.Link)) return;
        var error = NoteEditing.Format(_text, style, url, span);
        Message(error);
        if (error is null) _text.Focus();
    }

    /// <summary>Sets the paragraph style (Body, Heading 1-3) of the selected lines.</summary>
    public void Paragraph(NoteParagraphStyle style)
    {
        if (_previewPane.IsVisible || _link.IsVisible) return;
        var error = NoteEditing.Paragraph(_text, style);
        Message(error);
        if (error is null) _text.Focus();
    }

    void BeginLink()
    {
        if (_previewPane.IsVisible) return;
        _linkSpan = NoteEditing.Selection(_text);
        _url.Text = "https://"; Message(null);
        _link.IsVisible = true; _url.Focus(); _url.CaretIndex = _url.Text.Length;
    }

    /// <summary>Opens the link row with the current selection (also used by the self test).</summary>
    internal void StartLink(string url) { BeginLink(); _url.Text = url; }

    /// <summary>Applies the link typed in the link row to the selection captured when it opened.</summary>
    internal void ConfirmLink()
    {
        var error = NoteEditing.Format(_text, NoteStyle.Link, _url.Text ?? "", _linkSpan);
        Message(error);
        if (error is null) { _link.IsVisible = false; _text.Focus(); }
    }

    void Mode(bool preview)
    {
        _write.IsChecked = !preview; _read.IsChecked = preview;
        _previewPane.IsVisible = preview; _writePane.IsVisible = !preview;
        if (!preview) { _text.Focus(); _contents.IsVisible = false; return; }
        _preview.Text = Text.Length == 0 ? "" : Text;
        if (Text.Length == 0) { _preview.Text = ""; }
        _contents.IsVisible = _preview.Prepared is { Headings.Count: > 1 } p && !p.Document.OriginalOnly;
    }

    /// <summary>Switches between Write and Preview.</summary>
    internal void ShowPreview(bool on) => Mode(on);

    void ShowContents()
    {
        if (_preview.Prepared is not { } prepared) return;
        var menu = new MenuFlyout();
        foreach (var heading in prepared.Headings)
        {
            var id = heading.Id;
            var item = new MenuItem { Header = new string(' ', Math.Max(0, heading.Level - 1) * 2) + heading.Title };
            item.Click += (_, _) => _preview.BlockControl(id)?.BringIntoView();
            menu.Items.Add(item);
        }
        menu.ShowAt(_contents);
    }

    void Message(string? text)
    {
        _message.Text = text ?? ""; _message.IsVisible = !string.IsNullOrEmpty(text);
    }

    /// <summary>Hands the text to the caller; closes the sheet when it is accepted, otherwise shows the caller's message.</summary>
    public async System.Threading.Tasks.Task ApplyAsync()
    {
        _busy = true;
        try
        {
            var error = await _apply(Text);
            if (error is null) CloseSheet(); else Message(error);
        }
        finally { _busy = false; }
    }

    void Cancel()
    {
        if (Changed) _discard.IsVisible = true; else CloseSheet();
    }

    void CloseSheet() => Shell.CloseDialog(this);

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Enter) { _ = ApplyAsync(); e.Handled = true; return; }
        if (e.Key == Key.Escape) { if (_link.IsVisible) { _link.IsVisible = false; _text.Focus(); } else Cancel(); e.Handled = true; return; }
        if (_previewPane.IsVisible) return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.B) { Format(NoteStyle.Bold); e.Handled = true; }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.I) { Format(NoteStyle.Italic); e.Handled = true; }
        else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.X) { Format(NoteStyle.Strikethrough); e.Handled = true; }
        else if (NoteEditing.ParagraphKey(e) is { } style) { Paragraph(style); e.Handled = true; }
    }

    /// <summary>Shows the sheet as a dialog over the main window.</summary>
    public static System.Threading.Tasks.Task ShowAsync(string original, Func<string, System.Threading.Tasks.Task<string?>> apply, string title = "Format notes", string confirmation = "Apply")
        => Shell.ShowDialogAsync(new NoteFormatSheet(original, apply, confirmation), title, 640, 640);
}
