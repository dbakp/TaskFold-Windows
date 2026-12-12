using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Data;

/// <summary>Where the review's output goes. The defaults open the browser and show a save picker; self tests replace them so nothing leaves the process.</summary>
public static class PrintOutputs
{
    /// <summary>Opens the printable page (HTML text). Null means write a temporary file and open it in the default browser.</summary>
    public static Func<string, Task>? OpenPage;
    /// <summary>Saves bytes through a picker: suggested name, extension without the dot, kind label, bytes. Returns true when saved. Null means the real picker.</summary>
    public static Func<string, string, string, byte[], Task<bool>>? SaveFile;
}

/// <summary>
/// File ▸ Print or Export…, and Print on a pinned note (the Mac's PrintReviewView). A review of what will be printed: the document, an estimate of its
/// pages, the options (paper, notes, checklists) and a preview of the page, then Print, save as a web page, or Export CSV. Printing goes through the
/// browser, which owns the print dialog; the Mac draws its own PDF, so pages here are an estimate.
/// </summary>
public sealed class PrintReviewView : UserControl
{
    readonly PrintDocument _document;
    readonly Func<bool>? _isCurrent;
    PrintLayout _layout = new();
    bool _changed;
    string? _status;
    bool _statusIsError;
    readonly Grid _root = new() { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
    StackPanel _summary = new(), _options = new(), _footer = new();
    ScrollViewer _previewScroll = new();

    /// <summary>Creates the review. <paramref name="isCurrent"/> says whether the source is still what was captured (a changed source blocks output).</summary>
    public PrintReviewView(PrintDocument document, Func<bool>? isCurrent = null)
    {
        _document = document; _isCurrent = isCurrent;
        Content = _root;
        AttachedToVisualTree += (_, _) => { AppHost.Current.DataChanged += OnData; };
        DetachedFromVisualTree += (_, _) => { AppHost.Current.DataChanged -= OnData; };
        Build();
    }

    /// <summary>The options as chosen now.</summary>
    public PrintLayout Layout => _layout;
    /// <summary>True when the source changed behind the review and output is blocked.</summary>
    public bool SourceChanged => _changed;
    /// <summary>The last status line (saved, opened, failed).</summary>
    public string? Status => _status;
    /// <summary>The page estimate shown ("About 1 page · 3 tasks"), or null when the document cannot be laid out.</summary>
    public string? Summary { get; private set; }

    void OnData() { if (_isCurrent is not null && !_isCurrent()) { _changed = true; Build(); } }

    // ---- Options (also what a test drives) ----

    /// <summary>Sets the paper size.</summary>
    public void SetPaper(PrintPaper paper) { _layout = _layout with { Paper = paper }; _status = null; Build(); }
    /// <summary>Includes or leaves out notes.</summary>
    public void SetNotes(bool on) { _layout = _layout with { Notes = on }; _status = null; Build(); }
    /// <summary>Includes or leaves out checklists (subtasks).</summary>
    public void SetChecklists(bool on) { _layout = _layout with { Checklists = on }; _status = null; Build(); }

    void Build()
    {
        _root.Children.Clear();
        _summary = new StackPanel { Spacing = 4, Margin = new Thickness(20, 16, 20, 8) };
        _options = new StackPanel { Spacing = 8, Margin = new Thickness(20, 0, 16, 16) };
        _footer = new StackPanel { Spacing = 8, Margin = new Thickness(20, 12, 20, 16) };
        _previewScroll = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        if (_changed)
        {
            var card = K.Stack(6, K.Text("Document changed", null, weight: FontWeight.SemiBold, size: 18),
                K.Text("Close this preview and reopen it from your current list. Your saved work is unchanged.", "meta", "TextSecondary"));
            card.Margin = new Thickness(24);
            Grid.SetRowSpan(card, 3);
            _root.Children.Add(card);
            Summary = null;
            return;
        }

        string? failure = null;
        try { Summary = PrintReview.PageLabel(_document, _layout) + " · " + PrintReview.ItemLabel(_document); }
        catch (FeatureFailure f) { Summary = null; failure = f.Message; }

        var title = K.Text(_document.Title, "inspectorTitle");
        title.MaxLines = 2; title.TextTrimming = TextTrimming.CharacterEllipsis;
        _summary.Children.Add(title);
        if (_document.Subtitle.Length > 0) _summary.Children.Add(K.Text(_document.Subtitle, "meta", "TextSecondary"));
        _summary.Children.Add(K.Text(failure ?? Summary!, "meta", failure is null ? "TextSecondary" : "Crimson"));
        Grid.SetRow(_summary, 0);
        _root.Children.Add(_summary);

        // Middle: options on the left, the page on the right.
        var middle = new Grid { ColumnDefinitions = new ColumnDefinitions("230,*") };
        BuildOptions();
        middle.Children.Add(_options);
        var stage = new Border { Child = _previewScroll, Background = K.Brush("Sidebar"), BorderBrush = K.Brush("Separator"), BorderThickness = new Thickness(1, 1, 0, 1), Margin = new Thickness(0, 0, 0, 0) };
        Grid.SetColumn(stage, 1);
        middle.Children.Add(stage);
        _previewScroll.Content = failure is null ? Page() : new TextBlock { Text = failure, Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap, Foreground = K.Brush("Crimson") };
        Grid.SetRow(middle, 1);
        _root.Children.Add(middle);

        BuildFooter(failure is null);
        Grid.SetRow(_footer, 2);
        _root.Children.Add(_footer);
    }

    void BuildOptions()
    {
        _options.Children.Add(K.Text("Page", "sectionHeader", wrap: false));
        var paper = new ComboBox { ItemsSource = new[] { PrintLayout.PaperName(PrintPaper.A4), PrintLayout.PaperName(PrintPaper.Letter) }, SelectedIndex = (int)_layout.Paper, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "printPaper" };
        Avalonia.Automation.AutomationProperties.SetName(paper, "Paper size");
        paper.SelectionChanged += (_, _) => { var chosen = (PrintPaper)Math.Max(0, paper.SelectedIndex); if (chosen != _layout.Paper) SetPaper(chosen); };
        _options.Children.Add(paper);
        if (_document.NoteOnly) return;
        _options.Children.Add(K.Text("Content", "sectionHeader", wrap: false));
        var notes = new CheckBox { Content = "Include notes", IsChecked = _layout.Notes, Tag = "printIncludeNotes" };
        notes.IsCheckedChanged += (_, _) => { if ((notes.IsChecked == true) != _layout.Notes) SetNotes(notes.IsChecked == true); };
        var lists = new CheckBox { Content = "Include checklists", IsChecked = _layout.Checklists, Tag = "printIncludeChecklists" };
        lists.IsCheckedChanged += (_, _) => { if ((lists.IsChecked == true) != _layout.Checklists) SetChecklists(lists.IsChecked == true); };
        _options.Children.Add(notes);
        _options.Children.Add(lists);
        _options.Children.Add(K.Text(_document.HierarchyResults
            ? "Includes matching tasks and subtasks with their parent paths. Nonmatching checklist items are excluded."
            : "Includes all matching tasks and collapsed groups. Checklists include their nested items.", "meta", "TextSecondary"));
    }

    void BuildFooter(bool ready)
    {
        if (_status is { Length: > 0 } status) _footer.Children.Add(K.Text(status, "meta", _statusIsError ? "Crimson" : "TextSecondary"));
        var print = K.Btn("Print…", () => _ = PrintAsync(), "primary");
        print.IsEnabled = ready; print.Tag = "printNow";
        var save = K.Btn("Save as web page…", () => _ = SavePageAsync());
        save.IsEnabled = ready; save.Tag = "printSavePage";
        var buttons = K.Wrap(8, print, save);
        if (!_document.NoteOnly)
        {
            var csv = K.Btn("Export CSV…", () => _ = ExportCsvAsync());
            csv.IsEnabled = ready; csv.Tag = "printCsv";
            buttons.Children.Add(csv);
        }
        var close = K.Btn("Close", () => Shell.CloseDialog(this));
        var line = K.Split(buttons, close);
        _footer.Children.Add(line);
        _footer.Children.Add(K.Text("Print opens the page in your browser. Choose Print there, or pick Save as PDF as the printer.", "meta", "TextSecondary"));
    }

    // ---- The page ----

    static readonly IBrush Ink = new SolidColorBrush(Color.FromRgb(0x1f, 0x1f, 0x1f)), Quiet = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)), Accent = new SolidColorBrush(Color.FromRgb(0xc7, 0x0f, 0x3d));

    static TextBlock Line(string text, double size, FontWeight weight = FontWeight.Normal, IBrush? brush = null, double top = 0)
        => new() { Text = text, FontSize = size, FontWeight = weight, Foreground = brush ?? Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };

    /// <summary>A sheet of paper (always white with dark ink, in either theme) showing what will print.</summary>
    Control Page()
    {
        var a4 = _layout.Paper == PrintPaper.A4;
        var width = a4 ? 480.0 : 495.0;
        var sheet = new StackPanel { Spacing = 0 };
        sheet.Children.Add(Line(_document.Title, 24, FontWeight.Bold));
        sheet.Children.Add(Line(_document.Subtitle, 12, brush: Quiet, top: 2));
        if (_document.Groups.All(g => g.Items.Count == 0)) sheet.Children.Add(Line("No matching tasks", 13, top: 12));
        foreach (var group in _document.Groups.Where(g => g.Items.Count > 0))
        {
            if (group.Title.Length > 0) sheet.Children.Add(Line(group.Title, 14, FontWeight.Bold, Accent, 16));
            foreach (var item in PrintReview.Visible(group, _layout))
            {
                var inset = Math.Min(6, item.Depth) * 12;
                var entry = new StackPanel { Margin = new Thickness(inset, 8, 0, 0), Spacing = 1 };
                if (!_document.NoteOnly)
                {
                    entry.Children.Add(Line((item.Completable ? item.Completed ? "☑ " : "☐ " : "") + item.Title, 13, FontWeight.Bold));
                    if (item.Metadata.Length > 0) { var meta = Line(item.Metadata, 12, brush: Quiet); meta.Margin = new Thickness(15, 0, 0, 0); entry.Children.Add(meta); }
                }
                if (PrintReview.ShowsNotes(_document, _layout) && item.Notes.Length > 0) entry.Children.Add(Note(item.Notes, _document.NoteOnly ? 0 : 15));
                sheet.Children.Add(entry);
            }
        }
        var paper = new Border
        {
            Child = sheet, Width = width, MinHeight = width * (a4 ? 1.414 : 1.294), Padding = new Thickness(36, 40),
            Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xd8, 0xd8, 0xd8)), BorderThickness = new Thickness(1),
            Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Tag = "printPage",
        };
        Avalonia.Automation.AutomationProperties.SetName(paper, "Preview of the printed page");
        return paper;
    }

    static Control Note(string raw, double indent)
    {
        var document = NoteMarkup.Document(raw);
        var stack = new StackPanel { Margin = new Thickness(indent, 3, 0, 0), Spacing = 2 };
        if (document.OriginalOnly) { stack.Children.Add(Line(raw, 12)); return stack; }
        foreach (var block in document.Blocks)
        {
            var kind = block.Kind;
            switch (kind.Type)
            {
                case NoteBlockType.Divider: stack.Children.Add(new Border { Height = 1, Background = Quiet, Opacity = .4, Margin = new Thickness(0, 4) }); continue;
                case NoteBlockType.Space: stack.Children.Add(new Border { Height = 4 }); continue;
                case NoteBlockType.Code:
                    var code = Line(block.Text, 11); code.FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"); stack.Children.Add(code); continue;
            }
            var text = new TextBlock { FontSize = 12, Foreground = Ink, TextWrapping = TextWrapping.Wrap };
            var lead = kind.Type switch { NoteBlockType.Bullet => "• ", NoteBlockType.Numbered => kind.Marker + " ", _ => "" };
            if (lead.Length > 0) text.Inlines!.Add(new Run(lead));
            foreach (var span in NoteMarkup.Inline(block.Text).Spans)
            {
                var run = new Run(span.Text);
                if (span.Style.HasFlag(NoteSpanStyle.Bold) || kind.Type == NoteBlockType.Heading) run.FontWeight = FontWeight.Bold;
                if (span.Style.HasFlag(NoteSpanStyle.Italic)) run.FontStyle = FontStyle.Italic;
                if (span.Style.HasFlag(NoteSpanStyle.Strikethrough)) run.TextDecorations = TextDecorations.Strikethrough;
                if (span.Style.HasFlag(NoteSpanStyle.Code)) run.FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace");
                text.Inlines!.Add(run);
                if (span.Link is { Length: > 0 } link) text.Inlines.Add(new Run(" (" + link + ")") { Foreground = Quiet });
            }
            if (kind.Type == NoteBlockType.Heading) { text.FontSize = kind.Level <= 2 ? 15 : 13; text.Margin = new Thickness(0, 6, 0, 0); }
            if (kind.Type == NoteBlockType.Quote) { text.Foreground = Quiet; text.Margin = new Thickness(8, 0, 0, 0); }
            if (kind.Type is NoteBlockType.Bullet or NoteBlockType.Numbered) text.Margin = new Thickness(block.Depth * 8, 0, 0, 0);
            stack.Children.Add(text);
        }
        return stack;
    }

    // ---- Output ----

    bool Allowed()
    {
        if (_isCurrent is null || _isCurrent()) return true;
        _changed = true; Build(); return false;
    }

    void Say(string text, bool error = false)
    {
        _status = text; _statusIsError = error;
        Build();
    }

    /// <summary>Opens the printable page in the browser, where the print dialog is.</summary>
    public async Task PrintAsync()
    {
        if (!Allowed()) return;
        try
        {
            var html = PrintReview.Html(_document, _layout);
            await OpenPageAsync(html);
            Say("Opened in your browser. Choose Print there, or Save as PDF.");
        }
        catch (FeatureFailure f) { Say(f.Message, true); }
        catch (Exception e) { Say("Couldn’t open the print page. " + e.Message, true); }
    }

    /// <summary>Saves the printable page as an HTML file.</summary>
    public async Task SavePageAsync()
    {
        if (!Allowed()) return;
        try
        {
            var html = PrintReview.Html(_document, _layout);
            if (await SaveAsync(PrintReview.FileName(_document.Title) + ".html", "html", "Web page", Encoding.UTF8.GetBytes(html))) Say("Page saved");
        }
        catch (FeatureFailure f) { Say(f.Message, true); }
        catch (Exception e) { Say("Couldn’t save the page. " + e.Message, true); }
    }

    /// <summary>Saves the displayed rows as a Taskfold CSV with the chosen notes and checklist options.</summary>
    public async Task ExportCsvAsync()
    {
        if (!Allowed()) return;
        try
        {
            var output = TaskRowCsv.Make(_document, _layout.Notes, _layout.Checklists);
            if (await SaveAsync(PrintReview.FileName(_document.Title) + ".csv", "csv", "CSV", output.Data)) Say($"CSV saved · {output.Rows.Count} rows");
        }
        catch (FeatureFailure f) { Say(f.Message, true); }
        catch (Exception e) { Say("Couldn’t export the CSV. " + e.Message, true); }
    }

    async Task<bool> SaveAsync(string name, string extension, string kind, byte[] bytes)
    {
        if (PrintOutputs.SaveFile is { } fake) return await fake(name, extension, kind, bytes);
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return false;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save " + kind.ToLowerInvariant(), SuggestedFileName = name, DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(kind) { Patterns = ["*." + extension] }],
        });
        if (file is null) return false;
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await stream.WriteAsync(bytes);
        return true;
    }

    static async Task OpenPageAsync(string html)
    {
        if (PrintOutputs.OpenPage is { } fake) { await fake(html); return; }
        var path = Path.Combine(Path.GetTempPath(), $"taskfold-print-{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(path, html);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }
}
