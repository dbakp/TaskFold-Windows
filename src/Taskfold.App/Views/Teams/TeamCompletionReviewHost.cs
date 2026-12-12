using System;
using System.Threading.Tasks;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// What the completion review sheet shows: the engine's pending review of a saved team completion (one task) or of a saved selection
/// (several), and the local rows it is read against. <see cref="Local"/> is read-only to the sheet; its <see cref="Snapshot.Pending"/> is the
/// queue behind the completion command (see <see cref="TeamCompletionDraft"/>).
/// </summary>
public sealed record TeamCompletionReviewPresentation(TeamCompletion.ReviewResult? Single, TeamTaskBatch.ReviewResult? Group, Snapshot Local)
{
    public bool IsGroup => Group is not null;
    public bool IsRecorded => Single?.IsRecorded ?? Group?.IsRecorded ?? false;
    public bool IsCancelled => Single?.IsCancelled ?? Group?.IsCancelled ?? false;
    /// <summary>The identity of the saved command under review (the Mac compares review mutations).</summary>
    public string RequestId => Single?.Command.RequestId ?? Group!.Batch.RequestId;
}

/// <summary>
/// The seam between the review sheet and the sync engine (the Mac's <c>Store</c> methods the sheet calls). The engine implements it over
/// its pending review state; previews and tests use <see cref="Taskfold.App.Preview.FakeTeamCompletionReviewHost"/>. Every action
/// returns whether it finished; on false the sheet shows <see cref="TakeFailure"/>. Nothing here sends anything by itself: the engine
/// decides what a continue, a rebase or a cancel does to the queue.
/// </summary>
public interface ITeamCompletionReviewHost
{
    /// <summary>The review the engine currently holds, or null when none is pending.</summary>
    TeamCompletionReviewPresentation? Current { get; }
    /// <summary>Raised on any thread when <see cref="Current"/> changed.</summary>
    event Action? Changed;
    /// <summary>Whether <paramref name="review"/> is still the review the engine holds (same account, workspace and command).</summary>
    bool IsCurrent(TeamCompletionReviewPresentation review);
    /// <summary>Whether sync can continue past this review (recorded: acknowledge; unrecorded: retry the same saved action).</summary>
    bool CanContinue(TeamCompletionReviewPresentation review);
    /// <summary>Whether this saved action may be cancelled in favour of the synced task.</summary>
    bool CanUseSynced(TeamCompletionReviewPresentation review);
    /// <summary>Continue sync (recorded) or retry the same saved action (unrecorded).</summary>
    Task<bool> ContinueAsync(TeamCompletionReviewPresentation review);
    /// <summary>Apply the saved action to the current synced task: the fresh completion or reopen the review offers.</summary>
    Task<bool> RebaseAsync(TeamCompletionReviewPresentation review);
    /// <summary>Cancel only this saved action and keep the synced task.</summary>
    Task<bool> UseSyncedAsync(TeamCompletionReviewPresentation review);
    /// <summary>Read the service again for this saved action.</summary>
    Task<bool> CheckAgainAsync(TeamCompletionReviewPresentation review);
    /// <summary>Park the edited next task and its connected work as a saved team draft on this device, then let sync continue.</summary>
    Task<bool> KeepDraftAsync(TeamCompletionReviewPresentation review);
    /// <summary>The message for the last failed action (or <paramref name="fallback"/>); cleared when taken.</summary>
    string? TakeFailure(string fallback);
}

/// <summary>The seam previews and self tests use to swap the engine behind the review sheet. The engine binding sets <see cref="Current"/>.</summary>
public static class TeamCompletionReviewServices
{
    public static ITeamCompletionReviewHost? Override;
    /// <summary>The engine-backed host, bound by the application once the sync engine exposes its pending review.</summary>
    public static ITeamCompletionReviewHost? Bound;
    public static ITeamCompletionReviewHost? Current => Override ?? Bound;
}
