using System;
using System.Threading.Tasks;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// The working <see cref="ITeamCompletionReviewHost"/>: every action the review sheet offers is the live <see cref="SyncEngine"/>'s own review action, so what the
/// sheet shows is exactly what the queue holds (the Mac's sheet calls the same <c>Store</c> methods). The draft shelves are supplied by the app so tests can use fakes.
/// </summary>
public sealed class EngineTeamCompletionReviewHost : ITeamCompletionReviewHost, IDisposable
{
    readonly SyncEngine _engine;
    readonly Func<TeamCompletionDraftVault?> _singleShelf;
    readonly Func<ITeamCompletionDraftService?> _draftService;
    readonly Func<TeamBatchRecoveryVault?> _groupShelf;

    public EngineTeamCompletionReviewHost(SyncEngine engine, Func<TeamCompletionDraftVault?> singleShelf, Func<ITeamCompletionDraftService?> draftService, Func<TeamBatchRecoveryVault?> groupShelf)
    {
        _engine = engine; _singleShelf = singleShelf; _draftService = draftService; _groupShelf = groupShelf;
        engine.ReviewChanged += OnChanged;
    }

    public SyncEngine Engine => _engine;

    void OnChanged(TeamCompletionReview? _) => Changed?.Invoke();
    public void Dispose() => _engine.ReviewChanged -= OnChanged;

    public TeamCompletionReviewPresentation? Current
        => _engine.PendingReview is { } review ? new TeamCompletionReviewPresentation(review.Single, review.Group, _engine.Snapshot) : null;

    public event Action? Changed;

    public bool IsCurrent(TeamCompletionReviewPresentation review) => Current is { } now && now.RequestId == review.RequestId;

    public bool CanContinue(TeamCompletionReviewPresentation review)
        => _engine.PendingReview is { } live && live.Header.Id == review.RequestId && !live.IsCancelled && (live.IsRecorded || live.CanEdit);

    public bool CanUseSynced(TeamCompletionReviewPresentation review) => _engine.PendingReview is { } live && live.Header.Id == review.RequestId && !live.IsRecorded;

    public Task<bool> ContinueAsync(TeamCompletionReviewPresentation review) => IsCurrent(review) ? _engine.ContinueReviewAsync() : Task.FromResult(false);
    public Task<bool> RebaseAsync(TeamCompletionReviewPresentation review) => IsCurrent(review) ? _engine.RebaseReviewAsync() : Task.FromResult(false);
    public Task<bool> UseSyncedAsync(TeamCompletionReviewPresentation review) => IsCurrent(review) ? _engine.CancelReviewAsync() : Task.FromResult(false);
    public Task<bool> CheckAgainAsync(TeamCompletionReviewPresentation review) => IsCurrent(review) ? _engine.RefreshReviewAsync() : Task.FromResult(false);

    public Task<bool> KeepDraftAsync(TeamCompletionReviewPresentation review)
    {
        if (!IsCurrent(review)) return Task.FromResult(false);
        if (review.IsGroup) return _groupShelf() is { } shelf ? _engine.KeepGroupDraftAsync(shelf) : Task.FromResult(false);
        return _singleShelf() is { } single && _draftService() is { } service ? _engine.KeepSingleDraftAsync(service, single) : Task.FromResult(false);
    }

    public string? TakeFailure(string fallback)
    {
        var message = _engine.ReviewMessage;
        return string.IsNullOrEmpty(message) ? fallback : message;
    }
}
