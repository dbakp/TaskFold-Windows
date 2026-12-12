using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// Settings ▸ Agents. First the local agent connection (the Mac's design, over a named pipe): the main switch, the connections, the safety
/// choices and the activity log. Then what works through the account: automation keys, webhooks and an email capture address.
/// </summary>
public static class AgentsPane
{
    public static Control Build()
    {
        var page = new List<Control?> { Local() };
        page.Add(Ui.Heading("Through your account"));
        if (!CloudServices.Available)
        {
            page.Add(Quiet("Sign in to a Taskfold account to create automation keys, webhooks and an email address. Local workspaces have no server to connect to."));
            return Ui.TitledPage("Agents", page.ToArray());
        }
        page.Add(Quiet("Automation keys, webhooks and email capture work through your Taskfold account, so they run whether or not this PC is on."));
        page.Add(Ui.Heading("Automation keys"));
        page.Add(Keys());
        page.Add(Ui.Heading("Webhooks"));
        page.Add(Hooks());
        page.Add(Ui.Heading("Email capture"));
        page.Add(Email());
        return Ui.TitledPage("Agents", page.ToArray());
    }

    /// <summary>An info-only sentence: plain text under its heading, not a card that looks like a control.</summary>
    static Control Quiet(string text) { var note = Ui.Note(text); note.Margin = new Avalonia.Thickness(2, 0, 0, 0); return note; }

    // ---- local agents ----

    static Control Local()
    {
        var host = new StackPanel { Spacing = 8 };
        void Render() { host.Children.Clear(); foreach (var c in LocalControls()) host.Children.Add(c); }
        Render();
        host.AttachedToVisualTree += (_, _) => AgentServer.Changed += Render;
        host.DetachedFromVisualTree += (_, _) => AgentServer.Changed -= Render;
        return host;
    }

    static IEnumerable<Control> LocalControls()
    {
        if (AgentServer.Runtime is not { } runtime)
        {
            yield return Quiet("The local agent connection starts together with the app.");
            yield break;
        }
        var settings = runtime.Settings;
        yield return Ui.Card(Ui.Row("Let AI agents use Taskfold on this PC", "Agents connect through a helper inside Taskfold.", Ui.Switch(settings.MainSwitch, v => runtime.UpdateSettings(s => s with { MainSwitch = v })), icon: FluentIcons.Common.Symbol.PlugConnected),
            Ui.Body(Ui.Note("Taskfold sends nothing anywhere. What an agent reads goes to that agent’s own service, such as its maker’s cloud model.")));
        if (!settings.MainSwitch) yield break;

        yield return Ui.Heading("Connections");
        var rows = new List<Control?>();
        if (runtime.Connections.Count == 0) rows.Add(Empty("No agents connected. Connect one to let it read and add tasks."));
        foreach (var connection in runtime.Connections) rows.Add(AgentViews.ConnectionRow(runtime, connection, () => _ = OpenEdit(runtime, connection)));
        rows.Add(Ui.LinkRow("Connect an agent", () => _ = OpenConnect(runtime), icon: FluentIcons.Common.Symbol.Add));
        yield return Ui.Card(rows.ToArray());

        yield return Ui.Heading("Safety");
        var retention = Ui.Combo(AgentLabels.Options(AgentLabels.RetentionChoices, settings.RetentionDays).Select(d => (d + " days", d.ToString())), settings.RetentionDays.ToString(),
            v => runtime.UpdateSettings(s => s with { RetentionDays = int.Parse(v) }), 120);
        yield return Ui.Card(
            Ui.Row("Ask before changes over", null, Ui.Combo(AgentLabels.Options(AgentLabels.Thresholds, settings.BulkThreshold).Select(n => (n + " tasks", n.ToString())), settings.BulkThreshold.ToString(),
                v => runtime.UpdateSettings(s => s with { BulkThreshold = int.Parse(v) }), 120)),
            Ui.Row("Show “added by” for", null, Ui.Combo(AgentLabels.Options(AgentLabels.AttributionChoices, settings.AttributionHours).Select(h => (AgentLabels.Hours(h), h.ToString())), settings.AttributionHours.ToString(),
                v => runtime.UpdateSettings(s => s with { AttributionHours = int.Parse(v) }), 120)),
            Ui.Row("Keep activity log for", null, retention),
            Ui.LinkRow("Open activity log", () => OpenLog(runtime)),
            Ui.Body(Ui.Note(AgentLabels.SafetyText)));
    }

    static string NewCode(AgentRuntime runtime)
    {
        var code = AgentConnection.MakePairingCode();
        while (runtime.Connection(code) is not null) code = AgentConnection.MakePairingCode();
        return code;
    }

    static async Task Copy(Window window, string text)
    {
        if (TopLevel.GetTopLevel(window)?.Clipboard is { } clip) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clip, text);
    }

    static async Task OpenConnect(AgentRuntime runtime)
    {
        var window = Dialogs.Make("Connect an agent", new Border(), 520);
        var helper = PlatformServices.ExecutablePath ?? "Taskfold.exe";
        window.Content = AgentViews.ConnectSheet(runtime, NewCode(runtime), helper, text => _ = Copy(window, text), window.Close);
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
    }

    static async Task OpenEdit(AgentRuntime runtime, AgentConnection connection)
    {
        var window = Dialogs.Make("Edit connection", new Border(), 520);
        window.Content = AgentViews.EditSheet(runtime, connection, window.Close,
            c => Dialogs.ConfirmAsync("Remove ‘" + c.DisplayName + "’?", AgentViews.RemoveMessage, "Remove", danger: true));
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
    }

    static Window? _log;

    static void OpenLog(AgentRuntime runtime)
    {
        if (_log is { } open) { open.Activate(); return; }
        var window = _log = new Window { Title = "Agent activity", Width = 640, Height = 470, MinWidth = 520, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        window.Content = AgentViews.ActivityView(runtime, message => _ = Dialogs.MessageAsync("Undo", message));
        window.Closed += (_, _) => _log = null;
        window.Show();
    }

    // ---- shared pieces ----

    /// <summary>A card whose rows are replaced by <paramref name="load"/> each time it runs.</summary>
    static (Control Card, Action Reload) Live(Func<Task<IReadOnlyList<Control>>> load, Control footer)
    {
        var list = new StackPanel();
        var card = Ui.Card(list, footer);
        async void Reload()
        {
            IReadOnlyList<Control> rows;
            try { rows = await load(); }
            catch (Exception e) { rows = [Ui.Body(Ui.Note(CloudServices.Say(e)))]; }
            Dispatcher.UIThread.Post(() => { list.Children.Clear(); foreach (var r in rows) list.Children.Add(r); });
        }
        list.Children.Add(Ui.Body(Ui.Note("Loading")));
        Reload();
        return (card, Reload);
    }

    static Control Empty(string text) => Ui.Body(Ui.Note(text));

    static string When(DateTimeOffset at) => at.ToLocalTime().ToString("d MMM yyyy");

    static async Task ShowSecret(string title, string lead, string secret, string? extra = null)
    {
        var window = Dialogs.Make(title, new Border(), 480);
        var box = new TextBox { Text = secret, IsReadOnly = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var copied = Ui.Note(""); copied.IsVisible = false;
        var copy = Ui.Action("Copy", async () =>
        {
            if (TopLevel.GetTopLevel(window)?.Clipboard is { } clip) { await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clip, secret); copied.Text = "Copied."; copied.IsVisible = true; }
        });
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text(title, "inspectorTitle"));
        stack.Children.Add(Ui.Text(lead, "secondary"));
        stack.Children.Add(box);
        if (extra is not null) stack.Children.Add(Ui.Note(extra));
        stack.Children.Add(copied);
        stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { copy, Ui.Action("I’ve saved it", () => window.Close(), "primary") } });
        window.Content = stack;
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
    }

    static Control Item(string title, string detail, params Control[] actions)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var a in actions) buttons.Children.Add(a);
        return Ui.Row(title, detail, buttons);
    }

    // ---- automation keys ----

    static Control Keys()
    {
        Action reload = () => { };
        var add = Ui.LinkRow("New key", () => _ = NewKey(() => reload()));
        var (card, r) = Live(async () =>
        {
            var page = await CloudServices.Automation.ListAsync(CloudServices.Account, CloudServices.Origin);
            if (page.Keys.Count == 0) return [Empty("No keys yet. A key lets a script or an agent read or change tasks within the access you choose.")];
            return page.Keys.Select(k => Item(k.Name, k.Prefix + "…  ·  " + string.Join(", ", k.Scopes.Select(AutomationScopes.Title)) + "  ·  expires " + When(k.Expires),
                Ui.Action("Revoke", async () =>
                {
                    if (!await Dialogs.ConfirmAsync("Revoke “" + k.Name + "”?", "Anything using this key stops working at once.", "Revoke", danger: true)) return;
                    try { await CloudServices.Automation.RevokeAsync(k.Id, CloudServices.Account, CloudServices.Origin); }
                    catch (Exception e) { await Dialogs.MessageAsync("Could not revoke the key", CloudServices.Say(e)); }
                    reload();
                }))).ToList();
        }, add);
        reload = r;
        return card;
    }

    static async Task NewKey(Action done)
    {
        var name = new TextBox { PlaceholderText = "Name, for example “Home script”", MaxLength = 80 };
        var scopes = AutomationScopes.All.ToDictionary(s => s, s => new CheckBox { Content = AutomationScopes.Title(s) + " — " + AutomationScopes.Detail(s), IsChecked = s == AutomationScope.Read });
        var days = AutomationKeyDraft.AllowedDays.Select(d => (d + " days", d.ToString())).ToList();
        var chosen = 90;
        var life = Ui.Combo(days.Select(d => (d.Item1, d.Item2)), "90", v => chosen = int.Parse(v), 140);
        var message = Ui.Note(""); message.IsVisible = false; message.Res(TextBlock.ForegroundProperty, "Danger");
        var window = Dialogs.Make("New automation key", new Border(), 480);
        var create = Ui.Action("Create key", () => { }, "primary");
        create.Click += async (_, _) =>
        {
            create.IsEnabled = false; message.IsVisible = false;
            AutomationKeyDraft? draft = null;
            try
            {
                draft = new AutomationKeyDraft(CloudServices.Account, CloudServices.Origin, (name.Text ?? "").Trim(), scopes.Where(s => s.Value.IsChecked == true).Select(s => s.Key), chosen);
                var key = await CloudServices.Automation.RegisterAsync(draft);
                window.Close();
                await ShowSecret("Your new key", "Copy it now. For your safety Taskfold shows this key only once and cannot show it again.", draft.SecretForOneTimeReview, key.Name + " · expires " + When(key.Expires));
                done();
            }
            catch (Exception e)
            {
                if (draft is not null && e is BackendException) { try { await CloudServices.Automation.CancelAsync(draft.Id, draft.Account, draft.Origin); } catch { } }
                message.Text = e is BackendException or FeatureFailure ? CloudServices.Say(e) : "Check the name (up to 80 characters) and pick at least one kind of access.";
                message.IsVisible = true; create.IsEnabled = true;
            }
        };
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 10 };
        stack.Children.Add(Ui.Text("New automation key", "inspectorTitle"));
        stack.Children.Add(name);
        stack.Children.Add(Ui.Text("Access", "sectionHeader"));
        foreach (var c in scopes.Values) stack.Children.Add(c);
        stack.Children.Add(Ui.Row("Expires after", null, life));
        stack.Children.Add(message);
        stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Cancel", () => window.Close()), create } });
        window.Content = stack;
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
    }

    // ---- webhooks ----

    static Control Hooks()
    {
        Action reload = () => { };
        var add = Ui.LinkRow("Add webhook", () => _ = NewHook(() => reload()));
        var (card, r) = Live(async () =>
        {
            var page = await CloudServices.Webhooks.ListAsync(CloudServices.Account, CloudServices.Origin);
            if (page.Connections.Count == 0) return [Empty("No webhooks yet. Taskfold calls your web address when tasks are created, changed, completed, reopened or deleted.")];
            return page.Connections.Select(c => Item(c.Name, c.Origin + "  ·  " + c.State + "  ·  " + string.Join(", ", c.Events.Select(WebhookEvents.Title)),
                Ui.Action("Test", async () =>
                {
                    try
                    {
                        var body = CloudServices.Webhooks.ControlBody("verify", c);
                        await CloudServices.Webhooks.ControlAsync("verify", body, CloudServices.Account, CloudServices.Origin);
                        await Dialogs.MessageAsync("Test sent", "Taskfold asked “" + c.Name + "” to confirm it can receive events.");
                    }
                    catch (Exception e) { await Dialogs.MessageAsync("Test failed", CloudServices.Say(e)); }
                    reload();
                }, enabled: c.Usable(DateTimeOffset.UtcNow)),
                Ui.Action("Delete", async () =>
                {
                    if (!await Dialogs.ConfirmAsync("Delete “" + c.Name + "”?", "Taskfold stops calling this address.", "Delete", danger: true)) return;
                    try { await CloudServices.Webhooks.ControlAsync("revoke", CloudServices.Webhooks.ControlBody("revoke", c), CloudServices.Account, CloudServices.Origin); }
                    catch (Exception e) { await Dialogs.MessageAsync("Could not delete the webhook", CloudServices.Say(e)); }
                    reload();
                }))).ToList();
        }, add);
        reload = r;
        return card;
    }

    static async Task NewHook(Action done)
    {
        var name = new TextBox { PlaceholderText = "Name", MaxLength = 80 };
        var url = new TextBox { PlaceholderText = "https://example.com/taskfold" };
        var inbox = false;
        var scope = Ui.Segmented([("All tasks", "all"), ("Inbox only", "inbox")], "all", v => inbox = v == "inbox");
        var events = Enum.GetValues<WebhookEvent>().ToDictionary(e => e, e => new CheckBox { Content = WebhookEvents.Title(e), IsChecked = e is WebhookEvent.Created or WebhookEvent.Completed });
        var chosen = 90;
        var life = Ui.Combo(WebhookDraft.AllowedDays.Select(d => (d + " days", d.ToString())), "90", v => chosen = int.Parse(v), 140);
        var message = Ui.Note(""); message.IsVisible = false; message.Res(TextBlock.ForegroundProperty, "Danger");
        var window = Dialogs.Make("Add webhook", new Border(), 480);
        var create = Ui.Action("Add webhook", () => { }, "primary");
        create.Click += async (_, _) =>
        {
            create.IsEnabled = false; message.IsVisible = false;
            WebhookDraft? draft = null;
            try
            {
                draft = new WebhookDraft(CloudServices.Account, CloudServices.Origin, (name.Text ?? "").Trim(), (url.Text ?? "").Trim(), inbox ? "inbox" : "all", null, events.Where(x => x.Value.IsChecked == true).Select(x => x.Key), chosen);
                var made = await CloudServices.Webhooks.CreateAsync(draft);
                window.Close();
                await ShowSecret("Webhook signing secret", "Use this secret to check that a call really came from Taskfold. It is shown only once.", draft.Secret, made.Name + " · " + made.Origin);
                done();
            }
            catch (Exception e)
            {
                if (draft is not null && e is BackendException) { try { await CloudServices.Webhooks.CancelAsync(draft.Id, draft.Account, draft.Origin); } catch { } }
                message.Text = e is BackendException or FeatureFailure ? CloudServices.Say(e) : "Check the name, use an https address, and pick at least one event.";
                message.IsVisible = true; create.IsEnabled = true;
            }
        };
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 10 };
        stack.Children.Add(Ui.Text("Add webhook", "inspectorTitle"));
        stack.Children.Add(name); stack.Children.Add(url); stack.Children.Add(scope);
        stack.Children.Add(Ui.Text("Events", "sectionHeader"));
        foreach (var c in events.Values) stack.Children.Add(c);
        stack.Children.Add(Ui.Row("Expires after", null, life));
        stack.Children.Add(message);
        stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Cancel", () => window.Close()), create } });
        window.Content = stack;
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
    }

    // ---- email capture ----

    static Control Email()
    {
        Action reload = () => { };
        string? domain = null;
        var add = Ui.LinkRow("Create address", () => { if (domain is not null) _ = NewAddress(domain, () => reload()); });
        var (card, r) = Live(async () =>
        {
            var list = await CloudServices.Email.ListAsync(CloudServices.Account, CloudServices.Origin);
            domain = list.Domain;
            if (!list.Available) return [Empty("Email capture is not turned on for this account.")];
            var rows = list.Routes.Where(x => x.State != "revoked").ToList();
            if (rows.Count == 0) return [Empty("No address yet. Mail sent to a capture address becomes a task in your inbox. Only addresses you allow can add tasks.")];
            return rows.Select(x => Item(x.Name, x.State + (x.Domain is null ? "" : "  ·  @" + x.Domain),
                Ui.Action("Revoke", async () =>
                {
                    if (!await Dialogs.ConfirmAsync("Revoke “" + x.Name + "”?", "Mail sent to this address stops creating tasks.", "Revoke", danger: true)) return;
                    try { await CloudServices.Email.ApplyAsync(new EmailAddressOperation("revoke", x.Id, x.Revision), CloudServices.Account, CloudServices.Origin); }
                    catch (Exception e) { await Dialogs.MessageAsync("Could not revoke the address", CloudServices.Say(e)); }
                    reload();
                }))).ToList();
        }, add);
        reload = r;
        return card;
    }

    static async Task NewAddress(string domain, Action done)
    {
        var name = new TextBox { PlaceholderText = "Name, for example “Receipts”", MaxLength = 80 };
        var message = Ui.Note(""); message.IsVisible = false; message.Res(TextBlock.ForegroundProperty, "Danger");
        var window = Dialogs.Make("Create capture address", new Border(), 460);
        var create = Ui.Action("Create address", () => { }, "primary");
        create.Click += async (_, _) =>
        {
            create.IsEnabled = false; message.IsVisible = false;
            try
            {
                var draft = new EmailAddressDraft(CloudServices.Account, CloudServices.Origin, domain, (name.Text ?? "").Trim(), null, DateTimeOffset.UtcNow);
                var op = new EmailAddressOperation("create", draft.Id, 0, domain, draft);
                await CloudServices.Email.ApplyAsync(op, CloudServices.Account, CloudServices.Origin);
                window.Close();
                await ShowSecret("Your capture address", "Mail sent to this address becomes a task in your inbox. Taskfold shows the address only once; copy it now.", draft.Address);
                done();
            }
            catch (Exception e)
            {
                message.Text = e is BackendException or FeatureFailure ? CloudServices.Say(e) : "Enter a name of up to 80 characters.";
                message.IsVisible = true; create.IsEnabled = true;
            }
        };
        window.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 10,
            Children = { Ui.Text("Create capture address", "inspectorTitle"), name, message, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Cancel", () => window.Close()), create } } },
        };
        await Dialogs.ShowAsync(window, SettingsWindow.Instance);
    }
}
