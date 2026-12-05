using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.App.Models;
using Taskfold.App.Views.Mentions;
using Taskfold.App.Views.Organize;
using Taskfold.App.Views.Templates;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>
/// Connects the cloud features to the shell: sharing (the collaboration service follows the account mode), the quiet hint about
/// project invitations, the names of people in shared projects, and the template commands.
/// </summary>
public static class CloudFeature
{
    static readonly HashSet<string> Announced = new(StringComparer.OrdinalIgnoreCase);
    static DateTimeOffset? _lastSync;
    static bool _attached;

    public static void Register()
    {
        TemplateCommands.Register();
        Shell.Sections[SectionKind.Mentions] = () => new MentionsView();
        MentionState.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => Shell.Model?.RefreshSidebar());
        Apply();
        if (_attached || AppHost.Current is not { } host) return;
        _attached = true;
        host.AccountChanged += () => { Apply(); Announced.Clear(); _lastSync = null; MentionState.Reset(); ConversationService.Shared.Clear(); if (host.Mode != AccountMode.Cloud) MemberDirectory.Clear(); };
        host.SyncStateChanged += OnSync;
        host.DataChanged += () => { if (host.Mode == AccountMode.Cloud) _ = MemberDirectory.RefreshAsync(host); };
    }

    /// <summary>Sets the collaboration service for the current account mode.</summary>
    public static void Apply()
    {
        var host = AppHost.Current;
        if (CloudServices.IsFake) return;
        CollaborationServices.Current = host is { Mode: AccountMode.Cloud } ? new CoreCollaboration() : new LocalCollaboration();
    }

    /// <summary>Sharing needs an account: in local mode every call says so.</summary>
    sealed class LocalCollaboration : UnavailableCollaboration
    {
        public override string UnavailableReason => CoreCollaboration.SignedOutReason;
    }

    static void OnSync()
    {
        var host = AppHost.Current;
        if (host is null || host.Mode != AccountMode.Cloud) return;
        var at = host.SyncState.LastSynced;
        if (at is null || at == _lastSync || host.SyncState.Status == SyncStatus.Syncing) return;
        _lastSync = at;
        Hint(host);
        _ = MentionState.RefreshAsync(host);
    }

    /// <summary>Tells the person once per new invitation. Reads the synced rows only: it never calls the network.</summary>
    public static void Hint(AppHost host)
    {
        var pending = ProjectCollaboration.PendingInvitations(host.Rows("project_collaborators"), host.UserId, host.Email ?? "");
        var fresh = pending.Where(p => Announced.Add(p.Id())).ToList();
        if (fresh.Count == 0) return;
        Shell.Toast?.Invoke(InvitationText(pending.Count));
    }

    /// <summary>"You have a project invitation" wording shared by the toast and previews.</summary>
    public static string InvitationText(int count)
        => count == 1 ? "You have a project invitation. Open File ▸ Project Invitations to answer it." : $"You have {count} project invitations. Open File ▸ Project Invitations to answer them.";
}
