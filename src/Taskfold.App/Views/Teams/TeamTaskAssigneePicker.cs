using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>The seam previews and self tests use to swap the hosted assignee list.</summary>
public static class TeamTaskAssigneeServices
{
    public static ITeamTaskRecipientsService? Override;
    public static ITeamTaskRecipientsService Current => Override ?? new TeamTaskRecipientsClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."));
}

/// <summary>
/// "Assign task" for a shared task: Unassigned, You and the project's teammates who can edit it. Each choice of another person re-reads the current
/// teammates first (see <see cref="TeamTaskRecipientPicker"/>). Mirrors the Mac's <c>TeamTaskAssigneePicker</c>.
/// </summary>
public sealed class TeamTaskAssigneePicker : UserControl
{
    public const string FooterNames = "Only teammates with editing access to this project appear here.";
    public const string FooterDefault = "Your choice saves with the task.";

    /// <summary>The entry point.</summary>
    /// <param name="context">Account, server, team, project, the boundary access token and the person's own project role.</param>
    /// <param name="selected">The assignee now: a person id, or "" for nobody.</param>
    /// <param name="available">True while the person may still edit the task (the boundary says can_send_tasks); false shows "Assignment paused".</param>
    /// <param name="choose">Hands the choice (null = unassigned) to the task editor; returns a reason when it refuses, else null.</param>
    /// <param name="close">Closes the dialog.</param>
    /// <param name="intentFooter">Replaces the default "Your choice saves with the task." line (bulk assignment explains itself here).</param>
    public static Control Build(TeamTaskRecipientContext context, string selected, Func<bool> available, Func<TeamTaskRecipientCatalog.Person?, string?> choose, Action close, string? intentFooter = null)
        => new TeamTaskAssigneePicker(context, selected, available, choose, close, intentFooter, null);

    /// <summary>The picker over another recipients service (a selection's shared choices), used by "Assign shared tasks…".</summary>
    public static Control Create(TeamTaskRecipientContext context, string selected, Func<bool> available, Func<TeamTaskRecipientCatalog.Person?, string?> choose, Action close, string? intentFooter, ITeamTaskRecipientsService service)
        => new TeamTaskAssigneePicker(context, selected, available, choose, close, intentFooter, service);

    readonly TeamTaskRecipientContext _context;
    readonly string _selected;
    readonly Func<bool> _available;
    readonly Action _close;
    readonly string? _footer;
    readonly TeamTaskRecipientPicker _picker;
    readonly TextBox _search = new() { Watermark = "Find a teammate" };
    readonly StackPanel _list = new() { Spacing = 8 };

    /// <summary>True while the list is loading or a choice is being checked (self tests wait for it).</summary>
    public bool Working => _picker.Loading || _picker.Applying;

    internal TeamTaskAssigneePicker(TeamTaskRecipientContext context, string selected, Func<bool> available, Func<TeamTaskRecipientCatalog.Person?, string?> choose, Action close, string? footer, ITeamTaskRecipientsService? service)
    {
        _context = context; _selected = selected; _available = available; _close = close; _footer = footer;
        _picker = new TeamTaskRecipientPicker(context, service ?? TeamTaskAssigneeServices.Current, available, choose);
        _search.TextChanged += (_, _) => Fill();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(Settings.Ui.Text(footer is null ? "Assign task" : "Assign shared tasks", "inspectorTitle"));
        var cancel = Settings.Ui.Action("Cancel", () => { _picker.Invalidate(); _close(); }, "quiet");
        Grid.SetColumn(cancel, 1);
        header.Children.Add(cancel);
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(_search);
        root.Children.Add(_list);
        Content = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Fill();
        if (_available()) _ = RefreshAsync();
        DetachedFromVisualTree += (_, _) => _picker.Invalidate();
    }

    async Task RefreshAsync()
    {
        var refresh = _picker.RefreshAsync();
        Fill();
        await refresh.ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(Fill);
    }

    async Task ChooseAsync(string? id)
    {
        var choosing = _picker.ChooseAsync(id);
        Fill();
        var ok = await choosing.ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => { if (ok) _close(); else Fill(); });
    }

    void Fill()
    {
        _list.Children.Clear();
        if (!_available())
        {
            _search.IsVisible = false;
            _list.Children.Add(Settings.Ui.Text("Assignment paused", "sectionHeader"));
            _list.Children.Add(Settings.Ui.Text("Project access changed. Close this picker and reopen the task before assigning it.", "secondary"));
            return;
        }
        _search.IsVisible = true;
        var term = (_search.Text ?? "").Trim();
        bool Matches(string text) => term.Length == 0 || text.Contains(term, StringComparison.CurrentCultureIgnoreCase);
        var busy = _picker.Applying;
        var people = (_picker.Catalog?.People ?? [])
            .Where(p => p.Id != _context.Account && Matches(p.Title))
            .OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal);
        var rows = new System.Collections.Generic.List<Control?> { Choice(null, "", "Unassigned", null, Symbol.PersonProhibited, busy) };
        if (Matches("You")) rows.Add(Choice(new TeamTaskRecipientCatalog.Person(_context.Account, _context.Role, null), _context.Account, "You", null, Symbol.PersonCircle, busy));
        foreach (var p in people) rows.Add(Choice(p, p.Id, p.Title, p.Detail, Symbol.PersonCircle, busy));
        _list.Children.Add(Settings.Ui.Card(rows.ToArray()));
        _list.Children.Add(Settings.Ui.Note(FooterNames));
        _list.Children.Add(Settings.Ui.Note(_footer ?? FooterDefault));
        if (_picker.Loading) _list.Children.Add(Settings.Ui.Text("Finding teammates…", "secondary"));
        if (_picker.Applying) _list.Children.Add(Settings.Ui.Text("Checking assignment…", "secondary"));
        if (_picker.Message is { } message)
        {
            _list.Children.Add(Settings.Ui.Text(message, "secondary"));
            _list.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { Settings.Ui.Action("Refresh choices", () => _ = RefreshAsync(), "quiet", !_picker.Applying) } });
        }
    }

    Control Choice(TeamTaskRecipientCatalog.Person? person, string id, string title, string? detail, Symbol icon, bool busy)
    {
        var chosen = _selected == id;
        var check = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 16, IsVisible = chosen };
        check.Res(TemplatedControl.ForegroundProperty, "Accent");
        var row = Settings.Ui.Row(title, detail, check, icon: icon);
        row.Margin = new Thickness(0);
        var button = new Button
        {
            Content = row, IsEnabled = !busy, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = Settings.Ui.RowInset, CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        };
        button.Classes.Add("ghost");
        button.Res(TemplatedControl.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => _ = ChooseAsync(id.Length == 0 ? null : id);
        return button;
    }
}
