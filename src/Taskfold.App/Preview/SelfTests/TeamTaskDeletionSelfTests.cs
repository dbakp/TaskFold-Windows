using System;
using System.Linq;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the shared task deletion review: the real view over a fake batch service.</summary>
public static class TeamTaskDeletionSelfTests
{
    public static void Run(Action<bool, string> check)
    {
        try
        {
            var r = TeamTaskDeletionRig.Make(3);
            check(TeamTaskDeletionRig.Shows(r.View, "Delete shared tasks?") && TeamTaskDeletionRig.Shows(r.View, "3 shared tasks"), "Deletion review names the selection");
            check(TeamTaskDeletionRig.Shows(r.View, "Undo stays available on this device") && TeamTaskDeletionRig.Btn(r.View, "Delete 3 tasks for everyone") is not null, "Review states Undo and offers the delete button");
            TeamTaskDeletionRig.Click(r.View, "Cancel");
            check(r.Closed == 1 && r.Service.Sent.Count == 0, "Cancel closes without sending anything");
            TeamTaskDeletionRig.Click(r.View, "Delete 3 tasks for everyone");
            TeamTaskDeletionRig.Until(() => r.Deleted.Count == 1);
            check(r.Service.Sent.Count == 1 && r.Service.Sent[0].Operation == TeamBatchOperation.Delete && r.Service.Sent[0].Items.Count == 3, "Delete sends the whole selection in one batch");
            check(r.Deleted.Count == 1 && r.Rows.Count == 0 && r.View.Completed, "Confirmed deletion hands the batch to the app and finishes");
            TeamTaskDeletionRig.Reset();

            var fail = TeamTaskDeletionRig.Make(2, x => x.Service.Fail = new BackendException(BackendErrorKind.Rejected, TeamCompletionErrors.BusyMessage));
            TeamTaskDeletionRig.Click(fail.View, "Delete 2 tasks for everyone");
            TeamTaskDeletionRig.Until(() => !fail.View.Working && fail.Service.Sent.Count == 1);
            check(TeamTaskDeletionRig.Shows(fail.View, "busy syncing") && fail.Deleted.Count == 0 && fail.Rows.Count == 2 && !fail.View.Completed, "A busy answer keeps the tasks and says so");
            TeamTaskDeletionRig.Reset();

            var paused = TeamTaskDeletionRig.Make(3, x => x.Allowed = false);
            check(TeamTaskDeletionRig.Shows(paused.View, "Deletion paused") && TeamTaskDeletionRig.Btn(paused.View, "Delete 3 tasks for everyone") is null, "Without permission the review is paused and offers no delete");
            TeamTaskDeletionRig.Reset();

            var changed = TeamTaskDeletionRig.Make(3);
            changed.Rows[changed.Rows.Keys.First()]["title"] = "Someone changed it";
            TeamTaskDeletionRig.Click(changed.View, "Delete 3 tasks for everyone");
            TeamTaskDeletionRig.Until(() => true);
            check(changed.Service.Sent.Count == 0, "A changed task is never deleted from a stale review");
            TeamTaskDeletionRig.Reset();
        }
        finally { TeamTaskDeletionRig.Reset(); }
    }
}
