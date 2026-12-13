using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Manage a project's sections: rename inline, move up or down, delete, add.</summary>
public partial class ManageSectionsView : UserControl
{
    readonly string _projectId;
    readonly string _projectName;

    public ManageSectionsView() : this(new JsonObject { ["id"] = "", ["name"] = "Project" }) { }

    public ManageSectionsView(JsonObject project)
    {
        InitializeComponent();
        _projectId = project.Id();
        _projectName = project.StrOr("name");
        Frame.Title = "Sections · " + _projectName;
        NewBox.TextChanged += (_, _) => AddButton.IsEnabled = NewBox.Text?.Trim().Length > 0;
        AttachedToVisualTree += (_, _) => { AppHost.Current.DataChanged += Rebuild; };
        DetachedFromVisualTree += (_, _) => AppHost.Current.DataChanged -= Rebuild;
        Rebuild();
    }

    static Button Icon(Symbol symbol, string tip, Action click, bool enabled = true)
    {
        var button = new Button { Classes = { "ghost" }, Content = new SymbolIcon { Symbol = symbol, FontSize = 15 }, IsEnabled = enabled };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    void Rebuild()
    {
        var sections = OrganizeActions.Sections(_projectId);
        Rows.Children.Clear();
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var index = i;
            var box = new TextBox { Text = section.StrOr("name"), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            async void Commit()
            {
                var name = box.Text?.Trim() ?? "";
                if (name.Length == 0) { box.Text = section.StrOr("name"); return; }
                if (name != section.StrOr("name")) await OrganizeActions.RenameSectionAsync(section, name);
            }
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 2 };
            row.Children.Add(box);
            var up = Icon(Symbol.ArrowUp, "Move up", async () => { await OrganizeActions.MoveSectionAsync(_projectId, section.Id(), -1); Rebuild(); }, index > 0);
            var down = Icon(Symbol.ArrowDown, "Move down", async () => { await OrganizeActions.MoveSectionAsync(_projectId, section.Id(), 1); Rebuild(); }, index < sections.Count - 1);
            var delete = Icon(Symbol.Delete, "Delete section", () => _ = DeleteAsync(section));
            Grid.SetColumn(up, 1); Grid.SetColumn(down, 2); Grid.SetColumn(delete, 3);
            row.Children.Add(up); row.Children.Add(down); row.Children.Add(delete);
            Rows.Children.Add(row);
        }
        EmptyText.IsVisible = sections.Count == 0;
    }

    async Task DeleteAsync(JsonObject section)
    {
        var count = AppHost.Current.Rows("tasks").Count(t => t.StrOr("section_id") == section.Id());
        var message = count == 0 ? "The section is empty." : count == 1 ? "Its 1 task stays in the project, without a section." : $"Its {count} tasks stay in the project, without a section.";
        if (!await ConfirmDialog.AskAsync($"Delete the section “{section.StrOr("name")}”?", message, "Delete section", true, true)) return;
        await OrganizeActions.DeleteSectionAsync(section);
        Rebuild();
    }

    void OnNewKey(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) { OnAdd(sender, e); e.Handled = true; } }

    async void OnAdd(object? sender, RoutedEventArgs e)
    {
        var name = NewBox.Text?.Trim() ?? "";
        if (name.Length == 0) return;
        await OrganizeActions.AddSectionAsync(_projectId, name);
        NewBox.Text = "";
        Rebuild();
        NewBox.Focus();
    }

    void OnDone(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);
}
