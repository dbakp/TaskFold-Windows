#if WINDOWS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Taskfold.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Taskfold.App.Platform;

/// <summary>
/// Windows toast notifications for an UNPACKAGED app through <c>Windows.UI.Notifications</c> (available because the
/// app multi-targets <c>net10.0-windows10.0.19041.0</c>). Requires the AUMID to be registered first
/// (<see cref="PlatformServices.InitializeIdentity"/>). Scheduled toasts are owned by Windows, so they fire even when only the
/// tray process (or nothing) is running.
/// </summary>
internal sealed class WinRtToastNotifier : INotifier
{
    private readonly ToastNotifier notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelIdRegistration.Aumid);
    private readonly Dictionary<string, ToastNotification> live = new(); // keeps toasts (and their Activated handlers) alive
    private readonly object gate = new();
    private readonly Action<Action> dispatcher;

    public WinRtToastNotifier(Action<Action>? dispatcher) => this.dispatcher = dispatcher ?? (a => a());

    public event Action<NotificationAction>? Activated;

    public void Show(ToastRequest request)
    {
        try
        {
            var toast = new ToastNotification(Load(ToastXml.Build(request, scheduled: false))) { Tag = request.Tag, Group = request.Group };
            toast.Activated += OnActivated;
            lock (gate) live[request.Tag] = toast;
            notifier.Show(toast);
        }
        catch (Exception ex) { Debug.WriteLine("Toast Show failed: " + ex.Message); }
    }

    public void Schedule(ToastRequest request, DateTimeOffset at)
    {
        try
        {
            // Windows rejects delivery times in the past and is unreliable within a few seconds: show right away instead.
            if (at <= DateTimeOffset.Now.AddSeconds(5)) { Show(request); return; }
            RemoveScheduled(s => s.Tag == request.Tag);
            var scheduled = new ScheduledToastNotification(Load(ToastXml.Build(request, scheduled: true)), at)
            {
                Tag = request.Tag,
                Group = request.Group,
            };
            notifier.AddToSchedule(scheduled);
        }
        catch (Exception ex) { Debug.WriteLine("Toast Schedule failed: " + ex.Message); }
    }

    public void Cancel(string tag)
    {
        try
        {
            RemoveScheduled(s => s.Tag == tag);
            RemoveDelivered(t => t.Tag == tag);
            lock (gate) live.Remove(tag);
        }
        catch (Exception ex) { Debug.WriteLine("Toast Cancel failed: " + ex.Message); }
    }

    public void CancelTask(string taskId)
    {
        try
        {
            var group = ToastTags.Group(taskId);
            RemoveScheduled(s => s.Group == group);
            RemoveDelivered(t => t.Group == group);
            lock (gate) foreach (var tag in live.Where(p => p.Value.Group == group).Select(p => p.Key).ToList()) live.Remove(tag);
        }
        catch (Exception ex) { Debug.WriteLine("Toast CancelTask failed: " + ex.Message); }
    }

    public void CancelAll()
    {
        try
        {
            RemoveScheduled(_ => true);
            ToastNotificationManager.History.Clear(AppUserModelIdRegistration.Aumid);
            lock (gate) live.Clear();
        }
        catch (Exception ex) { Debug.WriteLine("Toast CancelAll failed: " + ex.Message); }
    }

    private void RemoveScheduled(Func<ScheduledToastNotification, bool> match)
    {
        foreach (var s in notifier.GetScheduledToastNotifications().Where(match).ToList()) notifier.RemoveFromSchedule(s);
    }

    private static void RemoveDelivered(Func<ToastNotification, bool> match)
    {
        var history = ToastNotificationManager.History;
        foreach (var t in history.GetHistory(AppUserModelIdRegistration.Aumid).Where(match).ToList())
            history.Remove(t.Tag, t.Group, AppUserModelIdRegistration.Aumid);
    }

    private static XmlDocument Load(string xml)
    {
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    // UNVERIFIED-ON-WINDOWS: Activated fires in-process for unpackaged apps while the process that showed the toast is alive.
    // Toasts clicked after the process exited are routed through the protocol link in scheduled toasts instead.
    private void OnActivated(ToastNotification sender, object args)
    {
        var text = (args as ToastActivatedEventArgs)?.Arguments;
        if (NotificationAction.Parse(text) is { } action) dispatcher(() => Activated?.Invoke(action));
    }
}
#endif
