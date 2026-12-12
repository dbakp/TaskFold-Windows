using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>Team commands in the File menu, shown only for a signed-in cloud account with the app switch on. The service gate decides what each screen then says.</summary>
public static class TeamsFeature
{
    static bool Available() => TeamFeatureFlags.Current.TeamsEnabled && AppHost.Current is { Mode: AccountMode.Cloud };

    static void Open(System.Func<System.Action, Control> make, string title, double width, double height)
    {
        Control? view = null;
        view = make(() => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, title, width, height);
    }

    public static void Register()
    {
        Shell.Add("team.list", "Your teams…", "File", null, () => Open(close => TeamOrganizationView.Build(close), "Your teams", 700, 720), Available);
        Shell.Add("team.adopt", "Bring projects to a team…", "File", null, () => Open(close => TeamProjectAdoptionView.Build(null, close, null), "Bring projects to a team", 720, 720), Available);
        // The Mac lists this in the list's menu (next to Print or Export); on Windows that menu is File, which the toolbar's More menu shows.
        Shell.Add("team.moves", "Recent shared task moves", "File", null, () => Open(close => TeamTaskMoveView.BuildRecent(close), "Shared task moves", 540, 640), Available);
        Shell.Add("team.review", "Review saved team changes…", "File", null, () => Views.Teams.TeamReviewBinding.Current?.Reopen(), () => Available() && Views.Teams.TeamReviewBinding.Current?.HasPending == true);
        Shell.Add("team.workflow","Use shared workflow…", "File", null, () => Open(close => TeamWorkflowRunView.BuildSaved(close), "Use shared workflow", 720, 720), Available);
    }
}
