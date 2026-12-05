using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Organize;

/// <summary>Invitations to other people's projects: accept or decline.</summary>
public partial class InvitationsView : UserControl
{
    readonly ICollaboration _service;

    public InvitationsView() : this(new UnavailableCollaboration()) { }

    public InvitationsView(ICollaboration service)
    {
        InitializeComponent();
        _service = service;
        if (!service.Available) { Banner.IsVisible = true; Banner.Text = service.UnavailableReason; }
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    public async Task LoadAsync()
    {
        IReadOnlyList<ProjectInvitation> invitations = [];
        try { invitations = await _service.InvitationsAsync(); }
        catch (Exception e) { Say(e.Message); }
        Rows.Children.Clear();
        foreach (var invitation in invitations)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 8) };
            grid.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children =
            {
                new TextBlock { Text = invitation.ProjectName, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = invitation.InvitedBy.Length > 0 ? "Invited by " + invitation.InvitedBy : "Invitation", Classes = { "note" } },
            } });
            var accept = new Button { Content = "Accept", Classes = { "primary" }, IsEnabled = _service.Available };
            var decline = new Button { Content = "Decline", Classes = { "quiet" }, IsEnabled = _service.Available };
            accept.Click += async (_, _) => await RespondAsync(invitation, true);
            decline.Click += async (_, _) => await RespondAsync(invitation, false);
            Grid.SetColumn(accept, 1); Grid.SetColumn(decline, 2);
            grid.Children.Add(accept); grid.Children.Add(decline);
            Rows.Children.Add(new Border { BorderBrush = OrganizeUi.Brush("Separator"), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid });
        }
        Empty.IsVisible = invitations.Count == 0;
    }

    void Say(string text)
    {
        MessageText.Text = text; MessageText.IsVisible = true;
        MessageText.Foreground = OrganizeUi.Brush("Crimson");
    }

    async Task RespondAsync(ProjectInvitation invitation, bool accept)
    {
        var result = await _service.RespondAsync(invitation.Id, accept);
        if (result.Ok) { MessageText.IsVisible = false; await LoadAsync(); }
        else Say(result.Message ?? "That did not work.");
    }

    void OnDone(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);
}
