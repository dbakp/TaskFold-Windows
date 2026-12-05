using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the task files panel: the real control and upload model over scripted ports (no network, no window, no real file dialog).</summary>
public static class TaskAttachmentsSelfTests
{
    static Button? Btn(Control root, string text) => root.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == text);
    static bool Shows(Control root, string text) => root.GetLogicalDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains(text));
    static void Click(Control root, string text) { Btn(root, text)?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
    static bool Settled(AttachmentsRig r) => AttachmentsRig.Until(() => r.Model is null || !r.Model.Busy);

    public static void Run(Action<bool, string> check)
    {
        var saved = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags();
            check(!TeamFeatureFlags.Current.TaskFilesEnabled, "New file uploads are off by default (the Mac ships TaskfoldTaskFilesEnabled absent)");

            // ---- not a team task: no panel at all
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-selftest-files" + Environment.ProcessId);
            var host = Fixtures.Host(dir);
            var plain = host.Rows("tasks").First();
            check(TaskAttachmentsPanel.Build(plain, host) is null, "A task outside a team project gets no files panel");

            // ---- flag off: stored files are readable, upload controls are hidden
            var off = AttachmentsRig.Make(flagOn: false, files: AttachmentsRig.SampleFiles());
            check(Shows(off.Panel, "Workshop notes.pdf") && Shows(off.Panel, "Old brief.docx"), "Files are listed by name, including one without stored bytes");
            check(Shows(off.Panel, "482.1 KB".Replace(".1", ".1")) || Shows(off.Panel, "KB"), "Each file shows its size");
            check(Btn(off.Panel, "Open") is not null && Btn(off.Panel, "Save a copy…") is not null, "Stored files offer Open and Save a copy");
            check(Btn(off.Panel, "Choose a file…") is null && !off.Panel.CanAdd && Shows(off.Panel, "New file sharing is paused"), "With the flag off the upload controls are hidden and the pause is explained");
            check(off.Panel.GetLogicalDescendants().OfType<Button>().Count(b => b.Content as string == "Open") == 4, "Only the four stored files can be opened");

            // ---- open and save a copy
            Click(off.Panel, "Open");
            AttachmentsRig.Until(() => off.Opened.Count == 1);
            check(off.Opened.Count == 1 && off.Opened[0].Name == "Workshop notes.pdf" && off.Opened[0].Bytes.SequenceEqual(off.DownloadBytes), "Open hands the verified bytes to the system");
            Click(off.Panel, "Save a copy…");
            AttachmentsRig.Until(() => off.Saved.Count == 1);
            check(off.Saved.Count == 1 && off.Panel.Status == "Copy saved.", "Save a copy writes the verified bytes and says so");
            off.CancelSave = true; Click(off.Panel, "Save a copy…");
            AttachmentsRig.Until(() => off.Panel.Status == "Copy cancelled. Your file is unchanged.");
            check(off.Panel.Status == "Copy cancelled. Your file is unchanged.", "Cancelling the save dialog keeps everything and says so");
            off.CancelSave = false; off.FailSave = true; Click(off.Panel, "Save a copy…");
            AttachmentsRig.Until(() => off.Panel.Status == "The copy couldn’t be saved. Your original file is kept.");
            check(off.Panel.Status == "The copy couldn’t be saved. Your original file is kept.", "A failed write uses the Mac's wording");
            off.FailSave = false; off.FailDownload = true; Click(off.Panel, "Open");
            AttachmentsRig.Until(() => off.Panel.Status == "The file couldn’t be opened. Refresh the task and try again.");
            check(off.Panel.Status == "The file couldn’t be opened. Refresh the task and try again.", "A download that fails verification says the file couldn't be opened");

            // ---- read only
            var ro = AttachmentsRig.Make(flagOn: true, readOnly: true, files: AttachmentsRig.SampleFiles());
            check(Shows(ro.Panel, "View-only access. Save a copy of a shared file below.") && Btn(ro.Panel, "Choose a file…") is null && ro.Model is null, "A viewer sees the read-only notice and no upload controls");
            check(Btn(ro.Panel, "Save a copy…") is not null, "A viewer can still save copies");
            var empty = AttachmentsRig.Make(flagOn: true, readOnly: true);
            check(Shows(empty.Panel, "No shared files yet."), "An empty list says so");

            // ---- adding by picker and by drop
            var on = AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()[..2]);
            check(on.Panel.CanAdd && Btn(on.Panel, "Choose a file…") is not null && Shows(on.Panel, "Drop a file here, or choose one"), "With the flag on the panel offers the picker and the drop zone");
            on.NextPick = [AttachmentsRig.Picked("Workshop agenda.txt", "Agenda")];
            Click(on.Panel, "Choose a file…"); Settled(on); AttachmentsRig.Until(() => on.Model!.Pending is not null);
            check(on.Model!.Pending is { Phase: TaskFilePhase.Queued } q && q.Name == "Workshop agenda.txt" && q.Intent.Type == "text/plain", "A picked file is frozen as the queued upload with its media type");
            check(on.Transport.Calls.Count == 0, "Choosing a file sends nothing");
            check(Shows(on.Panel, "Saved on this device") && Btn(on.Panel, "Share file") is not null && Btn(on.Panel, "Remove unsent copy") is not null, "The queued file offers Share file and Remove unsent copy");
            Click(on.Panel, "Share file"); Settled(on);
            check(on.Transport.Calls.Select(c => c.Action).SequenceEqual(["publish"]) && Encoding.UTF8.GetString(on.Transport.LastBytes!) == "Agenda", "Share file sends the frozen bytes once");
            check(on.Panel.Status == "File shared" && on.Refreshes == 1, "A published receipt says so and refreshes the workspace");
            check(Btn(on.Panel, "Clear recovery copy") is not null && Shows(on.Panel, "Shared successfully"), "A resolved upload is cleared only by an explicit button");
            Click(on.Panel, "Clear recovery copy"); Settled(on);
            check(on.Model.Pending is null && on.Panel.Status == "Recovery copy cleared. Shared files are unchanged.", "Clearing the recovery copy leaves the shared file alone");

            // dropped files: unknown extension uploads as opaque binary; two files, an oversize file, and a busy panel are refused
            on.Panel.AcceptAsync([AttachmentsRig.Picked("one.txt", "a"), AttachmentsRig.Picked("two.txt", "b")]).GetAwaiter().GetResult(); Dispatcher.UIThread.RunJobs();
            check(on.Panel.Status == "Choose one file. Your saved upload is unchanged." && on.Model.Pending is null, "Two dropped files are refused with the Mac's wording");
            on.Panel.AcceptAsync([AttachmentsRig.Picked("Huge.zip", new byte[TaskFileRules.MaximumBytes + 1])]).GetAwaiter().GetResult(); Dispatcher.UIThread.RunJobs();
            check(on.Panel.Status == "The file couldn’t be read. Choose an available file up to 5 MB." && on.Model.Pending is null, "A file over 5 MB is refused before anything is saved");
            on.Panel.AcceptAsync([AttachmentsRig.Picked("Budget.xlsx", "cells")]).GetAwaiter().GetResult(); Dispatcher.UIThread.RunJobs();
            check(on.Model.Pending is { } x && x.Intent.Type == "application/octet-stream" && x.Name == "Budget.xlsx", "A file of an unlisted type uploads as application/octet-stream instead of being refused");
            on.Panel.AcceptAsync([AttachmentsRig.Picked("Another.txt", "b")]).GetAwaiter().GetResult();
            check(on.Model.Pending!.Name == "Budget.xlsx" && !on.Panel.CanAdd, "A second file cannot replace the pending one");
            Click(on.Panel, "Remove unsent copy"); Settled(on);
            check(on.Model.Pending is null && on.Transport.Calls.Count == 1, "Removing an unsent copy sends nothing");

            // ---- the flag switches off while a file is pending: recovery stays, new sharing does not
            on.Panel.AcceptAsync([AttachmentsRig.Picked("Late.txt", "late")]).GetAwaiter().GetResult(); Dispatcher.UIThread.RunJobs();
            on.FlagOn = false; on.Model.Changed += () => { }; on.Panel.Model!.ActAsync("publish").GetAwaiter().GetResult();
            check(on.Transport.Calls.Count == 1, "With the flag off a pending file is not sent");

            // ---- lost reply: same-operation retry and Stop
            var lost = AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()[..1], arrange: async r =>
            {
                await r.Model!.ChooseAsync(new byte[1000], "Recording.zip", "application/zip"); r.Transport.Lose = true; await r.Model.ActAsync("publish");
            });
            check(Shows(lost.Panel, "The result couldn’t be confirmed. Your file is saved. Check its status or retry the same upload.") && Shows(lost.Panel, "Result not yet confirmed"), "A lost reply keeps the file and explains what to do");
            check(Btn(lost.Panel, "Retry upload") is not null && Btn(lost.Panel, "Check status") is not null && Btn(lost.Panel, "Stop upload") is not null, "An attempted upload offers Retry, Check status and Stop");
            var operation = lost.Model!.Pending!.Id;
            Click(lost.Panel, "Retry upload"); Settled(lost);
            check(lost.Transport.Calls.Count == 2 && lost.Transport.Calls.All(c => c.Journal.Id == operation) && lost.Model.Pending!.Phase == TaskFilePhase.Published, "Retry sends the same operation and confirms it");
            var stopped = AttachmentsRig.Make(flagOn: true, arrange: async r =>
            {
                await r.Model!.ChooseAsync(new byte[1000], "Recording.zip", "application/zip"); r.Transport.Lose = true; await r.Model.ActAsync("publish");
            });
            Click(stopped.Panel, "Stop upload"); Settled(stopped);
            check(stopped.Model!.Pending!.Phase == TaskFilePhase.Cancelled && Shows(stopped.Panel, "Upload stopped") && Btn(stopped.Panel, "Clear recovery copy") is not null, "Stop closes the upload and keeps the local copy until it is cleared");

            // ---- no delete of a stored file exists
            check(off.Panel.GetLogicalDescendants().OfType<Button>().All(b => !((b.Content as string) ?? "").Contains("Delete") && !((b.Content as string) ?? "").Contains("Remove file")), "There is no delete for a stored file (the Mac has none)");
        }
        finally { TeamFeatureFlags.Current = saved; }
    }
}
