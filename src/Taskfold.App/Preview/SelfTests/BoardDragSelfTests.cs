using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Dragging a card across the Upcoming board with the real (headless) mouse: the drop line must not flicker while the pointer stays in one place
/// or crosses the gap between two columns, and a data refresh (sync, activity, any write) must not rebuild the board under the card in hand.
/// </summary>
internal static class BoardDragSelfTests
{
    public static void Run() => Group("board drag", Upcoming);

    static string IdOf(Border card) => ((ValueTuple<JsonObject, LayoutColumn>)card.Tag!).Item1.Id();

    static void Upcoming()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "upcoming");
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<BoardView>(window);
        Check(board is not null, "Upcoming opens as a board");
        if (board is null) { Close(window); return; }
        var columns = board.Columns.Where(c => c.Kind.Type == "day" && board.CardsOf(c).Count >= 2).Take(2).ToList();
        Check(columns.Count == 2, "two day columns hold at least two cards each");
        if (columns.Count < 2) { Close(window); return; }
        var src = columns[0]; var dst = columns[1];
        var card = board.CardsOf(src)[0];
        var id = IdOf(card);
        var dstCards = board.CardsOf(dst);
        var frame = All<Border>(board).First(b => b.Width == 284 && b.Child is DockPanel d && d.Children.Contains(board.ScrollOf(dst)!));

        Point In(Control c, double x, double y) => c.TranslatePoint(new Point(x, y), window) ?? default;
        var from = In(card, 72, 14);
        // Press where the card really is under the pointer (a toolbar or header laid out over a card's top must not take the press).
        for (var dy = 14.0; dy < card.Bounds.Height - 2; dy += 3)
            if (window.InputHitTest(In(card, 72, dy)) is Visual hit && (hit == card || card.IsVisualAncestorOf(hit))) { from = In(card, 72, dy); break; }
        // The seam between the first two cards of the target column: the card lands between them.
        var seamY = (In(dstCards[0], 0, dstCards[0].Bounds.Height).Y + In(dstCards[1], 0, 0).Y) / 2;
        var colX = In(frame, frame.Bounds.Width / 2, 0).X;
        var seam = new Point(colX, seamY);

        window.MouseMove(from, RawInputModifiers.None); Pump();
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.None); Pump();
        for (var i = 1; i <= 8; i++) { window.MouseMove(new Point(from.X + (seam.X - from.X) * i / 8, from.Y + (seam.Y - from.Y) * i / 8), RawInputModifiers.LeftMouseButton); Pump(1); }
        Pump();
        Check(board.IsHeld && board.Ghost is not null, "the card is in hand with a ghost following the pointer");
        Check(board.LineRect is not null, "a drop line shows where it would land");

        // Holding the pointer over one slot (jiggling by a pixel, as a hand does) must leave the drop line alone.
        var toggles = 0;
        void Watch(object? s, AvaloniaPropertyChangedEventArgs e) { if (e.Property == Visual.IsVisibleProperty) toggles++; }
        board.DropLine.PropertyChanged += Watch;
        for (var i = 0; i < 20; i++) { window.MouseMove(new Point(seam.X + (i % 2 == 0 ? 1 : -1), seam.Y), RawInputModifiers.LeftMouseButton); Pump(1); }
        board.DropLine.PropertyChanged -= Watch;
        Check(toggles == 0, "the drop line is not hidden and shown again on every move over the same slot (" + toggles + " toggles in 20 moves)");

        // Sweeping across the gap and the first pixels of the next column: the line never blinks out, and the column under the pointer is the one that is picked.
        var idx = board.Columns.ToList().IndexOf(dst);
        var edge = In(frame, frame.Bounds.Width, 0).X; var nextLeft = edge + 14;
        var blinks = 0; var wrong = 0; var samples = 0;
        for (var x = edge - 30; x <= nextLeft + 40; x += 2)
        {
            window.MouseMove(new Point(x, seam.Y), RawInputModifiers.LeftMouseButton); Pump(1);
            samples++;
            if (board.LineRect is null) blinks++;
            if (x < edge - 8 && board.TargetColumn != idx) wrong++;
            if (x > nextLeft + 8 && board.TargetColumn != idx + 1) wrong++;
        }
        Check(samples > 20 && blinks == 0, "the drop line stays while the pointer crosses from one column to the next (" + blinks + " of " + samples + " moves without a line)");
        Check(wrong == 0, "the column picked is the one under the pointer, also over the first pixels of a column (" + wrong + " moves picked another)");
        window.MouseMove(seam, RawInputModifiers.LeftMouseButton); Pump();

        // Any refresh of the data (a sync, the activity ledger, a write elsewhere) used to rebuild the board and drop the card in hand.
        host.NotifyDataChanged(); Pump(8);
        Until(() => false, 150);
        var same = ReferenceEquals(First<BoardView>(window), board);
        Check(same && board.IsHeld && board.Ghost is not null, "a data refresh during the drag does not rebuild the board or lose the card in hand");

        window.MouseMove(new Point(seam.X + 1, seam.Y), RawInputModifiers.LeftMouseButton); Pump();
        window.MouseUp(new Point(seam.X + 1, seam.Y), MouseButton.Left, RawInputModifiers.None); Pump();
        var key = BoardMoves.Drop(src.Kind, dst.Kind)?.Day;
        Check(Until(() => host.Find("tasks", id) is { } t && CivilDay.PlannedDay(t, host.ZoneId) == key), "releasing drops the card on the day it was held over");
        Check(Until(() => First<BoardView>(window) is { } b && !ReferenceEquals(b, board) && b.Columns.First(c => c.Id == dst.Id).Tasks.Any(t => t.Id() == id)), "the held refresh runs once the card is dropped and the board shows it in its new column");
        Close(window);
    }
}
