using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Teams;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Area F parity rows, driven with real headless mouse and keyboard input: attach a file to a personal task, the "Delivery off" badge, "Track as habit" in the
/// Repeat editor, the composer's more menu (reminder, deadline, estimate, repeat), Brain dump from the composer, the tray's Settings item, the Focus chooser's
/// search and replace confirmation, and the three team dialogs that now close.
/// </summary>
internal static class ParityFSelfTests
{
    public static void Run()
    {
        Group("parity F: attach a file", Attach);
        Group("parity F: delivery off badge", DeliveryOff);
        Group("parity F: track as habit in the repeat editor", HabitInRepeat);
        Group("parity F: composer more menu", ComposerMore);
        Group("parity F: brain dump from the composer", BrainDump);
        Group("parity F: tray settings item", Tray);
        Group("parity F: focus chooser", Focus);
        Group("parity F: team dialogs close", TeamDialogs);
    }

    // ---- Real input helpers ----

    static Point Center(Visual v, Visual root) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), root) ?? default;

    /// <summary>A real press and release at the middle of a control, in the window that holds it.</summary>
    static void Mouse(Control c)
    {
        var top = (TopLevel.GetTopLevel(c) as Window)!;
        var at = Center(c, top);
        top.MouseMove(at, RawInputModifiers.None); Pump(2);
        top.MouseDown(at, MouseButton.Left, RawInputModifiers.None); Pump(2);
        top.MouseUp(at, MouseButton.Left, RawInputModifiers.None); Pump(4);
    }

    static string Fresh(AppHost host, string title)
    {
        var row = MutationCapture.NewTask(AppHost.LocalUserId, null, null);
        row["title"] = title; row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-1));
        Wait(host.CommitAsync([new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row }]));
        return row.Id();
    }

    static MenuItem? Item(MenuFlyout menu, string header) => menu.Items.OfType<MenuItem>().FirstOrDefault(i => (i.Header as string)?.StartsWith(header, StringComparison.Ordinal) == true);

    /// <summary>Runs a menu item as the mouse does: its click, then the menu closes.</summary>
    static void ClickItem(MenuFlyout menu, string header)
    {
        Item(menu, header)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide(); Pump(8);
    }

    // ---- 1. Attach a file ----

    static void Attach()
    {
        TaskDetailView.PreviewComments = true;
        var host = Filled(Fixtures.AddPlanning);
        var bare = Fresh(host, "Attach target");
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        var dir = Path.Combine(Root, "attach"); Directory.CreateDirectory(dir);
        var small = Path.Combine(dir, "budget.pdf"); File.WriteAllBytes(small, [1, 2, 3, 4, 5]);
        var huge = Path.Combine(dir, "video.mov"); File.WriteAllBytes(huge, new byte[TaskFileAttachments.MaximumBytes + 10]);
        var pick = new List<string>();
        var oldPicker = TaskDetailView.PickAttachments;
        TaskDetailView.PickAttachments = _ => System.Threading.Tasks.Task.FromResult<IReadOnlyList<PickedFile>>(pick.Select(p => Picked(p)).ToList());
        try
        {
            ws.OpenTask(bare); Pump(8);
            var view = ws.PopoverEditor!;
            JsonObject Live() => host.Find("tasks", bare)!;
            Check(All<Button>(view).All(b => b.Tag as string != "attachFile"), "a task without attachments shows no Attachments section yet");

            // + Add > Attachment...: picks a file and stores it in the task like the Mac does (data URL, name, size, type).
            Check(ClickMenu(view.RowButton("add")!, "Attachment"), "+ Add offers Attachment...");
            pick.Clear(); pick.Add(small);
            Mouse(view.RowButton("add")!); Pump(4);
            var add = (view.RowButton("add")!.Flyout as MenuFlyout)!;
            Check(Item(add, "Attachment") is not null, "the Add menu lists Attachment... (" + string.Join(", ", add.Items.OfType<MenuItem>().Select(i => i.Header)) + ")");
            if (Item(add, "Attachment") is not null) ClickItem(add, "Attachment");
            Check(Until(() => Row.ListOf(Live()["attachments"]).Count == 1), "choosing a file attaches it to the task");
            var saved = (Row.ListOf(Live()["attachments"])[0] as JsonObject)!;
            Check(saved.StrOr("name") == "budget.pdf" && saved.StrOr("type") == "application/pdf" && saved["size"]!.GetValue<int>() == 5 && saved.StrOr("url").StartsWith("data:application/pdf;base64,"), "the attachment is stored as the Mac stores it (name, size, type, data URL)");
            Check(saved.StrOr("id").Length > 0 && saved.StrOr("uploadedAt").Length > 0, "with an id and an upload time");
            Pump(8);
            Check(Texts(view).Contains("Attachments") && Texts(view).Contains("budget.pdf"), "the Attachments section now lists the file");

            // "Attach file..." in the section, with a real click; an oversized file is refused with the Mac's message, the other still goes in.
            var toasts = new List<string>(); var oldToast = Shell.Toast; Shell.Toast = t => toasts.Add(t);
            pick.Clear(); pick.Add(huge); pick.Add(small);
            var button = All<Button>(view).First(b => b.Tag as string == "attachFile");
            button.BringIntoView(); Pump(4);
            Mouse(button);
            Check(Until(() => Row.ListOf(Live()["attachments"]).Count == 2), "Attach file... in the section adds another file");
            Check(toasts.Contains("Choose a file smaller than 5 MB."), "a file over 5 MB is refused with the Mac's message (" + string.Join("|", toasts) + ")");
            Shell.Toast = oldToast;
            Check(Row.ListOf(Live()["attachments"]).OfType<JsonObject>().All(a => a.StrOr("name") == "budget.pdf"), "and the refused file is not stored");

            // Dropping files on the task goes through the same path.
            Wait(view.AttachFilesAsync([Picked(small)])); Pump(4);
            Check(Row.ListOf(Live()["attachments"]).Count == 3, "files dropped on the task are attached too");
        }
        finally { TaskDetailView.PickAttachments = oldPicker; TaskDetailView.PreviewComments = false; Close(window); }
    }

    /// <summary>A picked file over a path, so the picker seam hands real bytes to the attach code.</summary>
    static PickedFile Picked(string path) => new(System.IO.Path.GetFileName(path), limit => System.Threading.Tasks.Task.FromResult(File.ReadAllBytes(path).Take(limit).ToArray()));

    // ---- 2. Delivery off ----

    static void DeliveryOff()
    {
        TaskDetailView.PreviewComments = true;
        var host = Filled(h => Fixtures.AddPlanning(h));
        var id = DetailFixtures.RichTask(host);
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        try
        {
            host.Settings.Set(AppSettings.RemindersEnabled, true);
            ws.OpenTask(id); Pump(10);
            var view = ws.PopoverEditor!;
            Check(Texts(view).Any(t => t.Contains("reminders")), "the Reminder row counts the task's reminders");
            Check(!Texts(view).Contains("Delivery off"), "no Delivery off badge while reminders are on");
            host.Settings.Set(AppSettings.RemindersEnabled, false); Pump(10);
            Check(Texts(view).Contains("Delivery off"), "turning reminders off in Settings shows Delivery off on the Reminder row at once");
            var badge = All<StackPanel>(view).FirstOrDefault(p => p.Children.OfType<TextBlock>().Any(t => t.Text == "Delivery off"));
            Check(badge is not null && ToolTip.GetTip(badge) as string == "Reminders are off on this PC. Turn on delivery in Settings > Reminders.", "with the tooltip that says where to turn it on");
            host.Settings.Set(AppSettings.RemindersEnabled, true); Pump(10);
            Check(!Texts(view).Contains("Delivery off"), "turning them back on removes the badge");
        }
        finally { host.Settings.Set(AppSettings.RemindersEnabled, true); TaskDetailView.PreviewComments = false; Close(window); }
    }

    // ---- 3. Track as habit in the Repeat editor ----

    static void HabitInRepeat()
    {
        var host = Filled(Fixtures.AddDaily);
        var task = Task(host, "Stretch for ten minutes")!;
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        try
        {
            ws.OpenTask(task.Id()); Pump(10);
            var view = ws.PopoverEditor!;
            Check(DailyServices.HabitTracked(host, host.Find("tasks", task.Id())!) == true, "(the fixture task is a tracked habit)");
            Mouse(view.RowButton("repeat")!);
            Check(Until(() => view.OpenPicker == "repeat"), "clicking the Repeat row opens the repeat editor");
            ToggleSwitch? Track() => All<ToggleSwitch>(view.PickerContent!).FirstOrDefault(s => s.Name == "TrackHabit");
            Check(Track() is { IsChecked: true }, "the Repeat editor has a Track as habit switch, on for a tracked habit");
            Check(HasText(view.PickerContent!, "Shows streaks and a history in Habits."), "with the Mac's explanation under it");
            Track()!.IsChecked = false; Pump(10);
            Check(Until(() => DailyServices.HabitTracked(host, host.Find("tasks", task.Id())!) == false), "switching it off stops tracking the habit");
            Check(Track() is { IsChecked: false }, "and the switch shows off");
            var toasts = new List<string>(); var oldToast = Shell.Toast; Shell.Toast = t => toasts.Add(t);
            Track()!.IsChecked = true; Pump(10);
            Pump(20); Shell.Toast = oldToast;
            Check(Until(() => DailyServices.HabitTracked(host, host.Find("tasks", task.Id())!) == true), "switching it on tracks it again (" + DailyServices.HabitTracked(host, host.Find("tasks", task.Id())!) + ", switch " + Track()?.IsChecked + ", toasts " + string.Join("|", toasts) + ")");

            // A task that does not repeat shows no habit switch.
            var plain = Fresh(host, "Not a habit");
            ws.ClosePopover(); Pump(4);
            ws.OpenTask(plain); Pump(10);
            var v2 = ws.PopoverEditor!;
            ClickMenu(v2.RowButton("add")!, "Repeat"); Pump(8);
            Check(v2.PickerContent is not null && All<ToggleSwitch>(v2.PickerContent).All(s => s.Name != "TrackHabit"), "a task that does not repeat has no Track as habit switch");
        }
        finally { Close(window); }
    }

    // ---- 4. The composer's more menu ----

    static void ComposerMore()
    {
        var host = Filled(Fixtures.AddPlanning);
        QuickAddWindow.Open(); Pump(6);
        var window = QuickAddWindow.Current!;
        var box = window.FindControl<TextBox>("Box")!;
        var chips = window.Composer;
        try
        {
            Type(box, "Write the launch note");
            Check(chips.MoreButton is not null && chips.MoreButton.IsVisible, "the composer has a more button after its chips");
            Mouse(chips.MoreButton!);
            Check(Until(() => chips.MoreMenu is not null), "a real click on it opens the more menu");
            var menu = chips.MoreMenu!;
            var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
            Check(new[] { "Reminder", "Deadline", "Estimate", "Repeat", "Brain dump…" }.All(headers.Contains), "it offers reminder, deadline, estimate, repeat and brain dump (" + string.Join(", ", headers) + ")");

            // Estimate: starts at 30 minutes (the Mac's start) with a chip and its picker open.
            ClickItem(menu, "Estimate");
            Check(chips.State.Manual["duration_minutes"]?.GetValue<int>() == 30, "Estimate sets 30 minutes to start");
            var estimate = chips.Chips.FirstOrDefault(c => c.Kind == "estimate");
            Check(estimate is { IsSet: true, Text: "30m" }, "an estimate chip appears (" + estimate?.Text + ")");
            Check(Until(() => chips.PickerIsOpen && chips.PickerBody is not null && HasText(chips.PickerBody, "Time estimate")), "and its picker opens on it");
            var minutes = All<NumericUpDown>(chips.PickerBody!).First();
            minutes.Value = 45; Pump(6);
            Check(chips.State.Manual["duration_minutes"]?.GetValue<int>() == 45 && chips.Chips.Any(c => c.Kind == "estimate" && c.Text == "45m"), "changing the minutes updates the chip");
            Press(window, Key.Escape); Pump(4);
            Check(window.IsVisible, "(closing the picker keeps the composer open)");

            // The "x" on the chip takes it back.
            var x = All<Button>(window).FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "decline-estimate");
            Check(x is not null, "the estimate chip has an x (" + string.Join(",", All<Button>(window).Select(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b))) + "; chips " + string.Join(",", chips.Chips.Select(c => c.Id)) + "; picker " + chips.PickerIsOpen + ")");
            Mouse(x!);
            Check(!chips.State.Manual.ContainsKey("duration_minutes") && !chips.Chips.Any(c => c.Kind == "estimate"), "the x on the estimate chip clears it");

            // Deadline.
            Mouse(chips.MoreButton!);
            Check(Until(() => chips.MoreMenu is not null), "the menu opens again");
            ClickItem(chips.MoreMenu!, "Deadline");
            Check(chips.State.Manual["deadline_date"]?.GetValue<string>() == Wire.Day(host.Today), "Deadline sets today to start");
            Check(chips.Chips.FirstOrDefault(c => c.Kind == "deadline") is { Text: "Deadline Today" }, "a deadline chip appears");
            Check(Until(() => chips.PickerIsOpen && HasText(chips.PickerBody!, "Must be done by")), "and the deadline picker opens");
            var calendar = All<Calendar>(chips.PickerBody!).First();
            calendar.SelectedDate = host.Today.AddDays(5).ToDateTime(TimeOnly.MinValue); Pump(6);
            Check(chips.State.Manual["deadline_date"]?.GetValue<string>() == Wire.Day(host.Today.AddDays(5)), "picking a day in the calendar sets the deadline");
            Check(Until(() => !chips.PickerIsOpen), "and closes the picker");
            Mouse(chips.MoreButton!);
            Check(Until(() => chips.MoreMenu is not null) && Item(chips.MoreMenu!, "Deadline") is null && Item(chips.MoreMenu!, "Estimate") is not null, "a deadline already set is not offered again");
            chips.MoreMenu!.Hide(); Pump(4);

            // Repeat.
            Mouse(chips.MoreButton!);
            Check(Until(() => chips.MoreMenu is not null), "the menu opens a third time");
            ClickItem(chips.MoreMenu!, "Repeat");
            Check(Until(() => chips.PickerIsOpen && chips.PickerBody is not null && HasText(chips.PickerBody, "Repeat task")), "Repeat opens the repeat editor");
            var repeat = All<ToggleSwitch>(chips.PickerBody!).First();
            repeat.IsChecked = true; Pump(8);
            Check(chips.State.Manual["is_recurring"]?.GetValue<bool>() == true && chips.State.Manual["recurrence_pattern"] is JsonObject, "switching Repeat task on picks a rule for the new task");
            Check(chips.Chips.FirstOrDefault(c => c.Kind == "date") is { IsSet: true } d && d.Text.Contains("repeats"), "the date chip says it repeats (" + chips.Chips.First(c => c.Kind == "date").Text + ")");
            Check(chips.PickerBody is not null && HasText(chips.PickerBody, "Frequency"), "and the editor shows the frequency");
            Press(window, Key.Escape); Pump(4);

            // The task is added with all of it.
            var task = Wait(TaskActions.Current.AddAsync("Write the launch note", chips.Task, chips.Disabled));
            Check(task is not null && task.Bool("is_recurring") && Row.DurationMinutes(task) is null && task.StrOr("deadline_date") == Wire.Day(host.Today.AddDays(5)), "the new task carries the picked deadline and repeat");
        }
        finally { Close(window); }
    }

    // ---- 5. Brain dump from the composer ----

    static void BrainDump()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        var home = Project(host, "Home")!.Id();
        try
        {
            // The pop-up composer.
            QuickAddWindow.Open(); Pump(6);
            var quick = QuickAddWindow.Current!;
            var box = quick.FindControl<TextBox>("Box")!;
            Type(box, "Call Anna tomorrow #Home");
            box.Focus(); Pump(2);
            Press(quick, Key.B, KeyModifiers.Control | KeyModifiers.Shift);
            Check(Until(() => OpenDialogs().Any(w => FindBrainDump(w) is not null)), "Ctrl+Shift+B in quick add opens the Brain dump");
            var dump = OpenDialogs().Select(FindBrainDump).First(b => b is not null)!;
            Check(All<TextBox>(dump).Any(t => (t.Text ?? "").Contains("Call Anna tomorrow #Home")), "with the typed text already in it");
            Check(!QuickAddWindow.IsOpen, "and the quick-add window has closed");
            Check(dump.Destination == "Home", "and it sorts into the composer's project (" + dump.Destination + ")");
            CloseDialogs(); Pump(4);
            QuickAddWindow.ResetDrafts();

            // The more menu entry on the inline card, with a real click.
            ws.NewTask(); Pump(6);
            var capture = ws.FindControl<TextBox>("CaptureBox")!;
            Type(capture, "Water the plants every monday");
            var chips = ws.CaptureComposer;
            Mouse(chips.MoreButton!);
            Check(Until(() => chips.MoreMenu is not null), "the inline composer's more menu opens");
            ClickItem(chips.MoreMenu!, "Brain dump");
            Check(Until(() => OpenDialogs().Any(w => FindBrainDump(w) is not null)), "Brain dump in the more menu opens the Brain dump");
            Check(All<TextBox>(OpenDialogs().Select(FindBrainDump).First(b => b is not null)!).Any(t => (t.Text ?? "").Contains("Water the plants")), "with the draft text");
            _ = home;
        }
        finally { CloseDialogs(); QuickAddWindow.ResetDrafts(); Close(window); }
    }

    /// <summary>Whether text is on screen (every parent visible too).</summary>
    static bool Showing(Visual root, string needle) => All<TextBlock>(root).Any(t => t.IsEffectivelyVisible && (t.Text ?? "").Contains(needle));

    static Views.Rituals.BrainDumpView? FindBrainDump(Window w) => First<Views.Rituals.BrainDumpView>(w);

    // ---- 6. Tray Settings ----

    static void Tray()
    {
        var host = Filled(Fixtures.AddPlanning);
        var opened = 0;
        Platform.TrayController? tray = null;
        try { tray = new Platform.TrayController(host, () => { }, () => { }, () => { }, () => opened++); }
        catch (Exception e) { Check(false, "the tray controller could be built headless: " + e.Message); return; }
        try
        {
            var items = tray.Menu!.Items.OfType<NativeMenuItem>().Select(i => i.Header).ToList();
            Check(items.Contains("Settings…"), "the tray menu has Settings… (" + string.Join(" | ", items) + ")");
            var at = items.IndexOf("Settings…");
            Check(at > items.IndexOf("Sync now") && at < items.IndexOf("Quit Taskfold"), "between Sync now and Quit");
            var settings = tray.Menu.Items.OfType<NativeMenuItem>().First(i => i.Header == "Settings…");
            var all = typeof(NativeMenuItem).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public).Select(m => m.Name).Where(n => n.Contains("Click") || n.Contains("Raise") || n.Contains("Invoke")).ToList();
            var raise = typeof(NativeMenuItem).GetMethod("Avalonia.Controls.INativeMenuItemExporterEventsImplBridge.RaiseClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Check(raise is not null, "(the menu item can be clicked: " + string.Join(",", all) + ")");
            raise?.Invoke(settings, null);
            Check(opened == 1, "clicking it runs the settings action");
        }
        finally { tray.Dispose(); }
    }

    // ---- 7. Focus chooser ----

    static void Focus()
    {
        var host = Filled(Fixtures.AddDaily);
        FocusService.Clock = () => DateTimeOffset.Now;
        FocusService.Instance.Attach(host);
        var focus = FocusService.Instance;
        var open = host.Rows("tasks").Where(t => !Row.Completed(t) && Row.MayComplete(t)).ToList();
        var first = open[0]; var second = open.First(t => t.Id() != first.Id());
        var sheet = new FocusSheet(first.Id());
        var window = Show(sheet, 480, 720);
        try
        {
            var search = First<TextBox>(sheet, t => t.Name == "FocusTaskSearch")!;
            var list = First<ListBox>(sheet, t => t.Name == "FocusTaskChoices")!;
            var all = list.ItemCount;
            Check(all >= 3 && (list.SelectedItem as FocusTaskChoice)?.Id == first.Id(), "the chooser lists the open tasks with the asked one selected (" + all + ")");

            // Real typing narrows the list.
            search.Focus(); Pump(2);
            var word = second.StrOr("title").Split(' ')[0];
            window.KeyTextInput(word); Pump(6);
            var narrowed = list.Items.OfType<FocusTaskChoice>().ToList();
            Check(narrowed.Count > 0 && narrowed.Count < all && narrowed.All(c => FocusTaskCatalog.Fold(c.Title + " " + c.Context).Contains(FocusTaskCatalog.Fold(word))), "typing in the search box narrows the list to matching tasks (" + word + ": " + narrowed.Count + "/" + all + ")");
            window.KeyTextInput("zzzqq"); Pump(6);
            Check(list.ItemCount == 0 && HasText(sheet, "No matching tasks"), "a search with no match says so");
            search.Text = ""; Pump(6);
            Check(list.ItemCount == all, "clearing the search brings the whole list back");

            // Choose by keyboard: Down moves the selection.
            var before = (list.SelectedItem as FocusTaskChoice)!.Id;
            search.Focus(); Pump(2);
            Press(window, Key.Down);
            Check((list.SelectedItem as FocusTaskChoice)!.Id != before, "Down in the search box moves the selection");
            // Pick the second task by clicking its row.
            list.SelectedItem = list.Items.OfType<FocusTaskChoice>().First(c => c.Id == second.Id()); Pump(4);

            // No session running: Start begins at once.
            Wait(focus.FinishAsync()); Pump(4);
            Check(focus.Active is null && focus.Cycle is null, "(no session is running to begin with: " + focus.Session?.Status + ")");
            var startButton = ButtonNamed(sheet, "Start focus")!;
            Mouse(startButton);
            Check(Until(() => focus.Active?.TaskId == second.Id()), "with no session running, Start begins at once on the chosen task (button " + FirstText(startButton) + " at " + startButton.Bounds + " in " + window.Bounds + "; replace shown " + Showing(sheet, "Replace the current session?") + "; selected " + (list.SelectedItem as FocusTaskChoice)?.Title + "; active " + focus.Active?.TaskId + ")");
            Check(OpenDialogs().Count == 0, "(no confirmation was asked)");
            sheet = new FocusSheet(first.Id());
            Close(window);
            window = Show(sheet, 480, 720);

            // A session is running: asks before replacing it.
            Mouse(ButtonNamed(sheet, "Start focus")!);
            Check(Showing(sheet, "Replace the current session?") && Showing(sheet, "The current timer will be replaced. Your task stays unchanged."), "starting over a running session asks Replace the current session?");
            Check(focus.Active?.TaskId == second.Id(), "and the running session is untouched until it is confirmed");
            Mouse(ButtonNamed(sheet, "Cancel")!);
            Check(!Showing(sheet, "Replace the current session?") && focus.Active?.TaskId == second.Id(), "Cancel keeps the running session");
            Mouse(ButtonNamed(sheet, "Start focus")!);
            Mouse(ButtonNamed(sheet, "Start new session")!);
            Check(Until(() => focus.Active?.TaskId == first.Id()), "Start new session replaces it with the chosen task");

            // An open Focus panel offers the chooser.
            var panel = new FocusPanel(); var pw = Show(panel, 420, 360);
            Check(ButtonNamed(panel, "Start another session…") is not null, "the running timer offers Start another session...");
            Close(pw);
        }
        finally { Wait(focus.FinishAsync()); Close(window); }
    }

    // ---- 8. Team dialogs close ----

    static void TeamDialogs()
    {
        var flags = TeamFeatureFlags.Current;
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = true };

            // Saved team drafts: Done closes the dialog.
            var rig = SavedTeamDraftsRig.Make();
            SavedTeamDraftServices.Override = new SavedTeamDraftsHost(rig.Vault, rig.Service) { Projects = _ => "Event planning", Assignees = _ => "Unassigned" };
            SavedTeamDraftsView.Open(); Pump(8);
            Check(OpenDialogs().Count == 1, "Saved team drafts opens as a dialog");
            if (OpenDialogs().FirstOrDefault() is { } dialog) { Mouse(ButtonNamed(dialog, "Done")!); }
            Check(Until(() => OpenDialogs().Count == 0), "Done closes the Saved team drafts dialog");
            SavedTeamDraftServices.Override = null;

            // Completion review: Later closes it.
            var review = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("unrecorded") };
            TeamCompletionReviewView.Open(review); Pump(8);
            Check(OpenDialogs().Count == 1, "the completion review opens as a dialog");
            if (OpenDialogs().FirstOrDefault() is { } rd) Mouse(ButtonNamed(rd, "Later")!);
            Check(Until(() => OpenDialogs().Count == 0), "Later closes the completion review dialog");

            // Template library > Use in a shared workflow: the workflow dialog's Done closes it.
            var lib = TeamTemplateRig.Make();
            var libWindow = Show(lib.View, 760, 800);
            lib.ClickAndWait("Client onboarding");
            Mouse(TeamTemplateRig.Btn(lib.View, "Use in a shared workflow")!);
            Check(Until(() => OpenDialogs().Count == 1), "Use in a shared workflow opens the workflow dialog");
            if (OpenDialogs().FirstOrDefault() is { } wd) Mouse(ButtonNamed(wd, "Done")!);
            Check(Until(() => OpenDialogs().Count == 0), "Done closes the workflow dialog");
            Close(libWindow);
        }
        finally { TeamFeatureFlags.Current = flags; SavedTeamDraftServices.Override = null; CloseDialogs(); Close(window); }
    }
}
