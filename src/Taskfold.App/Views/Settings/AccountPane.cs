using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>What the Account tab shows. Normally read from the app host; previews pass invented values.</summary>
public sealed record AccountInfo(AccountMode Mode, string Email, string DisplayName, string AvatarUrl, int Pending, DateTimeOffset? LastSync, bool Syncing, string? Notice)
{
    public static AccountInfo Current()
    {
        var host = AppHost.Current;
        var profile = host.Find("profiles", host.UserId) ?? host.Rows("profiles").FirstOrDefault();
        var state = host.SyncState;
        return new(host.Mode, host.Email ?? "", profile?.StrOr("display_name") ?? "", profile?.StrOr("avatar_url") ?? "", state.PendingCount, state.LastSynced, state.Status == SyncStatus.Syncing,
            state.Status is SyncStatus.Error or SyncStatus.Offline ? state.Message : null);
    }
}

/// <summary>Settings ▸ Account: sign-in state, profile, security, sign out and account deletion. Data, import and backups live on the Data page.</summary>
public static class AccountPane
{
    static AppHost Host => AppHost.Current;

    public static Control Build(AccountInfo info, Action<string> toast)
    {
        var page = new List<Control?>();
        var cloud = info.Mode == AccountMode.Cloud;
        var local = info.Mode != AccountMode.Cloud;

        // ---- Profile ----
        if (local)
        {
            page.Add(Ui.Card(Ui.Row("Not signed in", "Your tasks are saved only on this PC.", new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { Ui.Action("Create account", SignIn), Ui.Action("Sign in to sync", SignIn, "primary") },
            }, icon: Symbol.PersonCircle)));
        }
        else
        {
            var name = new TextBox { Text = info.DisplayName, PlaceholderText = "Display name", MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            var status = Ui.Note(""); status.IsVisible = false;
            async Task Save()
            {
                var row = PreferenceEdits.ProfileRow(Host.Find("profiles", Host.UserId) ?? Host.Rows("profiles").FirstOrDefault(), Host.UserId, displayName: name.Text ?? "");
                var ok = await TaskActions.Current.SaveRowAsync("profiles", row);
                status.Text = ok ? "Profile saved." : "Could not save your profile."; status.IsVisible = true;
            }
            name.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; await Save(); } };
            var avatar = Avatar(info);
            var change = Ui.Action("Change photo…", async () => await ChangePhoto(avatar, status));
            var remove = Ui.Action("Remove photo", async () =>
            {
                var ok = await TaskActions.Current.SaveRowAsync("profiles", PreferenceEdits.ProfileRow(Host.Find("profiles", Host.UserId) ?? Host.Rows("profiles").FirstOrDefault(), Host.UserId, clearAvatar: true));
                status.Text = ok ? "Photo removed." : "Could not remove your photo."; status.IsVisible = true;
            }, "quiet", info.AvatarUrl.Length > 0);
            var email = Ui.Note(info.Email);
            var save = Ui.Action("Save", async () => await Save());
            save.Margin = new Thickness(8, 0, 0, 0);
            var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            nameRow.Children.Add(name); Grid.SetColumn(save, 1); nameRow.Children.Add(save);
            var fields = new StackPanel
            {
                Spacing = 8, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
                Children =
                {
                    nameRow,
                    email,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { change, remove } },
                    status,
                },
            };
            avatar.VerticalAlignment = VerticalAlignment.Top; avatar.Margin = new Thickness(0, 0, 16, 0);
            var profile = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            profile.Children.Add(avatar); Grid.SetColumn(fields, 1); profile.Children.Add(fields);
            page.Add(Ui.Card(Ui.Body(profile)));

            // ---- Security ----
            page.Add(Ui.Heading("Security"));
            page.Add(Ui.Card(
                Ui.LinkRow("Change email", () => _ = ChangeEmail(info.Email), icon: Symbol.Mail),
                Ui.LinkRow("Change password", () => _ = ChangePassword(), icon: Symbol.Key),
                Ui.LinkRow("Send password reset email", async () =>
                {
                    string message;
                    try { await Host.Backend.SendPasswordResetAsync(info.Email); message = "A reset code was sent to " + info.Email + "."; }
                    catch (Exception e) { message = e is BackendException b ? AuthFeedback.Text(b) ?? b.Message : "Could not send the email. Check your connection."; }
                    toast(message);
                }, icon: Symbol.MailArrowForward)));
        }

        // ---- Teams (signed in, not local mode, app switch on; the service gate decides what the dialog shows) ----
        if (cloud && TeamFeatureFlags.Current.TeamsEnabled)
        {
            page.Add(Ui.Heading("Teams"));
            page.Add(Ui.Card(Ui.LinkRow("Your teams…", () =>
            {
                Control? view = null;
                view = Teams.TeamOrganizationView.Build(() => { if (view is not null) Shell.CloseDialog(view); });
                _ = Shell.ShowDialogAsync(view, "Your teams", 700, 720);
            }, icon: Symbol.People)));
        }

        // ---- Session ----
        if (info.Mode != AccountMode.SignedOut)
        {
            page.Add(Ui.Heading(local ? "Workspace" : "Session"));
            page.Add(Ui.Card(Ui.Row(local ? "Close local workspace" : "Sign out",
                local ? "Your tasks stay on this PC. You can open them again from the sign-in screen." : "Saved tasks and pending changes stay on this PC for your next sign-in.",
                Ui.Action(local ? "Close" : "Sign out", () => _ = SignOut(local)), icon: Symbol.SignOut)));
        }

        // ---- Delete ----
        if (cloud)
        {
            var delete = Ui.Action("Delete", () => _ = AccountRemovalView.ShowAsync(info), "danger");
            Avalonia.Automation.AutomationProperties.SetName(delete, "Delete account");
            page.Add(Ui.Heading("Danger zone"));
            page.Add(Ui.Card(Ui.Row("Delete account", "Permanently removes your account and its data from Taskfold\u2019s servers. You confirm in two steps.", delete, icon: Symbol.Delete)));
        }
        return Ui.TitledPage("Account", page.ToArray());
    }

    static void SignIn()
    {
        Host.CloseLocal();
        if (SettingsWindow.Instance is { } window) window.Close();
    }

    static async Task SignOut(bool local)
    {
        var ok = await Dialogs.ConfirmAsync(local ? "Close this workspace?" : "Sign out?",
            local ? "Your tasks stay on this PC. You can open them again from the sign-in screen." : "Saved tasks and pending changes stay on this PC for your next sign-in.",
            local ? "Close" : "Sign out", danger: !local);
        if (!ok) return;
        if (local) Host.CloseLocal(); else await Host.SignOutAsync(keepData: true);
        SettingsWindow.Instance?.Close();
    }

    // ---- Avatar ----

    static Border Avatar(AccountInfo info)
    {
        var initial = (info.DisplayName.Length > 0 ? info.DisplayName : info.Email).Trim().FirstOrDefault();
        var label = new TextBlock { Text = initial == default ? "?" : char.ToUpperInvariant(initial).ToString(), FontSize = 20, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        label.Res(TextBlock.ForegroundProperty, "OnAccent");
        var circle = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(24), Child = label, ClipToBounds = true }.Res(Border.BackgroundProperty, "AccentFill");
        if (info.AvatarUrl.Length > 0) _ = LoadAvatar(circle, info.AvatarUrl);
        return circle;
    }

    static async Task LoadAvatar(Border circle, string url)
    {
        try
        {
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var bytes = await http.GetByteArrayAsync(url);
            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);
            circle.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        }
        catch { /* keep the initial */ }
    }

    static async Task ChangePhoto(Border avatar, TextBlock status)
    {
        if (TopLevel.GetTopLevel(avatar) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a photo", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp"] }],
        });
        if (files.Count == 0) return;
        status.IsVisible = true; status.Text = "Uploading photo";
        try
        {
            byte[] jpeg;
            await using (var stream = await files[0].OpenReadAsync()) jpeg = AvatarImage.Prepare(stream);
            var url = await Host.Backend.UploadAvatarAsync(jpeg);
            var ok = await TaskActions.Current.SaveRowAsync("profiles", PreferenceEdits.ProfileRow(Host.Find("profiles", Host.UserId) ?? Host.Rows("profiles").FirstOrDefault(), Host.UserId, avatarUrl: url));
            status.Text = ok ? "Photo updated." : "Could not save your photo.";
            if (ok) await LoadAvatar(avatar, url);
        }
        catch (Exception e) { status.Text = e is BackendException b ? b.Message : e is InvalidOperationException ? e.Message : "Could not upload your photo. Check your connection."; }
    }

    // ---- Email and password ----

    static async Task ChangeEmail(string current)
    {
        var box = new TextBox { PlaceholderText = "New email address" };
        var message = Ui.Note(""); message.IsVisible = false;
        var window = Dialogs.Make("Change email", new Border(), 420);
        var send = Ui.Action("Send confirmation", () => { }, "primary");
        send.Click += async (_, _) =>
        {
            var email = (box.Text ?? "").Trim();
            if (!email.Contains('@') || email.Equals(current, StringComparison.OrdinalIgnoreCase)) { message.Text = "Enter a different email address."; message.IsVisible = true; return; }
            send.IsEnabled = false;
            try { await Host.Backend.UpdateUserAsync(email: email); message.Text = "We sent a confirmation link to " + email + ". The change applies once you open it."; box.IsEnabled = false; }
            catch (Exception e) { message.Text = e is BackendException b ? AuthFeedback.Text(b) ?? b.Message : "Could not change your email. Check your connection."; send.IsEnabled = true; }
            message.IsVisible = true;
        };
        window.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 12,
            Children =
            {
                Ui.Text("Change email", "inspectorTitle"),
                Ui.Text("Taskfold sends a confirmation link to the new address. The change applies once you open it.", "secondary"),
                box, message,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Close", () => window.Close()), send } },
            },
        };
        await Dialogs.ShowAsync(window);
    }

    static async Task ChangePassword()
    {
        var current = new TextBox { PlaceholderText = "Current password", PasswordChar = '•' };
        var next = new TextBox { PlaceholderText = "New password (" + PasswordRules.Requirement + ")", PasswordChar = '•' };
        var confirm = new TextBox { PlaceholderText = "Confirm new password", PasswordChar = '•' };
        var message = Ui.Note(""); message.IsVisible = false; message.Res(TextBlock.ForegroundProperty, "Danger");
        var window = Dialogs.Make("Change password", new Border(), 420);
        var save = Ui.Action("Change password", () => { }, "primary");
        save.Click += async (_, _) =>
        {
            message.Res(TextBlock.ForegroundProperty, "Danger");
            if (next.Text != confirm.Text) { message.Text = "The passwords do not match."; message.IsVisible = true; return; }
            if (!PasswordRules.IsAcceptable(next.Text)) { message.Text = "Use " + PasswordRules.Requirement + "."; message.IsVisible = true; return; }
            save.IsEnabled = false;
            try
            {
                await Host.Backend.ChangePasswordAsync(current.Text ?? "", next.Text ?? "");
                window.Close();
                return;
            }
            catch (Exception e) { message.Text = e is BackendException b ? AuthFeedback.Text(b) ?? b.Message : "Could not change your password. Check your connection."; save.IsEnabled = true; }
            message.IsVisible = true;
        };
        window.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 10,
            Children = { Ui.Text("Change password", "inspectorTitle"), current, next, confirm, message, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Cancel", () => window.Close()), save } } },
        };
        await Dialogs.ShowAsync(window);
    }
}
