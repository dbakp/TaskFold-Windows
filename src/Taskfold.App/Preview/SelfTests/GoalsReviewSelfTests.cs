using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Goals edited on two devices: the open editor offers a review instead of overwriting, and each choice does what the Mac's does.</summary>
internal static class GoalsReviewSelfTests
{
    public static void Run() { Group("goals review", KeepMyGoals); Group("goals review", UseLatest); Group("goals review", ChangesAgainDuringReview); }

    static Control Named(Control root, string tag) => First<Control>(root, c => c.Tag as string == tag)!;
    static bool Shown(Control root, string tag) => Named(root, tag).IsEffectivelyVisible;
    static NumericUpDown Daily(Control root) => (NumericUpDown)Named(root, "dailyGoalTarget");

    /// <summary>Another device saves goals of its own (through the same commit path a synced change lands in).</summary>
    static void OtherDevice(AppHost host, int daily, int weekly)
    {
        var goals = DailyServices.Goals(host); goals.DailyTarget = daily; goals.WeeklyTarget = weekly;
        TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(host.UserId, goals.Validated().Document(), host.Find("view_preferences", "insights"))]).GetAwaiter().GetResult();
        Pump(4);
    }

    static void KeepMyGoals()
    {
        var host = Filled(Fixtures.AddDaily);
        var editor = new GoalsEditor(host, DailyServices.Goals(host), () => { });
        var window = Show(editor, 640, 1100); Pump(4);
        Check(!Shown(editor, "goalsChangedElsewhere"), "Without a change elsewhere the goals editor shows no review notice");
        Daily(editor).Value = 9;
        OtherDevice(host, 6, 30);
        Check(Shown(editor, "goalsChangedElsewhere") && HasText(editor, "Changed on another device"), "Goals saved on another device while the editor is open show 'Changed on another device'");
        Click((Button)Named(editor, "saveProductivityGoals"));
        Check(HasText(editor, GoalsReview.ChangedWhileEditing) && DailyServices.Goals(host).DailyTarget == 6, "Saving over changed goals is refused with the Mac's message and the synced goals stay");
        Check((int)(Daily(editor).Value ?? 0) == 9, "The draft is kept after the refusal");
        Click((Button)Named(editor, "reviewLatestGoals"));
        Check(Shown(editor, "goalsReview") && !Shown(editor, "saveProductivityGoals"), "Review latest goals opens the review in place of the form");
        Check(HasText(editor, "My draft") && HasText(editor, "Latest synced choice") && HasText(editor, "Daily: 9") && HasText(editor, "Daily: 6"), "The review compares my draft with the latest synced choice");
        Click((Button)Named(editor, "keepDraftGoals"));
        Check(Until(() => DailyServices.Goals(host).DailyTarget == 9), "Keep my goals saves the draft over the latest");
        Check(DailyServices.Goals(host).WeeklyTarget == 15, "Keep my goals applies the whole draft (every known field) over the latest");
        Close(window);
    }

    static void UseLatest()
    {
        var host = Filled(Fixtures.AddDaily);
        var editor = new GoalsEditor(host, DailyServices.Goals(host), () => { });
        var window = Show(editor, 640, 1100); Pump(4);
        Daily(editor).Value = 9;
        OtherDevice(host, 6, 30);
        Click((Button)Named(editor, "reviewLatestGoals"));
        Click((Button)Named(editor, "useLatestGoals"));
        Check(!Shown(editor, "goalsReview") && Shown(editor, "saveProductivityGoals"), "Use latest in editor returns to the form");
        Check((int)(Daily(editor).Value ?? 0) == 6 && DailyServices.Goals(host).DailyTarget == 6, "The editor now holds the latest synced goals and nothing was written");
        Check(!Shown(editor, "goalsChangedElsewhere"), "The notice is gone once the editor holds the latest goals");
        Daily(editor).Value = 8;
        Click((Button)Named(editor, "saveProductivityGoals"));
        Check(Until(() => DailyServices.Goals(host).DailyTarget == 8), "A normal save works again after taking the latest");
        Close(window);
    }

    static void ChangesAgainDuringReview()
    {
        var host = Filled(Fixtures.AddDaily);
        var editor = new GoalsEditor(host, DailyServices.Goals(host), () => { });
        var window = Show(editor, 640, 1100); Pump(4);
        Daily(editor).Value = 9;
        OtherDevice(host, 6, 30);
        Click((Button)Named(editor, "reviewLatestGoals"));
        OtherDevice(host, 7, 31);
        Click((Button)Named(editor, "keepDraftGoals"));
        Check(DailyServices.Goals(host).DailyTarget == 7, "Keep my goals never overwrites goals that changed again during the review");
        Check(HasText(editor, GoalsReview.ChangedAgain) && HasText(editor, "Daily: 7"), "The review refreshes to the newest goals and says they changed again");
        Click((Button)Named(editor, "keepDraftGoals"));
        Check(Until(() => DailyServices.Goals(host).DailyTarget == 9), "Keeping my goals after reading the fresh review saves the draft");
        Close(window);
    }
}
