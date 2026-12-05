using System;
using System.Collections.Generic;
using Avalonia.Controls;

namespace Taskfold.App.Preview;

/// <summary>The screens rendered by <c>--capture</c>, each built on fixture data only.</summary>
public static class PreviewScreens
{
    public static IEnumerable<(string Name, Func<Window> Make)> All(string[] args)
    {
        yield return ("main", () => new MainWindow());
    }
}
