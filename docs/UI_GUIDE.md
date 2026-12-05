# Building a Taskfold screen (Windows app)

Read this, `src/Taskfold.Core/API.md`, and `docs/MAC_FEATURE_INVENTORY.md` (what the Mac app does; parity is the goal) first.

## Build, test, look
```
dotnet build src/Taskfold.App -f net10.0 --artifacts-path <your artifacts dir>
dotnet test tests/Taskfold.Core.Tests --artifacts-path <your artifacts dir>
dotnet run --project src/Taskfold.App -f net10.0 --artifacts-path <dir> -- --capture=<png dir> --screen=<name> [--dark]
```
`--capture` renders screens off-screen (Avalonia.Headless + Skia) on invented fixture data
(`Preview/Fixtures.cs`). Add a screen for each thing you build in `Preview/PreviewScreens.cs` (append only, at the
end of `Screens()`), render it light and dark, and LOOK at the PNG with the Read tool. Fix what looks wrong.
Always pass `-f net10.0` on a Mac.

## Hard rules
- Never run the app as a visible window, never screenshot the screen, never automate mouse/keyboard, never touch
  `TasskFold-MacOS` (read-only reference at `../TasskFold-MacOS`), never call the hosted backend from tests or
  previews, never run the `supabase` CLI. Verification is the off-screen capture and unit tests.
- Avalonia is 12.2 (newer than most documentation). When an API does not compile, read the package XML docs under
  `~/.nuget/packages/avalonia*/12.2.1/` rather than guessing.
- Only create files in your own area (listed in your brief) plus: your `Features/<Name>Feature.cs`, appended lines
  in `Preview/PreviewScreens.cs`, and additions (new members only) to `Preview/Fixtures.cs`. Do not edit
  `WorkspaceView`, `ShellModel`, `Shell`, `TaskActions`, `AppHost`, `Theme/*`, or Core types owned by others; if you
  need a change there, add an extension method or helper in your own folder and say so in your report.
- New pure logic goes in `src/Taskfold.Core/<area>/` with xunit tests. UI code stays thin.
- Commit to your branch often. Do not push.

## Seams (src/Taskfold.App/Services)
- `AppHost.Current`: `Mode`, `Snapshot`, `Rows(table)`, `Find(table, id)`, `UserId`, `Zone`, `ZoneId`, `Today`,
  `Settings` (`AppSettings`, a JSON key/value file), events `DataChanged`, `AccountChanged`, `SyncStateChanged`.
  Subscribe in `AttachedToVisualTree`, unsubscribe in `DetachedFromVisualTree`, rebuild from rows on `DataChanged`.
- `TaskActions.Current`: every write. `RunAsync(edits, label, inverse)`, `ToggleAsync`, `AddAsync(text, defaults)`,
  `PatchAsync`, `ScheduleAsync`, `PriorityAsync`, `MoveAsync`, `DeleteAsync`, `DuplicateAsync`, `SomedayAsync`,
  `SaveRowAsync(table, row)`, `DeleteRowAsync`, `SendAsync(mutations)`, `Parse(text)` (quick entry), `UndoAsync`.
  Never write rows any other way.
- `Shell`: `Sections[SectionKind]` (content of a sidebar section), `Detail` (task editor factory),
  `Layout` (board/calendar layout for a list scope), `TodayHeader`, `Add(id, title, menu, gesture, run)` to register
  a command (menus: File, Edit, View, Plan, Go, Task, Help; they appear in the toolbar menus, the command bar and
  as shortcuts), `Run(id)`, `Go(section)`, `OpenTask(id)`, `FocusCapture`, `Toast(text)`,
  `ShowDialogAsync(control, title, width, height)`, `CloseDialog(control)`, `Model` (`ShellModel`: `Section`,
  `Scope`, `Source()`, `Query(scope)`, `View`), `Window`.
- Shortcuts: translate the Mac ones (Cmd -> Ctrl, Option -> Alt).

## Look
- Tokens are in `Theme/Tokens.axaml` (`{DynamicResource TextPrimary|TextSecondary|Ground|Surface|Sidebar|Separator|
  SelectionFill|HoverFill|ChipFill|Crimson|Accent|AccentFill|OnAccent|AccentTint}`, `RadiusS|M|L`), styles in
  `Theme/Styles.axaml` (TextBlock classes `screenTitle contentTitle heroTitle displayTitle emptyTitle
  inspectorTitle sectionHeader secondary note meta chip badge`; Button classes `primary quiet link ghost`).
- Fraunces is for titles only (those classes). Everything else is the system face. Never a wide/expanded face.
- Icons: `xmlns:ic="using:FluentIcons.Avalonia"`, `<ic:SymbolIcon Symbol="..." FontSize="16"/>`.
- Controls: `Controls/CheckRing` (task circle), `Controls/DayRing`. `ShellModel.ProjectBrush(project)` gives a
  project's colour. Quiet, calm, generous spacing; copy the Mac app's wording.
- Captures of the Mac app for reference: `../design-review/mac-daily/built/*.png`.

## Report
End with: what works (and how you verified it: which captures you looked at, which tests), what is NOT done or not
verified, and any change you needed outside your area.
