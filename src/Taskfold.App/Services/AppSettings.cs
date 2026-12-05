using System;
using System.IO;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// Device-local preferences in settings.json. Key names match the Mac app's defaults keys
/// (appearance, accent, defaultView, playCompletionSound, …) so docs and support notes carry over.
/// </summary>
public sealed class AppSettings
{
    readonly string _path;
    readonly object _gate = new();
    JsonObject _values;

    public event Action<string>? Changed;

    public AppSettings(string path)
    {
        _path = path;
        try { _values = File.Exists(path) ? Rec.ParseObject(File.ReadAllText(path)) : new JsonObject(); }
        catch { _values = new JsonObject(); }
    }

    public string String(string key, string fallback = "") { lock (_gate) return _values.Str(key) ?? fallback; }
    public bool Bool(string key, bool fallback = false) { lock (_gate) return _values.Bool(key, fallback); }
    public int Int(string key, int fallback = 0) { lock (_gate) return _values.Int(key, fallback); }
    public double Double(string key, double fallback = 0) { lock (_gate) return _values.Double(key) ?? fallback; }
    public JsonNode? Node(string key) { lock (_gate) return _values.TryGetPropertyValue(key, out var v) ? v?.DeepClone() : null; }
    public bool Has(string key) { lock (_gate) return _values.ContainsKey(key); }

    public void Set(string key, JsonNode? value)
    {
        lock (_gate)
        {
            if (_values.TryGetPropertyValue(key, out var old) && JsonNode.DeepEquals(old, value)) return;
            _values[key] = value?.DeepClone();
            Save();
        }
        Changed?.Invoke(key);
    }

    public void Set(string key, string value) => Set(key, JsonValue.Create(value));
    public void Set(string key, bool value) => Set(key, JsonValue.Create(value));
    public void Set(string key, int value) => Set(key, JsonValue.Create(value));
    public void Set(string key, double value) => Set(key, JsonValue.Create(value));

    public void Remove(string key)
    {
        lock (_gate) { if (!_values.Remove(key)) return; Save(); }
        Changed?.Invoke(key);
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, _values.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, true);
        }
        catch { /* preferences are best effort; the next change tries again */ }
    }

    // Well-known keys.
    public const string Appearance = "appearance", Accent = "accent", DefaultView = "defaultView", Density = "taskDensity",
        ShowDayRing = "showDayRing", SavedAccents = "savedAccents", PlayCompletionSound = "playCompletionSound",
        ShowInTray = "showInTray", ShowTrayTitle = "showTrayTitle", QuickAddShortcut = "quickAddShortcut",
        LocalMode = "localMode", OnboardingSeen = "onboardingSeen", RecentSearches = "recentSearches",
        CalendarMode = "calendarMode", Section = "section", RemindersEnabled = "remindersEnabled", OpenAtLogin = "openAtLogin";
}
