using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// The two-step account deletion flow. Step one explains what is removed and asks for a typed confirmation, then asks the server to
/// <em>prepare</em> (nothing is deleted). Step two has one explicit destructive button; only it calls <c>PerformAsync</c>. After the
/// server confirms, the app signs out and erases this account's data on this PC.
/// </summary>
public sealed class AccountRemovalFlow(string name, string email, Func<Task> prepare, Func<Task> perform, Func<Task> afterDeleted)
{
    public const string Word = "DELETE";
    public enum Stage { Explain, Ready, Working, Done }

    public string DisplayName => name.Length > 0 ? name : email;
    public string Email => email;
    public Stage Current { get; private set; } = Stage.Explain;
    public string? Message { get; private set; }
    public event Action? Changed;

    /// <summary>True when the typed word and the acknowledgement allow step one to continue.</summary>
    public static bool CanContinue(bool understood, string? typed) => understood && string.Equals((typed ?? "").Trim(), Word, StringComparison.Ordinal);

    /// <summary>Step one: asks the server to prepare. Never deletes.</summary>
    public async Task ContinueAsync()
    {
        if (Current != Stage.Explain) return;
        Set(Stage.Working, null);
        try { await prepare(); Set(Stage.Ready, null); }
        catch (Exception e) { Set(Stage.Explain, CloudServices.Say(e)); }
    }

    /// <summary>Step two, from the final button only: deletes the account, then clears this PC.</summary>
    public async Task DeleteAsync()
    {
        if (Current != Stage.Ready) return;
        Set(Stage.Working, null);
        try { await perform(); }
        catch (Exception e) { Set(Stage.Ready, CloudServices.Say(e)); return; }
        try { await afterDeleted(); } catch { /* the account is gone; local cleanup is best effort */ }
        Set(Stage.Done, null);
    }

    void Set(Stage stage, string? message) { Current = stage; Message = message; Changed?.Invoke(); }

    /// <summary>The flow wired to the real clients.</summary>
    public static AccountRemovalFlow ForCurrent(AccountInfo info)
    {
        AccountRemovalCommand? command = null;
        return new(info.DisplayName, info.Email,
            async () => { command = await CloudServices.Removal.CommandAsync(); var proof = await CloudServices.Removal.PrepareAsync(command); command = command.Prepared(proof); },
            async () =>
            {
                try { await CloudServices.Removal.PerformAsync(command ?? throw new FeatureFailure("Prepare account removal securely before continuing.")); }
                catch (AccountRemovalAuthorizationRequired) { command = null; throw; }
            },
            async () =>
            {
                var host = AppHost.Current;
                await host.SignOutAsync(keepData: false);
                ConversationService.Shared.Clear(); MentionState.Reset();
            });
    }
}

public static class AccountRemovalView
{
    const string Lead = "This permanently removes your Taskfold account, profile, owned projects and tasks, and uploaded files. Other people’s tasks stay; comments on surviving shared tasks may remain anonymously.";
    const string Local = "Saved account data and recovery backups on this PC are erased after server confirmation. Exported files and copies on other devices are not erased. Export your workspace first if you want a copy.";

    public static Control Build(AccountRemovalFlow flow, Action close)
    {
        var host = new ContentControl();
        void Render() => host.Content = Page(flow, close);
        flow.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(Render);
        Render();
        return host;
    }

    static Control Page(AccountRemovalFlow flow, Action close)
    {
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        var title = Ui.Text("Delete Account", "inspectorTitle"); stack.Children.Add(title);
        stack.Children.Add(Ui.Text(flow.DisplayName + (flow.DisplayName != flow.Email ? " (" + flow.Email + ")" : ""), "secondary"));
        var working = flow.Current == AccountRemovalFlow.Stage.Working;
        switch (flow.Current)
        {
            case AccountRemovalFlow.Stage.Explain or AccountRemovalFlow.Stage.Working when flow.Current != AccountRemovalFlow.Stage.Done:
                stack.Children.Add(Ui.Text("Step 1 of 2", "note"));
                stack.Children.Add(Ui.Text(Lead, "secondary"));
                stack.Children.Add(Ui.Text(Local, "secondary"));
                var understood = new CheckBox { Content = "I understand this is permanent", IsEnabled = !working };
                var typed = new TextBox { PlaceholderText = "Type " + AccountRemovalFlow.Word + " to confirm", IsEnabled = !working };
                var next = Ui.Action("Continue", () => _ = flow.ContinueAsync(), "primary", false);
                void Check() => next.IsEnabled = !working && AccountRemovalFlow.CanContinue(understood.IsChecked == true, typed.Text);
                understood.IsCheckedChanged += (_, _) => Check(); typed.TextChanged += (_, _) => Check();
                stack.Children.Add(understood); stack.Children.Add(typed);
                AddMessage(stack, flow, working ? "Asking the server to prepare…" : null);
                stack.Children.Add(Buttons(Ui.Action("Cancel", close, enabled: !working), next));
                break;
            case AccountRemovalFlow.Stage.Ready:
                stack.Children.Add(Ui.Text("Step 2 of 2", "note"));
                stack.Children.Add(Ui.Text("The server is ready. Nothing has been deleted yet. Choose “Delete Account Permanently” to remove your account for good. This cannot be undone.", "secondary"));
                AddMessage(stack, flow, null);
                var go = Ui.Action("Delete Account Permanently", () => _ = flow.DeleteAsync(), "quiet");
                go.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Danger");
                stack.Children.Add(Buttons(Ui.Action("Cancel", close, "primary"), go));
                break;
            default:
                stack.Children.Add(Ui.Text("Your account was deleted and this PC was cleared.", "secondary"));
                stack.Children.Add(Buttons(Ui.Action("Close", close, "primary")));
                break;
        }
        return stack;
    }

    static void AddMessage(StackPanel stack, AccountRemovalFlow flow, string? progress)
    {
        var text = flow.Message ?? progress;
        if (string.IsNullOrEmpty(text)) return;
        var note = Ui.Note(text);
        if (flow.Message is not null) note.Res(TextBlock.ForegroundProperty, "Danger");
        stack.Children.Add(note);
    }

    static StackPanel Buttons(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    /// <summary>Opens the flow in a dialog over the settings window.</summary>
    public static async Task ShowAsync(AccountInfo info)
    {
        var window = Dialogs.Make("Delete Account", new Border(), 460);
        window.Content = Build(AccountRemovalFlow.ForCurrent(info), () => window.Close());
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
        if (AppHost.Current.Mode != AccountMode.Cloud) SettingsWindow.Instance?.Close();
    }
}
