using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The Mac's build-time switches that gate the team surfaces (Info.plist keys), mirrored as one record. The defaults are the
/// shipped Mac values (docs/TEAMS.md). Tests and previews may replace <see cref="Current"/>; nothing else does.
/// </summary>
public sealed record TeamFeatureFlags
{
    /// <summary>TaskfoldTeamsEnabled = true: "Your teams" settings entry, team task editing and moves, team templates and runs.</summary>
    public bool TeamsEnabled { get; init; } = true;
    /// <summary>TaskfoldTaskFilesEnabled is absent (false): new shared-file uploads stay off; reading existing files is always on.</summary>
    public bool TaskFilesEnabled { get; init; }
    /// <summary>TaskfoldAudioDraftsEnabled = true.</summary>
    public bool AudioDraftsEnabled { get; init; } = true;
    /// <summary>TaskfoldAudioPublishingEnabled = true.</summary>
    public bool AudioPublishingEnabled { get; init; } = true;
    /// <summary>TaskfoldTeamAudioPublishingEnabled = false.</summary>
    public bool TeamAudioPublishingEnabled { get; init; }
    /// <summary>TaskfoldAudioRestorationEnabled = false.</summary>
    public bool AudioRestorationEnabled { get; init; }

    static TeamFeatureFlags _global = new();
    static readonly AsyncLocal<TeamFeatureFlags?> Scoped = new();

    /// <summary>The flags in force: a flow-local override (<see cref="Override"/>) when one is active, else the process-wide value.</summary>
    public static TeamFeatureFlags Current { get => Scoped.Value ?? _global; set => _global = value; }

    /// <summary>Replaces the flags for the current async flow only, so parallel tests never see each other's switches. Dispose to restore.</summary>
    public static IDisposable Override(TeamFeatureFlags flags)
    {
        var before = Scoped.Value;
        Scoped.Value = flags;
        return new Restore(before);
    }

    sealed class Restore(TeamFeatureFlags? before) : IDisposable
    {
        public void Dispose() => Scoped.Value = before;
    }
}

/// <summary>
/// Validators shared by every team value (the Mac's <c>TeamProjectValue</c>). A failure is a <see cref="BackendException"/> of kind
/// <see cref="BackendErrorKind.InvalidRequest"/> with the Mac's wording, so callers treat a malformed answer like any other refusal.
/// </summary>
public static class TeamValue
{
    public const string InvalidMessage = "Project access couldn’t be verified. Reload your projects.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);
    public static BackendException Failure(string message) => new(BackendErrorKind.InvalidRequest, message);

    /// <summary>A canonical lower-case UUID that is not all zeros.</summary>
    public static bool IsId(string? value) => CloudText.RealId(value);

    /// <summary>A finite integer revision from 1 to 2^53-1.</summary>
    public static double Revision(JsonNode? value)
        => value is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) && n >= 1 && n <= 9_007_199_254_740_991 && Math.Floor(n) == n ? n : throw Invalid;

    /// <summary>Null for JSON null (or absent as null); a valid id otherwise; anything else is invalid.</summary>
    public static string? OptionalId(JsonNode? value)
    {
        if (value is null) return null;
        return value is JsonValue v && v.TryGetValue<string>(out var s) && IsId(s) ? s : throw Invalid;
    }

    /// <summary>The same, but the key must be present on the row (JSON null allowed).</summary>
    public static string? OptionalId(JsonObject row, string key) => row.ContainsKey(key) ? OptionalId(row[key]) : throw Invalid;
}
