using Taskfold.App.Views.Rituals;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Runs every feature-area self test (see the file per area next to this one).</summary>
internal static class AllTests
{
    public static void Run()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        WorkspaceTests.Run();
        OrganizeTests.Run();
        RitualsTests.Run(); DailyTests.Run(); CalendarBoardTests.Run(); SettingsTests.Run(); PaletteTests.Run(); OnboardingDataTests.Run(); QuickAddTrayTests.Run(); DetailTests.Run(); NotesTests.Run();
    }
}
