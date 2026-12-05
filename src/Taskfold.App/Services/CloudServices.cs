using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// The clients for the cloud features (sharing, conversations, files, agents access, templates, account removal) over the app's one
/// <see cref="Backend"/>. Screens ask here instead of building clients, so previews and self tests can swap in a backend whose
/// transport is a scripted handler (<see cref="UseFake"/>) and never reach the network.
/// </summary>
public static class CloudServices
{
    static Backend? _fake;
    static HttpMessageHandler? _fakeHandler;
    static Backend? _built;
    static CloudTransport? _transport;
    static CollaborationClient? _collaboration;
    static ConversationClient? _conversation;
    static AutomationClient? _automation;
    static WebhookClient? _webhooks;
    static EmailCaptureClient? _email;
    static TaskFileClient? _files;
    static AccountRemovalClient? _removal;
    static readonly object Gate = new();

    /// <summary>The backend in use: a scripted one in previews, else the app's.</summary>
    public static Backend? Backend => _fake ?? AppHost.Current?.Backend;

    /// <summary>True while a scripted backend is installed (previews and self tests).</summary>
    public static bool IsFake => _fake is not null;

    /// <summary>True when cloud calls can be made: a signed-in account, or a scripted backend.</summary>
    public static bool Available => IsFake || (AppHost.Current?.Mode == AccountMode.Cloud && AppHost.Current.Backend.Session is not null);

    /// <summary>The signed-in account id (lower-case), or "".</summary>
    public static string Account => (Backend?.Session?.User.Id ?? "").ToLowerInvariant();

    /// <summary>Installs a backend whose transport never leaves the process. Pass null to go back to the real one.</summary>
    public static void UseFake(Backend? backend, HttpMessageHandler? handler = null)
    {
        lock (Gate) { _fake = backend; _fakeHandler = handler; Reset(); }
    }

    static void Reset()
    {
        _built = null; _transport = null; _collaboration = null; _conversation = null; _automation = null; _webhooks = null; _email = null; _files = null; _removal = null;
    }

    static Backend Need()
    {
        var backend = Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
        lock (Gate)
        {
            if (!ReferenceEquals(_built, backend)) { Reset(); _built = backend; }
        }
        return backend;
    }

    static T Get<T>(ref T? slot, Func<Backend, T> make) where T : class
    {
        var backend = Need();
        lock (Gate) return slot ??= make(backend);
    }

    public static CollaborationClient Collaboration => Get(ref _collaboration, b => new CollaborationClient(b));
    public static ConversationClient Conversation => Get(ref _conversation, b => new ConversationClient(b));
    public static AutomationClient Automation => Get(ref _automation, b => new AutomationClient(b));
    public static WebhookClient Webhooks => Get(ref _webhooks, b => new WebhookClient(b));
    public static EmailCaptureClient Email => Get(ref _email, b => new EmailCaptureClient(b));
    public static CloudTransport Transport => Get(ref _transport, b => new CloudTransport(b, _fakeHandler));
    public static TaskFileClient Files => Get(ref _files, b => new TaskFileClient(b, Transport));
    public static AccountRemovalClient Removal => Get(ref _removal, b => new AccountRemovalClient(b, Transport));

    /// <summary>The account server origin that management calls are bound to.</summary>
    public static string Origin => ManagementCalls.BackendOrigin(Need());

    /// <summary>A message for a failed call that is safe to show.</summary>
    public static string Say(Exception error) => error switch
    {
        BackendException b when b.Message.Length > 0 => b.Message,
        FeatureFailure f => f.Message,
        OperationCanceledException => "The account changed. Try again.",
        _ => "That did not work. Check your connection and try again.",
    };
}

/// <summary>
/// Who is in each shared project, for assignment, mentions and comment authors. The sync already holds the <c>project_collaborators</c> rows;
/// names come from <c>taskfold_project_members</c>, read at most once every few minutes per shared project and never for a project nobody shares.
/// </summary>
public static class MemberDirectory
{
    static readonly Dictionary<string, (DateTimeOffset At, List<JsonObject> People)> Cache = new();
    static readonly object Gate = new();
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);

    /// <summary>Raised on any thread when names were (re)loaded.</summary>
    public static event Action? Changed;

    /// <summary>Forgets every cached name (sign-out).</summary>
    public static void Clear() { lock (Gate) Cache.Clear(); }

    /// <summary>Puts names in directly (previews and tests).</summary>
    public static void Seed(string projectId, IEnumerable<JsonObject> people)
    {
        lock (Gate) Cache[projectId.ToLowerInvariant()] = (DateTimeOffset.UtcNow, people.Select(p => p.Clone()).ToList());
    }

    static List<JsonObject> Names(string projectId)
    {
        lock (Gate) return Cache.TryGetValue(projectId.ToLowerInvariant(), out var hit) ? hit.People : [];
    }

    /// <summary>Whether the project has anyone besides its owner, or belongs to somebody else.</summary>
    public static bool IsShared(JsonObject project, Snapshot snapshot, string userId)
    {
        var owner = project.StrOr("user_id");
        if (owner.Length > 0 && !string.Equals(owner, userId, StringComparison.OrdinalIgnoreCase)) return true;
        return snapshot.Rows("project_collaborators").Any(c => string.Equals(c.StrOr("project_id"), project.Id(), StringComparison.OrdinalIgnoreCase)
            && c.StrOr("status") == "accepted" && !string.Equals(c.StrOr("user_id"), owner, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The people a task in this project can be assigned to (owner plus accepted collaborators), names filled in where known.</summary>
    public static List<JsonObject> Members(string projectId, AppHost host)
    {
        var project = host.Find("projects", projectId);
        if (project is null) return [];
        var names = Names(projectId);
        var rows = host.Rows("project_collaborators").Where(c => string.Equals(c.StrOr("project_id"), projectId, StringComparison.OrdinalIgnoreCase)).Select(c =>
        {
            var row = c.Clone();
            if (row.StrOr("display_name").Length == 0 && names.FirstOrDefault(n => string.Equals(n.StrOr("user_id"), c.StrOr("user_id"), StringComparison.OrdinalIgnoreCase)) is { } named)
                foreach (var key in new[] { "display_name", "avatar_url" }) if (named.StrOr(key).Length > 0) row[key] = named[key]?.DeepClone();
            return row;
        }).ToList();
        // A person known only from the directory (their membership row is not readable) still counts when accepted.
        foreach (var n in names)
            if (n.StrOr("user_id").Length > 0 && !rows.Any(r => string.Equals(r.StrOr("user_id"), n.StrOr("user_id"), StringComparison.OrdinalIgnoreCase)))
            { var row = n.Clone(); row["status"] = "accepted"; rows.Add(row); }
        var profile = host.Find("profiles", host.UserId) ?? new JsonObject();
        return ProjectCollaboration.Members(project, rows, host.UserId, profile);
    }

    /// <summary>The name of one person in a project, or null.</summary>
    public static string? NameOf(string projectId, string? person, AppHost host)
        => person is null or "" ? null : Members(projectId, host).FirstOrDefault(m => string.Equals(m.Id(), person, StringComparison.OrdinalIgnoreCase))?.StrOr("display_name");

    /// <summary>Members of every shared project, for the quick-entry <c>+person</c> menu.</summary>
    public static Dictionary<string, List<JsonObject>> ForEntry(AppHost host)
    {
        var map = new Dictionary<string, List<JsonObject>>();
        foreach (var p in host.Rows("projects"))
            if (IsShared(p, host.Snapshot, host.UserId)) map[p.Id()] = Members(p.Id(), host);
        return map;
    }

    /// <summary>Loads names for shared projects whose cache is stale. Quiet: failures keep what is cached.</summary>
    public static async Task RefreshAsync(AppHost host, CancellationToken ct = default)
    {
        if (!CloudServices.Available) return;
        var now = DateTimeOffset.UtcNow;
        var due = host.Rows("projects").Where(p => IsShared(p, host.Snapshot, host.UserId)).Select(p => p.Id().ToLowerInvariant())
            .Where(id => { lock (Gate) return !Cache.TryGetValue(id, out var hit) || now - hit.At > Fresh; }).Take(20).ToList();
        var changed = false;
        foreach (var id in due)
        {
            try
            {
                var people = await CloudServices.Collaboration.ListMembersAsync(id, ct);
                lock (Gate) Cache[id] = (now, people); changed = true;
            }
            catch (OperationCanceledException) { throw; }
            catch { lock (Gate) Cache[id] = (now, Names(id)); } // do not retry this project for a while
        }
        if (changed) Changed?.Invoke();
    }
}
