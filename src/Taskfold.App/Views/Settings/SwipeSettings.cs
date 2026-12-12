using System;
using System.Linq;
using Avalonia.Controls;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ General ▸ Task list swipes: what swiping a row does at each edge (Mac: <c>MacSwipeSettings</c>). Device preferences, stored under the Mac's keys.</summary>
public static class SwipeSettings
{
    /// <summary>The card of controls.</summary>
    public static Control Card(AppSettings settings, Action rebuild)
    {
        var choices = RowSwipeSettings.All.Select(a => (RowSwipeSettings.Title(a), RowSwipeSettings.Key(a))).ToList();
        string Current(string key, RowSwipeAction fallback) => RowSwipeSettings.Key(RowSwipeSettings.Parse(settings.String(key, RowSwipeSettings.Key(fallback))));

        var edges = Ui.Card(
            Ui.Row("Swipe right", "The action at the left edge of a task.",
                Ui.Combo(choices, Current(RowSwipeSettings.LeadingKey, RowSwipeSettings.DefaultLeading), v => settings.Set(RowSwipeSettings.LeadingKey, v), 170), icon: Symbol.ArrowRight),
            Ui.Row("Swipe left", "The action at the right edge. Delete is always offered beside it.",
                Ui.Combo(choices, Current(RowSwipeSettings.TrailingKey, RowSwipeSettings.DefaultTrailing), v => settings.Set(RowSwipeSettings.TrailingKey, v), 170), icon: Symbol.ArrowLeft),
            Ui.Row("Full swipe to act", "A long swipe completes, reopens or moves an open task to tomorrow without a click. Edit and Delete always need a click.",
                Ui.Switch(settings.Bool(RowSwipeSettings.FullSwipeKey, false), v => settings.Set(RowSwipeSettings.FullSwipeKey, v)), icon: Symbol.ArrowMaximize),
            Ui.Row("Reverse touchpad direction", "Use two fingers on a precision touchpad, or a finger or pen on a touch screen. Turn this on if the row moves against your fingers.",
                Ui.Switch(settings.Bool(RowSwipeSettings.ReverseTouchpadKey, false), v => settings.Set(RowSwipeSettings.ReverseTouchpadKey, v)), icon: Symbol.HandDraw),
            Ui.LinkRow("Restore default swipe actions", () =>
            {
                settings.Set(RowSwipeSettings.LeadingKey, RowSwipeSettings.Key(RowSwipeSettings.DefaultLeading));
                settings.Set(RowSwipeSettings.TrailingKey, RowSwipeSettings.Key(RowSwipeSettings.DefaultTrailing));
                settings.Set(RowSwipeSettings.FullSwipeKey, false);
                settings.Remove(RowSwipeSettings.ReverseTouchpadKey);
                rebuild();
            }, "Choosing None hides that edge. Task menus and keyboard controls remain available. These preferences apply only to this device.", Symbol.ArrowReset));
        return edges;
    }
}
