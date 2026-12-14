using System;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Taskfold.App.Services;

/// <summary>
/// A button that opens a <see cref="ContextMenu"/> must also close it on the next click. A context menu's light dismiss closes the menu on the PRESS and
/// passes that press on to the button, whose click would then open the menu again: the button could never close its own menu. Call <see cref="Swallow"/>
/// first in the click handler (true: this click is the press that just closed the menu, do nothing); <see cref="Open"/> then opens the menu and watches it.
/// </summary>
public static class MenuToggle
{
    sealed class State { public ContextMenu? Menu; public long? ClosedAt; public bool Skip; public bool Chosen; }

    static readonly ConditionalWeakTable<Control, State> Table = new();
    static readonly ConditionalWeakTable<ContextMenu, object> Watched = new();

    static State Of(Control anchor)
    {
        if (Table.TryGetValue(anchor, out var state)) return state;
        state = new State();
        Table.Add(anchor, state);
        var s = state;
        // A null tick (never closed) must not be subtracted from: a long.MinValue sentinel overflowed and swallowed every real click.
        anchor.AddHandler(InputElement.PointerPressedEvent, (_, _) => s.Skip = s.Menu is { IsOpen: true } || s.ClosedAt is { } closed && Environment.TickCount64 - closed < 250, RoutingStrategies.Tunnel, handledEventsToo: true);
        anchor.AddHandler(InputElement.PointerReleasedEvent, (_, _) => s.Skip = false, RoutingStrategies.Bubble, handledEventsToo: true);
        anchor.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => s.Skip = false, RoutingStrategies.Bubble, handledEventsToo: true);
        return state;
    }

    /// <summary>True when the click being handled is the one whose press closed the menu (the menu stays closed); otherwise false. Call first in the click handler.</summary>
    public static bool Swallow(Control anchor)
    {
        var state = Of(anchor);
        if (!state.Skip) return false;
        state.Skip = false;
        return true;
    }

    /// <summary>Opens <paramref name="menu"/> on <paramref name="anchor"/> and remembers it, so the next press on the anchor closes it.</summary>
    public static void Open(Control anchor, ContextMenu menu)
    {
        var state = Of(anchor);
        state.Menu = menu;
        if (!Watched.TryGetValue(menu, out _))   // once per menu, however often it opens
        {
            Watched.Add(menu, state);
            // Only a light dismiss (a press outside the menu, perhaps on the anchor) must swallow the click that follows; choosing an item closes the
            // menu too, and the next click on the anchor then opens it again at once, however quick it is.
            menu.AddHandler(MenuItem.ClickEvent, (_, _) => state.Chosen = true, RoutingStrategies.Bubble, handledEventsToo: true);
            menu.Opened += (_, _) => state.Chosen = false;
            menu.Closed += (_, _) => state.ClosedAt = state.Chosen ? null : Environment.TickCount64;
        }
        menu.Open(anchor);
    }
}
