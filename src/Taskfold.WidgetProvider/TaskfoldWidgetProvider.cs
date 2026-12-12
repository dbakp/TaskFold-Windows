using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Windows.Widgets.Providers;
using Taskfold.Core;
using CoreSize = Taskfold.Core.WidgetSize;

namespace Taskfold.WidgetProvider;

/// <summary>
/// The widgets host's view of Taskfold. It knows nothing about tasks: the app publishes every card to a file
/// (<see cref="WidgetPublisher"/> in Taskfold.App writes <c>Widgets\snapshot.json</c>) and this class answers the board with the card
/// of that widget at that size, as an Adaptive Card template plus data (<see cref="WidgetTemplates"/>). Widgets that show one chosen
/// thing (My list, Pinned note, Project pulse) keep the choice as the widget's custom state, so it survives restarts.
/// </summary>
[System.Runtime.InteropServices.ComVisible(true)]
[System.Runtime.InteropServices.Guid(ClassIdText)]
public sealed class TaskfoldWidgetProvider : IWidgetProvider, IWidgetProvider2
{
    public const string ClassIdText = "5A1E9C7B-4D3F-4B8E-9A62-7C1F0D2E8B35";
    public static Guid ClassId { get; } = new(ClassIdText);
    /// <summary>Set when no Taskfold widget remains on the board.</summary>
    public static ManualResetEventSlim NoWidgetsLeft { get; } = new(false);

    sealed record Instance(string Id, string DefinitionId, CoreSize Size, string? Choice, bool Active);

    static readonly ConcurrentDictionary<string, Instance> Widgets = new();
    static readonly Lazy<FileSystemWatcher?> Watcher = new(StartWatching);
    static readonly System.Threading.Timer Clock = new(_ => RefreshActive(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    static readonly object RefreshLock = new();

    static string SnapshotPath => Path.Combine(AppPaths.Current.Root, WidgetCatalog.SnapshotFolder, WidgetCatalog.SnapshotFile);

    public TaskfoldWidgetProvider()
    {
        // After a restart of this process the board still has widgets: take them over.
        try
        {
            foreach (var info in WidgetManager.GetDefault().GetWidgetInfos())
                Widgets.TryAdd(info.WidgetContext.Id, Make(info.WidgetContext, ChoiceOf(info.CustomState)));
            if (Widgets.IsEmpty) NoWidgetsLeft.Set();
            _ = Watcher.Value;
            RefreshActive();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Taskfold widgets: could not recover widgets: " + ex.Message); }
    }

    // ---- IWidgetProvider ----

    public void CreateWidget(WidgetContext context)
    {
        NoWidgetsLeft.Reset();
        Widgets[context.Id] = Make(context, null);
        Update(context.Id);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        Widgets.TryRemove(widgetId, out _);
        if (Widgets.IsEmpty) NoWidgetsLeft.Set();
    }

    public void OnActionInvoked(WidgetActionInvokedArgs args)
    {
        var id = args.WidgetContext.Id;
        if (args.Verb == "choose" && ChoiceFromData(args.Data) is { } choice && Widgets.TryGetValue(id, out var current))
        {
            Widgets[id] = current with { Choice = choice };
            Update(id);
        }
    }

    public void OnWidgetContextChanged(WidgetContextChangedArgs args)
    {
        var context = args.WidgetContext;
        if (Widgets.TryGetValue(context.Id, out var current)) Widgets[context.Id] = current with { Size = Map(context.Size), Active = context.IsActive };
        else Widgets[context.Id] = Make(context, null);
        Update(context.Id);
    }

    public void Activate(WidgetContext context)
    {
        if (Widgets.TryGetValue(context.Id, out var current)) Widgets[context.Id] = current with { Active = true, Size = Map(context.Size) };
        else Widgets[context.Id] = Make(context, null) with { Active = true };
        Update(context.Id);
    }

    public void Deactivate(string widgetId)
    {
        if (Widgets.TryGetValue(widgetId, out var current)) Widgets[widgetId] = current with { Active = false };
    }

    // ---- IWidgetProvider2: "Customize widget" in the board's menu shows the choices again ----

    public void OnCustomizationRequested(WidgetCustomizationRequestedArgs args)
    {
        var id = args.WidgetContext.Id;
        if (Widgets.TryGetValue(id, out var current)) Widgets[id] = current with { Choice = null };
        Update(id);
    }

    // ---- Rendering ----

    static Instance Make(WidgetContext context, string? choice) => new(context.Id, context.DefinitionId, Map(context.Size), choice, context.IsActive);

    static CoreSize Map(Microsoft.Windows.Widgets.WidgetSize size) => size switch { Microsoft.Windows.Widgets.WidgetSize.Small => CoreSize.Small, Microsoft.Windows.Widgets.WidgetSize.Medium => CoreSize.Medium, _ => CoreSize.Large };

    static string? ChoiceFromData(string? data)
    {
        try { return JsonNode.Parse(data ?? "")?["choice"]?.GetValue<string>(); } catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    static string? ChoiceOf(string? customState)
    {
        try { return JsonNode.Parse(customState ?? "")?["choice"]?.GetValue<string>(); } catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    static WidgetSnapshot ReadSnapshot()
    {
        try { return WidgetSnapshot.FromJson(File.ReadAllText(SnapshotPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return WidgetSnapshot.Empty; }
    }

    static void Update(string widgetId)
    {
        if (!Widgets.TryGetValue(widgetId, out var widget)) return;
        try
        {
            var card = ReadSnapshot().CardFor(widget.DefinitionId, widget.Choice, DateTimeOffset.Now);
            var options = new WidgetUpdateRequestOptions(widgetId)
            {
                Template = WidgetTemplates.Template,
                Data = WidgetTemplates.Data(card, widget.Size).ToJsonString(),
                CustomState = new JsonObject { ["choice"] = widget.Choice }.ToJsonString(),
            };
            WidgetManager.GetDefault().UpdateWidget(options);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Taskfold widgets: update failed: " + ex.Message); }
    }

    /// <summary>Redraws every widget the person can currently see.</summary>
    static void RefreshActive()
    {
        lock (RefreshLock)
            foreach (var widget in Widgets.Values.Where(w => w.Active)) Update(widget.Id);
    }

    static FileSystemWatcher? StartWatching()
    {
        try
        {
            var folder = Path.GetDirectoryName(SnapshotPath)!;
            Directory.CreateDirectory(folder);
            var watcher = new FileSystemWatcher(folder, WidgetCatalog.SnapshotFile) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime };
            var pending = 0;
            void Changed(object? sender, FileSystemEventArgs e)
            {
                if (Interlocked.Exchange(ref pending, 1) == 1) return;
                _ = Task.Delay(500).ContinueWith(_ => { Interlocked.Exchange(ref pending, 0); RefreshActive(); });
            }
            watcher.Changed += Changed; watcher.Created += Changed; watcher.Renamed += Changed;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
