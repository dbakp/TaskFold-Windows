using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.BulkEdit;

/// <summary>Preview screen (fixture data only) for the batch editor of several selected tasks.</summary>
public static class BatchEditorPreviews
{
    /// <summary>The batch editor over the first open tasks of the fixture workspace, in the card the popover puts it in.</summary>
    internal static Window Screen(int count)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-batch-" + Environment.ProcessId));
        FeatureRegistry.Register();
        var ids = host.Rows("tasks").Where(t => !t.Bool("completed") && t.StrOr("parent_id").Length == 0 && t.StrOr("title").Length > 0).Take(count).Select(t => t.Id()).ToList();
        var card = new Border { Width = WorkspaceView.PopoverWidth, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), ClipToBounds = true, Child = new BatchEditor(host, ids, () => { }) };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("Surface"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("Separator"));
        var ground = new Border { Padding = new Thickness(30), Child = card };
        ground.Bind(Border.BackgroundProperty, ground.GetResourceObservable("Ground"));
        return new Window { Width = 520, Height = 560, Content = ground, CanResize = false };
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("batch-editor", () => Screen(5));
    }
}
