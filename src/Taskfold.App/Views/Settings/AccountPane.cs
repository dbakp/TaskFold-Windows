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

/// <summary>Settings ▸ Account: sign-in state, profile, security, import, data and sync, backups, sign out.</summary>
public static class AccountPane
{
    static AppHost Host => AppHost.Current;

    public static Control Build(AccountInfo info, Action<string> toast)
    {
        var page = new List<Control?>();
        var cloud = info.Mode == AccountMode.Cloud;
        var local = info.Mode != AccountMode.Cloud;

        // ---- Identity ----
        var identity = new List<Control?>();
        if (local)
        {
            identity.Add(Ui.Row("Not signed in", "Tasks are saved only on this PC.", new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { Ui.Action("Create Account…", SignIn), Ui.Action("Sign in to sync", SignIn, "primary") },
            }));
        }
        else
        {
            identity.Add(Ui.Row("Signed in as", null, Ui.Text(info.Email, "secondary", wrap: false)));
            var name = new TextBox { Text = info.DisplayName, PlaceholderText = "Display name", MinWidth = 220 };
            var status = Ui.Note(""); status.IsVisible = false;
            async Task Save()
            {
                var row = PreferenceEdits.ProfileRow(Host.Find("profiles", Host.UserId) ?? Host.Rows("profiles").FirstOrDefault(), Host.UserId, displayName: name.Text ?? "");
                var ok = await TaskActions.Current.SaveRowAsync("profiles", row);
                status.Text = ok ? "Profile saved." : "Could not save your profile."; status.IsVisible = true;
            }
            name.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; await Save(); } };
            var avatar = Avatar(info);
            var photoStatus = Ui.Note(""); photoStatus.IsVisible = false;
            var change = Ui.Action("Change Photo…", async () => await ChangePhoto(avatar, photoStatus));
            var remove = Ui.Action("Remove Photo", async () =>
            {
                var ok = await TaskActions.Current.SaveRowAsync("profiles", PreferenceEdits.ProfileRow(Host.Find("profiles", Host.UserId) ?? Host.Rows("profiles").FirstOrDefault(), Host.UserId, clearAvatar: true));
                photoStatus.Text = ok ? "Photo removed." : "Could not remove your photo."; photoStatus.IsVisible = true;
            }, "quiet", info.AvatarUrl.Length > 0);
            identity.Add(Ui.Body(new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { avatar, change, remove } }, photoStatus,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { name, Ui.Action("Save Profile", async () => await Save()) } }, status,
                },
            }));
        }
        page.Add(Ui.Card(identity.ToArray()));

        // ---- Security ----
        if (cloud)
        {
            var reset = Ui.Note(""); reset.IsVisible = false;
            page.Add(Ui.Heading("Security"));
            page.Add(Ui.Card(
                Ui.ActionRow("Change Email…", () => _ = ChangeEmail(info.Email)),
                Ui.ActionRow("Change Password…", () => _ = ChangePassword()),
                Ui.ActionRow("Send Password Reset Email", async () =>
                {
                    try { await Host.Backend.SendPasswordResetAsync(info.Email); reset.Text = "A reset code was sent to " + info.Email + "."; }
                    catch (Exception e) { reset.Text = e is BackendException b ? AuthFeedback.Text(b) ?? b.Message : "Could not send the email. Check your connection."; }
                    reset.IsVisible = true;
                }),
                Ui.Body(new StackPanel { Spacing = 4, Children = { reset,
                    Ui.Action("Delete Account…", () => { }, "ghost", enabled: false),
                    Ui.Note("Deleting an account is not available in the Windows app yet. It removes everything from Taskfold’s servers and cannot be undone, so it needs a confirmation flow that has not landed here. Use Taskfold on your Mac or iPhone, or contact support, to delete your account.") } })));
        }

        // ---- Import ----
        page.Add(Ui.Heading("Import"));
        page.Add(Ui.Card(Ui.ActionRow("Import…", () => Shell.Run("file.import"), Symbol.ArrowImport)));

        // ---- Data ----
        page.Add(Ui.Heading("Data"));
        var data = new List<Control?>
        {
            Ui.Row("Storage", null, Ui.Text(info.Mode == AccountMode.SignedOut ? "No workspace open" : local ? "This PC" : "Synced account and this PC", "secondary", wrap: false)),
        };
        if (cloud)
        {
            data.Add(Ui.Row("Pending changes", null, Ui.Text(info.Pending.ToString(), "secondary meta", wrap: false)));
            if (info.LastSync is { } at) data.Add(Ui.Row("Last sync", null, Ui.Text(at.ToLocalTime().ToString("g"), "secondary meta", wrap: false)));
            data.Add(Ui.ActionRow(info.Syncing ? "Syncing…" : "Sync Now", () => Host.SyncNow(), Symbol.ArrowSync, enabled: !info.Syncing));
            if (info.Notice is { Length: > 0 } notice) data.Add(Ui.Body(Ui.Note(notice)));
        }
        page.Add(Ui.Card(data.ToArray()));

        // ---- Backups ----
        if (info.Mode != AccountMode.SignedOut)
        {
            var settings = Host.Settings;
            page.Add(Ui.Heading("Backups & restore"));
            page.Add(Ui.Card(
                Ui.ActionRow("Back up now", () => Shell.Run("file.backup"), Symbol.SaveArrowRight),
                Ui.ActionRow("Export workspace…", () => Shell.Run("file.export"), Symbol.ArrowExport),
                Ui.ActionRow("Restore from file…", () => Shell.Run("file.restore"), Symbol.ArrowReset),
                Ui.Row("Daily recovery copies", null, Ui.Switch(settings.Bool("dailyBackups.enabled", false), v => settings.Set("dailyBackups.enabled", v)))));
            page.Add(Ui.Note("Keeps up to 20 encrypted recovery copies on this PC. Export a portable JSON backup for another device. Exported files contain your workspace data; keep them somewhere private."));
            page.Add(Ui.Card(Ui.ActionRow(local ? "Close Local Workspace…" : "Sign Out…", () => _ = SignOut(local), Symbol.SignOut, danger: !local)));
        }
        return Ui.Page(page.ToArray());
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
            local ? "Close" : "Sign Out", danger: !local);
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
        status.IsVisible = true; status.Text = "Uploading…";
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
        var window = Dialogs.Make("Change Email", new Border(), 420);
        var send = Ui.Action("Send Confirmation", () => { }, "primary");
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
                Ui.Text("Change Email", "inspectorTitle"),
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
        var window = Dialogs.Make("Change Password", new Border(), 420);
        var save = Ui.Action("Change Password", () => { }, "primary");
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
            Children = { Ui.Text("Change Password", "inspectorTitle"), current, next, confirm, message, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Cancel", () => window.Close()), save } } },
        };
        await Dialogs.ShowAsync(window);
    }
}
