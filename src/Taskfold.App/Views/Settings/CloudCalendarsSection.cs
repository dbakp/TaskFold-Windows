using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// Settings ▸ Calendars: sign in to Google Calendar or Outlook (read-only, in your browser), switch each calendar on or off, and the
/// opt-in "Show time blocks in Calendar". Without a client id in this build the button reads "Not set up in this build".
/// </summary>
public sealed class CloudCalendarsSection : UserControl
{
    readonly StackPanel _root = new() { Spacing = 8 };
    bool _queued, _asking, _confirmingOff;

    public CloudCalendarsSection()
    {
        Content = _root;
        AttachedToVisualTree += (_, _) => { CloudCalendarServices.Changed += OnChanged; CalendarServices.Changed += OnChanged; Build(); };
        DetachedFromVisualTree += (_, _) => { CloudCalendarServices.Changed -= OnChanged; CalendarServices.Changed -= OnChanged; };
        ActualThemeVariantChanged += (_, _) => Build();
    }

    void OnChanged()
    {
        if (_queued) return;
        _queued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { _queued = false; Build(); }, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>The sign-in button text of a provider as the page shows it (the self test reads it).</summary>
    public static string ButtonText(CloudProvider provider)
    {
        if (!CloudCalendarServices.IsConfigured(provider)) return "Not set up in this build";
        var account = CloudCalendarServices.Accounts?.Account(provider);
        if (CloudCalendarServices.Accounts?.SigningIn == provider) return "Cancel";
        return account is null ? "Sign in" : account.NeedsReconnect ? "Sign in again" : "Sign out";
    }

    void Build()
    {
        _root.Children.Clear();
        _root.Children.Add(Ui.Heading("Google and Outlook"));
        _root.Children.Add(Ui.Card(CloudProviders.All.Select(Provider).ToArray()));
        _root.Children.Add(Ui.Note("Taskfold only reads your events. Sign-in happens in your browser, and Taskfold never sees your password. The sign-in token stays on this PC, encrypted for your Windows account."));
        foreach (var p in CloudProviders.All)
        {
            var account = CloudCalendarServices.Accounts?.Account(p);
            if (account is null) continue;
            _root.Children.Add(Ui.Heading(p.Title() + " calendars"));
            _root.Children.Add(CalendarList(p, account));
        }
        _root.Children.Add(Ui.Heading("Time blocks in Calendar"));
        _root.Children.Add(Blocks());
    }

    // ---- Accounts ----

    Control Provider(CloudProvider p)
    {
        var accounts = CloudCalendarServices.Accounts;
        var configured = CloudCalendarServices.IsConfigured(p);
        var account = accounts?.Account(p);
        var signingIn = accounts?.SigningIn == p;
        var icon = p == CloudProvider.Google ? Symbol.Calendar : Symbol.Mail;
        string note; Control trailing;
        if (!configured)
        {
            note = $"{p.Title()} sign-in is not set up in this build. Your .ics subscriptions still work. The README explains how an owner sets it up.";
            trailing = Ui.Action(ButtonText(p), () => { }, "quiet", enabled: false);
        }
        else if (signingIn)
        {
            note = "Waiting for your browser. Finish signing in there.";
            trailing = Ui.Action("Cancel", CloudCalendarServices.CancelSignIn);
        }
        else if (account is null)
        {
            note = CloudCalendarServices.MessageFor(p) ?? $"Read your {p.Accounts()}'s events. Taskfold opens your browser to sign in.";
            trailing = Ui.Action("Sign in", () => { _ = CloudCalendarServices.ConnectAsync(p); OnChanged(); }, "primary");
        }
        else
        {
            var status = CloudCalendarServices.Source?.StatusOf(p) ?? new CalendarSourceStatus();
            note = account.NeedsReconnect ? "Sign in again to refresh this calendar." : account.Label + " · " + status.Text(CalendarServices.Clock());
            if (CloudCalendarServices.MessageFor(p) is { } problem) note = problem;
            trailing = account.NeedsReconnect
                ? Ui.Action("Sign in again", () => { _ = CloudCalendarServices.ConnectAsync(p); OnChanged(); }, "primary")
                : Ui.Action("Sign out", () => CloudCalendarServices.Disconnect(p));
        }
        var row = Ui.Row(p.Title(), note, trailing, icon: icon);
        if (account is not null && (CloudCalendarServices.Source?.StatusOf(p).State == CalendarSourceState.Failed || account.NeedsReconnect)) MarkProblem(row);
        return row;
    }

    static void MarkProblem(Grid row)
    {
        foreach (var t in row.GetVisualDescendantsOf<TextBlock>().Where(t => t.Classes.Contains("note"))) t.Res(TextBlock.ForegroundProperty, "Danger");
    }

    Control CalendarList(CloudProvider p, CloudAccount account)
    {
        var entries = CloudCalendarServices.Source?.CalendarsOf(p) ?? Array.Empty<CloudCalendarEntry>();
        var rows = new List<Control>();
        if (entries.Count == 0) rows.Add(Ui.Row(account.NeedsReconnect ? "Sign in again to see your calendars" : "Reading your calendars…"));
        foreach (var entry in entries)
        {
            var color = entry.Info.Color ?? CalendarSubscriptions.DefaultColor(entry.Info.Id);
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 10, Height = 10, Fill = TimeGridCanvas.EventBrush(color), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = entry.Info.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var left = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, name } };
            var remote = entry.Info.RemoteId;
            var show = Ui.Switch(entry.Selected, v => CloudCalendarServices.SetSelected(p, remote, v)); show.VerticalAlignment = VerticalAlignment.Center;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            grid.Children.Add(left); Grid.SetColumn(show, 1); grid.Children.Add(show);
            rows.Add(Ui.Body(grid));
        }
        rows.Add(Ui.Body(new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Action("Refresh", () => _ = CloudCalendarServices.RefreshAsync(p)) } }));
        return Ui.Card(rows.ToArray());
    }

    // ---- Time blocks ----

    Control Blocks()
    {
        var blocks = CloudCalendarServices.Blocks;
        var connected = CloudCalendarServices.Accounts?.Connected.Where(a => !a.NeedsReconnect).ToList() ?? new List<CloudAccount>();
        var rows = new List<Control>();
        if (blocks is null) return Ui.Card(Ui.Row("Show time blocks in Calendar", "Not available here."));

        var canTurnOn = connected.Count > 0 && blocks.Account.Length > 0;
        var on = blocks.Active || _asking;
        var toggle = Ui.Switch(on, v =>
        {
            if (v) { _asking = true; _confirmingOff = false; _ = EnableAsync(); OnChanged(); }
            else { _confirmingOff = true; OnChanged(); }
        }, canTurnOn || blocks.Active);
        rows.Add(Ui.Row("Show time blocks in Calendar", canTurnOn || blocks.Active
            ? "Off by default. Adds each planned task with a start time and a duration to a calendar for today and the next 13 days."
            : "Sign in to Google Calendar or Outlook above first.", toggle, icon: Symbol.CalendarClock));
        if (_asking && !blocks.Active) rows.Add(Ui.Row("Waiting for your browser", "Allow Taskfold to add and change events in your calendar, then come back here."));

        if (blocks.Active)
        {
            if (connected.Count > 1)
                rows.Add(Ui.Row("Account", null, Ui.Segmented(connected.Select(a => (a.Provider.Title(), a.Provider.Key())).ToList(), blocks.Provider,
                    key => { _ = SwitchProviderAsync(key); }, 90)));
            var items = new List<(string Label, string Value)>();
            items.Add(blocks.Provider == CloudProvider.Google.Key() ? ("Choose a calendar", "") : ("Taskfold (created for you)", ""));
            items.AddRange(blocks.Calendars.Select(c => (c.Title, c.Id)));
            rows.Add(Ui.Row("Calendar", null, Ui.Combo(items, blocks.ChosenCalendarId ?? "", id => { _ = blocks.ChooseCalendarAsync(id.Length == 0 ? null : id); })));
            var state = blocks.Busy ? "Updating your calendar…"
                : blocks.LastSynced is { } t ? $"Last updated {t.ToLocalTime():t} in \u201C{blocks.CalendarName}\u201D."
                : "Waiting for the first update.";
            rows.Add(Ui.Row(state, "Moving or resizing a time block in your calendar moves the task. Deleting it removes the task's time but keeps the task. Checks about every 3 minutes."));
        }
        if (blocks.Status.Length > 0)
        {
            var status = Ui.Row(blocks.Status);
            foreach (var t in status.GetVisualDescendantsOf<TextBlock>()) t.TextWrapping = TextWrapping.Wrap;
            rows.Add(status);
        }
        if (_confirmingOff && blocks.Active)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children =
            {
                Ui.Action("Remove events", () => { _confirmingOff = false; _ = blocks.DisableAsync(true); OnChanged(); }, "danger"),
                Ui.Action("Keep events", () => { _confirmingOff = false; _ = blocks.DisableAsync(false); OnChanged(); }),
                Ui.Action("Cancel", () => { _confirmingOff = false; OnChanged(); }),
            } };
            rows.Add(Ui.Body(new StackPanel { Spacing = 8, Children = { Ui.Note("Remove Taskfold events from your calendar? Time blocks stop updating either way. Removing deletes only the events Taskfold created."), buttons } }));
        }
        rows.Add(Ui.Body(Ui.Note("The event title is the task title; task notes are never copied. Taskfold asks to add and change events only when you switch this on, and it changes only events it created. Use the same Taskfold account on every device.")));
        return Ui.Card(rows.ToArray());
    }

    async System.Threading.Tasks.Task EnableAsync()
    {
        var blocks = CloudCalendarServices.Blocks;
        var connected = CloudCalendarServices.Accounts?.Connected.Where(a => !a.NeedsReconnect).ToList() ?? new List<CloudAccount>();
        if (blocks is null || connected.Count == 0) { _asking = false; return; }
        var provider = connected.FirstOrDefault(a => a.Provider.Key() == blocks.Provider)?.Provider ?? connected[0].Provider;
        try { await blocks.EnableAsync(provider.Key()).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { _asking = false; Avalonia.Threading.Dispatcher.UIThread.Post(OnChanged); }
    }

    async System.Threading.Tasks.Task SwitchProviderAsync(string key)
    {
        var blocks = CloudCalendarServices.Blocks;
        if (blocks is null || key == blocks.Provider) return;
        await blocks.DisableAsync(true).ConfigureAwait(false);
        _asking = true; Avalonia.Threading.Dispatcher.UIThread.Post(OnChanged);
        try { await blocks.EnableAsync(key).ConfigureAwait(false); } catch (OperationCanceledException) { }
        finally { _asking = false; Avalonia.Threading.Dispatcher.UIThread.Post(OnChanged); }
    }
}

static class VisualQuery
{
    /// <summary>The descendants of a type in a control that is not yet attached (walks the logical children).</summary>
    public static IEnumerable<T> GetVisualDescendantsOf<T>(this Control root) where T : Control
    {
        foreach (var child in root.GetLogicalChildren().OfType<Control>())
        {
            if (child is T t) yield return t;
            foreach (var nested in child.GetVisualDescendantsOf<T>()) yield return nested;
        }
    }
}
