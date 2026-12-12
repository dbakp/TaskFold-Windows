using System;
using System.Collections.Generic;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// Binds the review sheets to the live sync engine (the Mac's sheet is driven by <c>Store.teamCompletionReview</c>): sets
/// <see cref="TeamCompletionReviewServices.Bound"/> to a host over the engine, and opens the completion review or the batch conflict review once when a sync
/// run holds one. "Later" never loses anything: the saved work stays queued and "Review saved team changes…" (File menu and palette) opens the sheet again.
/// </summary>
public sealed class TeamReviewBinding : IDisposable
{
    readonly SyncEngine _engine;
    readonly Action<ITeamCompletionReviewHost> _openReview;
    readonly Action<ITeamBatchConflictHost> _openConflict;
    readonly HashSet<string> _shown = [];
    public EngineTeamCompletionReviewHost Review { get; }
    public EngineTeamBatchConflictHost Conflict { get; }

    public static TeamReviewBinding? Current { get; private set; }

    /// <summary>Binds the engine. <paramref name="openReview"/> and <paramref name="openConflict"/> default to the dialogs; tests pass recorders.</summary>
    public static TeamReviewBinding Attach(SyncEngine engine, Func<TeamCompletionDraftVault?>? singleShelf = null, Func<ITeamCompletionDraftService?>? draftService = null, Func<TeamBatchRecoveryVault?>? groupShelf = null,
        Action<ITeamCompletionReviewHost>? openReview = null, Action<ITeamBatchConflictHost>? openConflict = null)
    {
        Current?.Dispose();
        var binding = new TeamReviewBinding(engine,
            singleShelf ?? (() => SavedTeamDraftServices.Current.Vault),
            draftService ?? (() => SavedTeamDraftServices.ServiceOverride ?? (CloudServices.Backend is { } b ? new TeamCompletionDraftClient(b) : null)),
            groupShelf ?? DefaultGroupShelf,
            openReview ?? TeamCompletionReviewView.Open, openConflict ?? TeamBatchConflictReviewView.Open);
        Current = binding;
        TeamCompletionReviewServices.Bound = binding.Review;
        return binding;
    }

    static TeamBatchRecoveryVault? DefaultGroupShelf()
    {
        var backend = CloudServices.Backend;
        if (backend?.Session?.User.Id is not { } account || !TeamFeatureFlags.Current.TeamsEnabled) return null;
        return TeamBatchRecoveryVault.Over(PlatformServices.CreateSecretVault(AppHost.Current.Paths), account, TeamRpc.Origin(backend));
    }

    TeamReviewBinding(SyncEngine engine, Func<TeamCompletionDraftVault?> single, Func<ITeamCompletionDraftService?> service, Func<TeamBatchRecoveryVault?> group,
        Action<ITeamCompletionReviewHost> openReview, Action<ITeamBatchConflictHost> openConflict)
    {
        _engine = engine; _openReview = openReview; _openConflict = openConflict;
        Review = new EngineTeamCompletionReviewHost(engine, single, service, group);
        Conflict = new EngineTeamBatchConflictHost(engine, group);
        engine.StateChanged += OnState;
    }

    /// <summary>Whether anything is waiting for a decision (the command's enabled state).</summary>
    public bool HasPending => _engine.PendingReview is not null || _engine.PendingBatchConflict is not null;

    void OnState(SyncState _)
    {
        if (Dispatcher.UIThread.CheckAccess()) Evaluate(); else Dispatcher.UIThread.Post(Evaluate);
    }

    /// <summary>Opens the sheet for a pending review or conflict once per saved command.</summary>
    public void Evaluate()
    {
        if (_engine.PendingReview is { } review) { if (_shown.Add(review.Header.Id)) _openReview(Review); }
        else if (_engine.PendingBatchConflict is { } conflict && _shown.Add(conflict.Header.Id)) _openConflict(Conflict);
    }

    /// <summary>Opens the sheet for what is pending now, even if it was shown before ("Review saved team changes…").</summary>
    public bool Reopen()
    {
        if (_engine.PendingReview is not null) { _openReview(Review); return true; }
        if (_engine.PendingBatchConflict is not null) { _openConflict(Conflict); return true; }
        return false;
    }

    public void Dispose()
    {
        _engine.StateChanged -= OnState;
        Review.Dispose(); Conflict.Dispose();
        if (ReferenceEquals(TeamCompletionReviewServices.Bound, Review)) TeamCompletionReviewServices.Bound = null;
        if (ReferenceEquals(Current, this)) Current = null;
    }

}
