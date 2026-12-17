using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Board;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// A change anywhere on the board (a card added to or leaving a column) rebuilds it. A column the person had scrolled must show its place from the
/// very first frame of the new board: putting it back only after the board was drawn made the column flash to its top and jump back.
/// </summary>
internal static class BoardScrollSelfTests
{
    public static void Run() => Group("board scroll keeps its place", Upcoming);

    static void Upcoming()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "upcoming");
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<BoardView>(window);
        Check(board is not null, "Upcoming opens as a board");
        if (board is null) { Close(window); return; }

        // A day column with enough cards to scroll, and another day column to change.
        var day = Wire.Day(host.Today.AddDays(2));
        var other = Wire.Day(host.Today.AddDays(3));
        for (var i = 0; i < 14; i++) Wait(TaskActions.Current.AddAsync("Filler card " + i, new JsonObject { ["due_date"] = day }));
        Pump(10);
        board = First<BoardView>(window)!;
        var column = board.Columns.FirstOrDefault(c => c.Kind.Type == "day" && c.Kind.Day == day);
        var scroller = column is null ? null : board.ScrollOf(column);
        Check(scroller is not null && scroller.Extent.Height > scroller.Viewport.Height + 120, "the day column holds more cards than it shows");
        if (column is null || scroller is null) { Close(window); return; }
        Until(() => false, 300); Pump(4);   // the board starts remembering its scroll once it has settled

        var wanted = Math.Min(140, scroller.Extent.Height - scroller.Viewport.Height);
        scroller.Offset = new Vector(0, wanted); Pump(6);
        Check(Math.Abs(scroller.Offset.Y - wanted) < 0.5, "the column is scrolled down");

        // Record where the column sits at the end of the new board's first layout: that is what its first frame shows.
        double? firstFrame = null; BoardView? rebuilt = null;
        void OnLayout(object? s, EventArgs e)
        {
            if (firstFrame is not null || First<BoardView>(window) is not { } now || ReferenceEquals(now, board)) return;
            var col = now.Columns.FirstOrDefault(c => c.Id == column.Id);
            if (col is null || now.ScrollOf(col) is not { } sv || sv.Viewport.Height <= 0) return;
            rebuilt = now; firstFrame = sv.Offset.Y;
        }
        window.LayoutUpdated += OnLayout;
        Wait(TaskActions.Current.AddAsync("Card for another day", new JsonObject { ["due_date"] = other }));
        Until(() => firstFrame is not null, 3000);
        window.LayoutUpdated -= OnLayout;
        Check(rebuilt is not null, "adding a card to another column rebuilds the board");
        Check(firstFrame is { } y && Math.Abs(y - wanted) < 0.5, $"the scrolled column keeps its place from the first frame of the new board (first frame at {firstFrame:0}, was {wanted:0})");
        Pump(10);
        var after = First<BoardView>(window)!;
        var settled = after.ScrollOf(after.Columns.First(c => c.Id == column.Id))!;
        Check(Math.Abs(settled.Offset.Y - wanted) < 0.5, $"and it is still there once the board has settled ({settled.Offset.Y:0})");

        // A card leaving the scrolled column itself: the column stays near its place instead of jumping to the top first.
        double? firstAfterLeave = null; var before = after;
        void OnLayout2(object? s, EventArgs e)
        {
            if (firstAfterLeave is not null || First<BoardView>(window) is not { } now || ReferenceEquals(now, before)) return;
            var col = now.Columns.FirstOrDefault(c => c.Id == column.Id);
            if (col is null || now.ScrollOf(col) is not { } sv || sv.Viewport.Height <= 0) return;
            firstAfterLeave = sv.Offset.Y;
        }
        window.LayoutUpdated += OnLayout2;
        var leaving = host.Rows("tasks").First(t => t.StrOr("title") == "Filler card 13");
        Wait(TaskActions.Current.ToggleAsync(leaving));
        Until(() => firstAfterLeave is not null, 3000);
        window.LayoutUpdated -= OnLayout2;
        Check(firstAfterLeave is { } y2 && y2 > wanted - 120, $"a card leaving the column does not flash it to its top (first frame at {firstAfterLeave:0}, was {wanted:0})");
        Close(window);
    }
}
