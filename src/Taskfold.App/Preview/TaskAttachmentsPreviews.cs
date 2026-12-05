using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>An upload service that never leaves the process: publishes, resolves and stops in memory, or holds / loses the reply on demand.</summary>
public sealed class FakeUploadTransport : ITaskFileUploadTransport
{
    public readonly List<(string Action, TaskFileUploadJournal Journal)> Calls = [];
    public bool Hold, Lose;
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public byte[]? LastBytes;

    public async Task<byte[]> ReplyAsync(TaskFileUploadJournal journal, string action, CancellationToken ct)
    {
        Calls.Add((action, journal));
        if (action == "publish") LastBytes = journal.Bytes;
        if (Hold) await Release.Task;
        if (Lose) { Lose = false; throw new System.Net.Http.HttpRequestException("lost"); }
        var state = action == "cancel" ? "cancelled" : "published";
        JsonNode? attachment = state == "published"
            ? new JsonObject { ["id"] = journal.Id, ["storage_object_id"] = "f2f20000-0000-4000-8000-0000000000e1", ["name"] = journal.Name, ["size"] = journal.Intent.ByteCount, ["type"] = journal.Intent.Type, ["sha256"] = journal.Intent.Sha256, ["uploadedAt"] = "2026-12-05T09:30:00Z" }
            : null;
        return Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = new JsonObject { ["protocol"] = 1, ["account"] = journal.Account, ["operation_id"] = journal.Id, ["target"] = journal.Target.ToJson(), ["state"] = state, ["attachment"] = attachment } }.ToJsonString());
    }
}

/// <summary>One panel over scripted ports, with everything it did recorded. Used by the previews and the self tests.</summary>
public sealed class AttachmentsRig
{
    public const string Account = "f2f20000-0000-4000-8000-000000000001", Origin = "https://preview.invalid";
    public static readonly TaskFileTarget Target = new("f2f20000-0000-4000-8000-000000000002", "f2f20000-0000-4000-8000-000000000003", "f2f20000-0000-4000-8000-000000000004", "f2f20000-0000-4000-8000-000000000005");

    public TaskAttachmentsPanel Panel = null!;
    public TaskFileUploadModel? Model;
    public readonly FakeUploadTransport Transport = new();
    public readonly List<(string Name, byte[] Bytes)> Opened = [], Saved = [];
    public int Refreshes;
    public bool FlagOn = true, CancelSave, FailSave, FailDownload;
    public byte[] DownloadBytes = Encoding.UTF8.GetBytes("stored file bytes");
    public JsonObject Row = new();
    public IReadOnlyList<PickedFile> NextPick = [];

    public static JsonObject File(string name, long size, string type, bool stored = true, string tag = "1") => new()
    {
        ["id"] = "f2f20000-0000-4000-8000-0000000000a" + tag,
        ["storage_object_id"] = stored ? "f2f20000-0000-4000-8000-0000000000b" + tag : null,
        ["name"] = name, ["size"] = size, ["type"] = type, ["sha256"] = new string('a', 64), ["uploadedAt"] = "2026-12-01T10:00:00Z",
    };

    public static JsonObject[] SampleFiles() =>
    [
        File("Workshop notes.pdf", 482_113, "application/pdf", true, "1"), File("Site map.png", 1_240_000, "image/png", true, "2"),
        File("Brand assets.zip", 3_900_000, "application/zip", true, "3"), File("Meeting notes.txt", 4_096, "text/plain", true, "4"),
        File("Old brief.docx", 22_000, "application/octet-stream", false, "5"),
    ];

    public static AttachmentsRig Make(bool flagOn = true, bool readOnly = false, JsonObject[]? files = null, Func<AttachmentsRig, Task>? arrange = null)
    {
        var rig = new AttachmentsRig { FlagOn = flagOn };
        rig.Row = new JsonObject
        {
            ["id"] = Target.TaskId, ["task_generation"] = Target.TaskGeneration, ["project_id"] = Target.ProjectId, ["title"] = "Prepare the workshop",
            ["attachments"] = new JsonArray((files ?? []).Select(f => (JsonNode?)f.Clone()).ToArray()),
        };
        var vault = new TaskFileUploadVault(new MemoryTaskFileJournalIO());
        if (!readOnly)
        {
            rig.Model = new TaskFileUploadModel(Account, Origin, Target, vault, rig.Transport, () => true, () => rig.FlagOn, () => { rig.Refreshes++; return System.Threading.Tasks.Task.CompletedTask; });
            rig.Model.LoadAsync().GetAwaiter().GetResult();
        }
        arrange?.Invoke(rig).GetAwaiter().GetResult();
        var seams = new AttachmentsPanelSeams
        {
            Pick = _ => System.Threading.Tasks.Task.FromResult(rig.NextPick),
            Save = (_, name, bytes) => rig.FailSave ? throw new InvalidOperationException("disk") : System.Threading.Tasks.Task.FromResult(!rig.CancelSave && Record(rig.Saved, name, bytes)),
            Open = (name, bytes) => { rig.Opened.Add((name, bytes)); return System.Threading.Tasks.Task.CompletedTask; },
            Download = (_, _) => rig.FailDownload ? throw new BackendException(BackendErrorKind.InvalidRequest, TaskFileUploadJournal.InvalidMessage) : System.Threading.Tasks.Task.FromResult(rig.DownloadBytes),
            Refresh = () => { rig.Refreshes++; return System.Threading.Tasks.Task.CompletedTask; },
            UploadsEnabled = () => rig.FlagOn,
            MayPublish = () => true,
            Model = (_, _, _) => rig.Model,
            Live = _ => rig.Row,
        };
        rig.Panel = new TaskAttachmentsPanel(rig.Row, new AttachmentsAccess(Target, readOnly), seams);
        return rig;
    }

    static bool Record(List<(string, byte[])> list, string name, byte[] bytes) { list.Add((name, bytes)); return true; }

    /// <summary>Waits (briefly, in real time) for a condition while letting posted UI work run.</summary>
    public static bool Until(Func<bool> condition, int ms = 4000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition()) { if (DateTime.UtcNow > end) return false; Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        return true;
    }

    public static PickedFile Picked(string name, byte[] bytes) => new(name, limit => System.Threading.Tasks.Task.FromResult(bytes.Take(limit).ToArray()));
    public static PickedFile Picked(string name, string text) => Picked(name, Encoding.UTF8.GetBytes(text));
}

/// <summary>Preview screens of the task files panel (wired into PreviewScreens by the coordinator).</summary>
public static class TaskAttachmentsPreviews
{
    static void Pump(Window window)
    {
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    static Window Frame(AttachmentsRig rig, double height = 560)
    {
        var body = new StackPanel { Margin = new Avalonia.Thickness(24), Spacing = 10 };
        body.Children.Add(new TextBlock { Text = "Attachments", FontWeight = Avalonia.Media.FontWeight.SemiBold });
        body.Children.Add(rig.Panel);
        var border = new Border { Child = body };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Surface"));
        var w = new Window { Width = 460, Height = height, Content = border, CanResize = false };
        Pump(w);
        return w;
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("task-files-empty", () => Frame(AttachmentsRig.Make(flagOn: true), 360));
        yield return ("task-files-list", () => Frame(AttachmentsRig.Make(flagOn: false, files: AttachmentsRig.SampleFiles()), 420)); // flag off: reading only, no upload controls
        yield return ("task-files-add", () => Frame(AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()), 560));
        yield return ("task-files-queued", () => Frame(AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()[..2], arrange: async r =>
        {
            await r.Model!.ChooseAsync(Encoding.UTF8.GetBytes("Agenda for the workshop"), "Workshop agenda.txt", "text/plain");
        }), 520));
        yield return ("task-files-uploading", () => Frame(AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()[..2], arrange: async r =>
        {
            await r.Model!.ChooseAsync(new byte[2_300_000], "Recording.zip", "application/zip");
            r.Transport.Hold = true; _ = r.Model.ActAsync("publish");
            AttachmentsRig.Until(() => r.Transport.Calls.Count == 1);
        }), 520));
        yield return ("task-files-error", () => Frame(AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()[..2], arrange: async r =>
        {
            await r.Model!.ChooseAsync(new byte[2_300_000], "Recording.zip", "application/zip");
            r.Transport.Lose = true; await r.Model.ActAsync("publish");
        }), 560));
        yield return ("task-files-published", () => Frame(AttachmentsRig.Make(flagOn: true, files: AttachmentsRig.SampleFiles()[..2], arrange: async r =>
        {
            await r.Model!.ChooseAsync(Encoding.UTF8.GetBytes("Agenda for the workshop"), "Workshop agenda.txt", "text/plain");
            await r.Model.ActAsync("publish");
        }), 540));
        yield return ("task-files-readonly", () => Frame(AttachmentsRig.Make(flagOn: true, readOnly: true, files: AttachmentsRig.SampleFiles()), 420));
    }
}
