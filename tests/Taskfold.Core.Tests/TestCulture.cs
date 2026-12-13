using System.Globalization;
using System.Runtime.CompilerServices;

namespace Taskfold.Core.Tests;

/// <summary>
/// Runs the whole suite under another culture: set TASKFOLD_TEST_CULTURE=th-TH (Buddhist calendar), ar-SA (Hijri calendar, Arabic digits),
/// de-DE, en-US... Product code must write file names, stored dates, JSON and logs the same whatever the user's locale.
/// </summary>
static class TestCulture
{
    [ModuleInitializer]
    internal static void Apply()
    {
        if (Environment.GetEnvironmentVariable("TASKFOLD_TEST_CULTURE") is not { Length: > 0 } name) return;
        var culture = CultureInfo.GetCultureInfo(name);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
