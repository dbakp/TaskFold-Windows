using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// Files on a task: the list, Open (downloads through the file gateway to a temporary copy and opens it) and Add File (picker, size and type checks,
/// upload, receipt). The gateway only serves team projects, so this is offered only for a task whose project belongs to a team.
/// </summary>
public static class TaskFilesView
{
    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".webp"] = "image/webp",
        [".txt"] = "text/plain", [".zip"] = "application/zip",
    };

    /// <summary>The team a task's project belongs to, or null (private and shared projects have no file storage).</summary>
    public static TaskFileTarget? TargetOf(JsonObject task, AppHost host)
    {
        if (task.Str("project_id") is not { Length: > 0 } pid || host.Find("projects", pid) is not { } project || project.Str("team_id") is not { Length: > 0 } team) return null;
        var target = new TaskFileTarget(team.ToLowerInvariant(), pid.ToLowerInvariant(), task.Id().ToLowerInvariant(), task.StrOr("task_generation").ToLowerInvariant());
        return TaskFileTarget.TryParse(target.ToJson());
    }

    /// <summary>The wording for a file that cannot be attached, or null when it can.</summary>
    public static string? Refusal(string name, long size)
    {
        if (!TaskFileRules.ValidName(name)) return "This file name is not allowed. Rename it and try again.";
        if (!Types.ContainsKey(Path.GetExtension(name))) return "This file type can’t be attached. Allowed: PDF, PNG, JPEG, WebP, text and ZIP files.";
        if (!TaskFileRules.ValidSize(size)) return "Files can be up to 5 MB, and must not be empty.";
        return null;
    }

    public static string TypeOf(string name) => Types.TryGetValue(Path.GetExtension(name), out var t) ? t : "application/octet-stream";

    static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1048576 ? (bytes / 1024.0).ToString("0.#") + " KB" : (bytes / 1048576.0).ToString("0.#") + " MB";

    /// <summary>The dialog body for one task.</summary>
    public static Control Build(JsonObject task, TaskFileTarget target, Action close, Func<Visual, Task<(string Name, byte[] Bytes)?>>? pick = null, Func<string, byte[], Task>? open = null)
    {
        var host = new ContentControl();
        var message = ""; var busy = false; var error = false;
        void Render()
        {
            var live = AppHost.Current.Find("tasks", task.Id()) ?? task;
            var stack = new StackPanel { Margin = new Thickness(24), Spacing = 10 };
            stack.Children.Add(Ui.Text("Files", "inspectorTitle"));
            stack.Children.Add(Ui.Note("Up to 5 MB each: PDF, PNG, JPEG, WebP, text or ZIP. People with access to this project can open them."));
            var rows = (live["attachments"] as JsonArray ?? []).OfType<JsonObject>().Select(a =>
            {
                var name = a.StrOr("name", "File");
                var openBtn = Ui.Action("Open", async () =>
                {
                    busy = true; message = "Downloading…"; error = false; Render();
                    try
                    {
                        var bytes = await CloudServices.Files.DownloadAsync(a, target);
                        await (open ?? DefaultOpen)(name, bytes);
                        message = "";
                    }
                    catch (Exception e) { message = CloudServices.Say(e); error = true; }
                    busy = false; Render();
                }, "primary", !busy);
                return (Control?)Ui.Row(name, a.Long("size") is { } size ? Size(size) : null, openBtn);
            }).ToList();
            stack.Children.Add(rows.Count == 0 ? Ui.Card(Ui.Body(Ui.Note("No files yet."))) : Ui.Card(rows.ToArray()));
            if (message.Length > 0) { var t = Ui.Note(message); if (error) t.Res(TextBlock.ForegroundProperty, "Danger"); stack.Children.Add(t); }
            var add = Ui.Action(busy ? "Working…" : "Add File…", async () =>
            {
                var chosen = await (pick ?? PickFile)(host);
                if (chosen is not { } file) return;
                if (Refusal(file.Name, file.Bytes.Length) is { } refusal) { message = refusal; error = true; Render(); return; }
                busy = true; message = "Uploading…"; error = false; Render();
                try
                {
                    var intent = TaskFileIntent.Create(target, file.Bytes, file.Name, TypeOf(file.Name));
                    var receipt = await CloudServices.Files.PublishAsync(intent, file.Bytes);
                    message = receipt.Phase == TaskFilePhase.Published ? "Added “" + file.Name + "”. It shows on the task after the next sync." : "The file is still being saved. Check again in a moment.";
                    if (receipt.Phase == TaskFilePhase.Published) AppHost.Current.SyncNow();
                }
                catch (Exception e) { message = CloudServices.Say(e); error = true; }
                busy = false; Render();
            }, "primary", !busy);
            stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("Done", close), add } });
            host.Content = stack;
        }
        Render();
        return host;
    }

    static async Task<(string Name, byte[] Bytes)?> PickFile(Visual anchor)
    {
        if (TopLevel.GetTopLevel(anchor) is not { } top) return null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add a file", AllowMultiple = false });
        if (files.Count == 0) return null;
        await using var stream = await files[0].OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return (files[0].Name, memory.ToArray());
    }

    static async Task DefaultOpen(string name, byte[] bytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Taskfold-files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()));
        await File.WriteAllBytesAsync(path, bytes);
        if (Shell.Window is { } window && await window.StorageProvider.TryGetFileFromPathAsync(path) is { } file) await window.Launcher.LaunchFileAsync(file);
    }

    /// <summary>Opens the dialog over the main window.</summary>
    public static Task ShowAsync(JsonObject task, TaskFileTarget target)
    {
        var window = Dialogs.Make("Files", new Border(), 520);
        window.Content = Build(task, target, window.Close);
        return Dialogs.ShowAsync(window);
    }
}
