using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>A file the user picked or dropped. <see cref="Read"/> returns at most the asked number of bytes (so an oversized file is noticed without loading it all).</summary>
public sealed record PickedFile(string Name, Func<int, Task<byte[]>> Read)
{
    /// <summary>A picked or dropped storage file.</summary>
    public static PickedFile Of(IStorageFile file) => new(file.Name, async limit =>
    {
        await using var stream = await file.OpenReadAsync();
        using var memory = new MemoryStream();
        var chunk = new byte[65536]; int read;
        while (memory.Length < limit && (read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit - memory.Length)))) > 0) memory.Write(chunk, 0, read);
        return memory.ToArray();
    });
}

/// <summary>The platform and service ports of <see cref="TaskAttachmentsPanel"/>; previews and self tests replace them.</summary>
public sealed class AttachmentsPanelSeams
{
    /// <summary>Shows the file picker (one file).</summary>
    public Func<Visual, Task<IReadOnlyList<PickedFile>>> Pick { get; init; } = DefaultPick;
    /// <summary>Asks where to save a copy and writes it. True when saved, false when the user cancelled; throws when the copy could not be written.</summary>
    public Func<Visual, string, byte[], Task<bool>> Save { get; init; } = DefaultSave;
    /// <summary>Opens a verified temporary copy with the system.</summary>
    public Func<string, byte[], Task> Open { get; init; } = DefaultOpen;
    /// <summary>Downloads and verifies a stored file (size and SHA-256 against its attachment record).</summary>
    public Func<JsonObject, TaskFileTarget, Task<byte[]>> Download { get; init; } = (a, t) => CloudServices.Files.DownloadAsync(a, t);
    /// <summary>Refreshes the workspace after a confirmed publication.</summary>
    public Func<Task> Refresh { get; init; } = () => { AppHost.Current?.SyncNow(); return Task.CompletedTask; };
    /// <summary>The Mac's TaskfoldTaskFilesEnabled switch: new uploads are off by default.</summary>
    public Func<bool> UploadsEnabled { get; init; } = () => TeamFeatureFlags.Current.TaskFilesEnabled;
    /// <summary>The Mac's online, not syncing, nothing queued condition for starting or sending an upload.</summary>
    public Func<bool> MayPublish { get; init; } = () => AppHost.Current is { } h && h.SyncState.Status == SyncStatus.Idle && h.SyncState.PendingCount == 0;
    /// <summary>The upload model for a task (null: no upload recovery available, such as signed out). Defaults to <see cref="TaskAttachmentsPanel.DefaultModel"/>.</summary>
    public Func<JsonObject, TaskFileTarget, Func<Task>, TaskFileUploadModel?> Model { get; init; } = TaskAttachmentsPanel.DefaultModel;
    /// <summary>The live task row (so the list follows sync).</summary>
    public Func<string, JsonObject?>? Live { get; init; }

    static async Task<IReadOnlyList<PickedFile>> DefaultPick(Visual anchor)
    {
        if (TopLevel.GetTopLevel(anchor) is not { } top) return [];
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a file", AllowMultiple = false });
        return files.Select(PickedFile.Of).ToList();
    }

    static async Task<bool> DefaultSave(Visual anchor, string name, byte[] bytes)
    {
        if (TopLevel.GetTopLevel(anchor) is not { } top) throw new InvalidOperationException("No window.");
        var target = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save a copy", SuggestedFileName = name, ShowOverwritePrompt = true });
        if (target is null) return false;
        await using var stream = await target.OpenWriteAsync();
        stream.SetLength(0);
        await stream.WriteAsync(bytes);
        return true;
    }

    static async Task DefaultOpen(string name, byte[] bytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Taskfold-files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, new string(Path.GetFileName(name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()));
        await File.WriteAllBytesAsync(path, bytes);
        if (Shell.Window is { } window && await window.StorageProvider.TryGetFileFromPathAsync(path) is { } file) await window.Launcher.LaunchFileAsync(file);
    }
}

/// <summary>What the signed-in account may do with a team task's files.</summary>
public sealed record AttachmentsAccess(TaskFileTarget Target, bool ReadOnly);

/// <summary>
/// The files of a team-project task (the Mac's shared files sheet as one self-contained control): the stored files with Open and save-a-copy
/// (verified size and SHA-256), Add by picker or by dropping a file onto the panel, and the encrypted-journal upload with status, same-operation
/// retry, Stop and explicit recovery clearing. New uploads are hidden while <see cref="TeamFeatureFlags.TaskFilesEnabled"/> is off (the Mac default),
/// reading stays available; viewers get the read-only notice. There is no delete of a stored file: the Mac has none either.
/// </summary>
public sealed class TaskAttachmentsPanel : ContentControl
{
    static readonly Dictionary<string, TaskFileUploadModel> Models = [];

    readonly JsonObject _task;
    readonly AttachmentsAccess _access;
    readonly AttachmentsPanelSeams _seams;
    readonly TaskFileUploadModel? _model;
    string? _local; bool _localError;
    bool _downloading, _dragging;
    string? _copyStatus;

    /// <summary>The panel for a team task, or null when the task is not in a team project (private and shared projects have no file storage).</summary>
    public static TaskAttachmentsPanel? Build(JsonObject task, AppHost host, AttachmentsPanelSeams? seams = null)
        => Access(task, host) is { } access ? new TaskAttachmentsPanel(task, access, seams ?? new AttachmentsPanelSeams()) : null;

    /// <summary>A panel for an already-resolved target (previews and tests).</summary>
    public TaskAttachmentsPanel(JsonObject task, AttachmentsAccess access, AttachmentsPanelSeams seams)
    {
        _task = task; _access = access; _seams = seams;
        _model = access.ReadOnly ? null : seams.Model(task, access.Target, seams.Refresh);
        if (_model is not null) _model.Changed += OnModelChanged;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { _dragging = false; Render(); });
        AddHandler(DragDrop.DropEvent, OnDrop);
        Render();
    }

    /// <summary>Whether this panel can take a new file now (flag on, writable, recovery loaded and empty, nothing syncing).</summary>
    public bool CanAdd => _model is { } m && !_access.ReadOnly && _seams.UploadsEnabled() && m.Loaded && !m.Busy && !m.NeedsRefresh && m.Pending is null && !_downloading && _seams.MayPublish();

    /// <summary>The upload state machine (null when read only).</summary>
    public TaskFileUploadModel? Model => _model;
    /// <summary>The last local status line (copy saved, file refused).</summary>
    public string? Status => _local ?? _copyStatus ?? _model?.Message;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_model is { Loaded: false, Busy: false }) _ = _model.LoadAsync();
    }

    void OnModelChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(Render);

    // ---- resolving the task

    /// <summary>
    /// The task's file target and whether it is read only, from the live workspace boundary (role: viewer is read only; manager and editor write) and the
    /// Mac's read admission. Null for a task outside a team project. Without a boundary the project's team id still gives read access.
    /// </summary>
    public static AttachmentsAccess? Access(JsonObject task, AppHost host)
    {
        if (host.Mode != AccountMode.Cloud) return null;
        var boundary = host.Engine?.Boundary;
        if (boundary is not null && boundary.IsTeamProject(task.Str("project_id")))
        {
            var grants = boundary.TeamProjects.ToDictionary(p => p.Id, p => new TaskFileGrant(p.Id, p.TeamId!, p.Role));
            try
            {
                var target = TaskFileReadAdmission.Target(host.UserId.ToLowerInvariant(), task, host.Rows("projects").ToList(), boundary.Account.Equals(host.UserId, StringComparison.OrdinalIgnoreCase),
                    grants, host.Rows("tasks").Select(t => t.Id()).ToHashSet(), TeamFeatureFlags.Current.TeamsEnabled);
                var role = boundary.Projects[task.StrOr("project_id")];
                return new AttachmentsAccess(target, role.Role == "viewer" || role.Archived);
            }
            catch (BackendException) { return null; }
        }
        return TaskFilesView.TargetOf(task, host) is { } fallback ? new AttachmentsAccess(fallback, true) : null;
    }

    /// <summary>The cached upload model of a task: one per account, origin and task, over the shared encrypted journal.</summary>
    public static TaskFileUploadModel? DefaultModel(JsonObject task, TaskFileTarget target, Func<Task> refresh)
    {
        var host = AppHost.Current;
        if (host is null || host.Mode != AccountMode.Cloud || !CloudServices.Available) return null;
        try
        {
            var account = host.UserId.ToLowerInvariant(); var origin = TeamOrigin.Canonical(CloudServices.Origin);
            var key = account + "|" + origin + "|" + target.TaskId + "|" + target.TaskGeneration;
            if (Models.TryGetValue(key, out var cached)) return cached;
            var vault = new TaskFileUploadVault(new TaskFileJournalFileIO(Path.Combine(host.Paths.Backups, "Shared file uploads"), PlatformServices.CreateSecretVault(host.Paths), account, origin));
            var model = new TaskFileUploadModel(account, origin, target, vault, new TaskFileClientTransport(CloudServices.Files),
                () => AppHost.Current is { } h && h.Mode == AccountMode.Cloud && h.UserId.Equals(account, StringComparison.OrdinalIgnoreCase),
                () => TeamFeatureFlags.Current.TaskFilesEnabled && AppHost.Current is { } h && h.SyncState.Status == SyncStatus.Idle && h.SyncState.PendingCount == 0,
                refresh);
            return Models[key] = model;
        }
        catch (Exception e) when (e is BackendException or InvalidOperationException) { return null; }
    }

    /// <summary>Forgets cached upload models (account change, tests).</summary>
    public static void ResetModels() => Models.Clear();

    // ---- data

    JsonObject Live => _seams.Live?.Invoke(_task.Id()) ?? AppHost.Current?.Find("tasks", _task.Id()) ?? _task;

    List<JsonObject> Attachments => (Live["attachments"] as JsonArray ?? []).OfType<JsonObject>().ToList();

    static bool Stored(JsonObject a) => TaskFileRules.ValidId(a.Str("storage_object_id"));

    static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1048576 ? (bytes / 1024.0).ToString("0.#") + " KB" : (bytes / 1048576.0).ToString("0.#") + " MB";

    /// <summary>The icon of a stored file by its media type.</summary>
    public static Symbol IconFor(string? type) => type switch
    {
        "application/pdf" => Symbol.DocumentPdf, "application/zip" => Symbol.FolderZip, "text/plain" => Symbol.Document,
        "image/png" or "image/jpeg" or "image/webp" => Symbol.Image, _ => Symbol.Attach,
    };

    static string KindOf(string? type) => type switch
    {
        "application/pdf" => "PDF", "application/zip" => "ZIP", "text/plain" => "Text", "image/png" => "PNG", "image/jpeg" => "JPEG", "image/webp" => "WebP", _ => "File",
    };

    // ---- actions

    async Task Fetch(JsonObject attachment, bool open)
    {
        if (_downloading) return;
        var name = attachment.StrOr("name", "File");
        _downloading = true; _local = null; _copyStatus = null; Render();
        try
        {
            if (!Attachments.Any(a => Rec.Same(a, attachment))) return;
            var bytes = await _seams.Download(attachment, _access.Target);
            if (!Attachments.Any(a => Rec.Same(a, attachment))) return;
            if (open) { await _seams.Open(name, bytes); }
            else
            {
                try { _copyStatus = await _seams.Save(this, Path.GetFileName(name), bytes) ? "Copy saved." : "Copy cancelled. Your file is unchanged."; }
                catch (Exception) { _copyStatus = "The copy couldn’t be saved. Your original file is kept."; }
            }
        }
        catch (Exception) { _local = "The file couldn’t be opened. Refresh the task and try again."; _localError = true; }
        finally { _downloading = false; Render(); }
    }

    /// <summary>Takes the picked or dropped files: exactly one is accepted, read up to the limit and frozen as the pending upload (nothing is sent until Share file).</summary>
    public async Task AcceptAsync(IReadOnlyList<PickedFile> files)
    {
        if (_model is null || !CanAdd) return;
        _copyStatus = null; _local = null;
        if (files.Count != 1) { _local = "Choose one file. Your saved upload is unchanged."; _localError = true; Render(); return; }
        byte[] bytes;
        try
        {
            bytes = await files[0].Read(TaskFileRules.MaximumBytes + 1);
            if (bytes.Length > TaskFileRules.MaximumBytes) throw new InvalidDataException();
        }
        catch (Exception) { _local = "The file couldn’t be read. Choose an available file up to 5 MB."; _localError = true; Render(); return; }
        if (!CanAdd) return;
        await _model.ChooseAsync(bytes, files[0].Name, TaskFileRules.TypeFor(files[0].Name));
    }

    async Task ChooseAsync()
    {
        IReadOnlyList<PickedFile> files;
        try { files = await _seams.Pick(this); }
        catch (Exception) { _local = "No file was selected. Your saved upload is unchanged."; _localError = true; Render(); return; }
        if (files.Count > 0) await AcceptAsync(files);
    }

    void OnDragOver(object? sender, DragEventArgs e)
    {
        var ok = CanAdd && e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (_dragging != ok) { _dragging = ok; Render(); }
        e.Handled = true;
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        _dragging = false; e.Handled = true;
        var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Select(PickedFile.Of).ToList() ?? [];
        Render();
        if (files.Count > 0) await AcceptAsync(files);
    }

    // ---- view

    static Button Action(string text, Action click, bool enabled = true, string cls = "quiet small")
    {
        var b = K.Btn(text, click, cls); b.IsEnabled = enabled; return b;
    }

    void Render()
    {
        var stack = new StackPanel { Spacing = 8 };
        var attachments = Attachments;
        var busy = _model?.Busy == true || _downloading;

        if (attachments.Count == 0) stack.Children.Add(K.Text("No shared files yet.", "meta", "TextSecondary"));
        foreach (var a in attachments) stack.Children.Add(FileRow(a, _downloading)); // files stay openable while an upload runs; only a running download blocks them

        if (_access.ReadOnly) stack.Children.Add(K.Text("View-only access. Save a copy of a shared file below.", "meta", "TextSecondary"));
        else if (_model is { } model)
        {
            if (!model.Loaded && model.NeedsRefresh || !model.Loaded && !model.Busy)
                stack.Children.Add(K.Split(K.Text("Saved upload needs review", "meta", "TextSecondary"), Action("Try again", () => _ = model.LoadAsync(), !model.Busy)));
            else if (!model.Loaded) stack.Children.Add(K.Text("Opening saved upload…", "meta", "TextSecondary"));
            if (model.NeedsRefresh && model.Loaded)
            {
                stack.Children.Add(K.Text("Saved upload needs refreshing", weight: Avalonia.Media.FontWeight.SemiBold));
                stack.Children.Add(K.Text("Another window may have changed recovery. Refresh before sharing, stopping or clearing it. You can still save your displayed original as a private copy.", "meta", "TextSecondary"));
                stack.Children.Add(Action("Refresh saved upload", () => _ = model.LoadAsync(), !model.Busy));
            }
            if (model.Pending is { } pending) stack.Children.Add(PendingBlock(model, pending));
            else if (model.Loaded) stack.Children.Add(AddBlock(model));
        }

        if (busy) stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3 });
        if (busy) stack.Children.Add(K.Text(_downloading ? "Preparing file…" : "Saving upload status…", "meta", "TextSecondary"));
        var message = _local ?? _copyStatus ?? _model?.Message;
        if (message is not null) stack.Children.Add(K.Text(message, "meta", _localError && _local is not null || message.Contains("couldn’t") ? "Crimson" : "TextSecondary"));

        var frame = new Border { Child = stack, Padding = new Thickness(0), CornerRadius = new CornerRadius(8) };
        if (_dragging) { frame.Padding = new Thickness(8); frame.BorderThickness = new Thickness(1.5); frame.BorderBrush = K.Brush("Accent"); frame.Background = K.Brush("AccentTint"); }
        Content = frame;
    }

    Control FileRow(JsonObject a, bool busy)
    {
        var name = a.StrOr("name", "Attachment");
        var detail = string.Join(" · ", new[] { a.Long("size") is { } size ? Size(size) : null, Stored(a) ? KindOf(a.Str("type")) : null }.Where(s => s is not null));
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        left.Children.Add(new SymbolIcon { Symbol = IconFor(a.Str("type")), FontSize = 16, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        var text = new StackPanel { Spacing = 0 };
        text.Children.Add(K.Text(name, null, wrap: false));
        if (detail.Length > 0) text.Children.Add(K.Text(detail, "meta", "TextSecondary", wrap: false));
        left.Children.Add(text);
        if (!Stored(a)) return left; // an attachment without stored bytes (older or imported) is listed but has nothing to open
        var buttons = K.Wrap(4, Action("Open", () => _ = Fetch(a, true), !busy), Action("Save a copy…", () => _ = Fetch(a, false), !busy));
        Avalonia.Automation.AutomationProperties.SetName(buttons.Children[0], "Open " + name);
        Avalonia.Automation.AutomationProperties.SetName(buttons.Children[1], "Save a copy of " + name);
        return K.Split(left, buttons);
    }

    Control AddBlock(TaskFileUploadModel model)
    {
        var stack = new StackPanel { Spacing = 6 };
        if (!_seams.UploadsEnabled()) { stack.Children.Add(K.Text("New file sharing is paused. You can still save existing shared files.", "meta", "TextSecondary")); return stack; }
        var zone = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10) };
        zone.Children.Add(new SymbolIcon { Symbol = Symbol.DocumentAdd, FontSize = 22, Foreground = K.Brush("TextSecondary"), HorizontalAlignment = HorizontalAlignment.Center });
        zone.Children.Add(K.Text("Drop a file here, or choose one", "meta", "TextSecondary"));
        var choose = Action("Choose a file…", () => _ = ChooseAsync(), CanAdd, "primary small");
        choose.HorizontalAlignment = HorizontalAlignment.Center;
        Avalonia.Automation.AutomationProperties.SetName(choose, "Choose a file to share");
        zone.Children.Add(choose);
        stack.Children.Add(new Border { Child = zone, BorderBrush = K.Brush("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Background = K.Brush("HoverFill") });
        stack.Children.Add(K.Text("Share a file up to 5 MB with people who can access this project.", "meta", "TextSecondary"));
        return stack;
    }

    Control PendingBlock(TaskFileUploadModel model, TaskFileUploadJournal pending)
    {
        var stack = new StackPanel { Spacing = 6 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new SymbolIcon { Symbol = Symbol.ArrowUpload, FontSize = 16, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        var text = new StackPanel { Spacing = 0 };
        text.Children.Add(K.Text(pending.Name, null, wrap: false));
        text.Children.Add(K.Text(Size(pending.Bytes.Length) + " · " + TaskFileUploadModel.StatusOf(pending), "meta", "TextSecondary", wrap: false));
        head.Children.Add(text);
        stack.Children.Add(head);
        var idle = !model.Busy && !_downloading;
        var row = new WrapPanel { Orientation = Orientation.Horizontal }; row.Children.Add(Action("Save local copy…", () => _ = SaveLocal(pending), idle));
        if (!pending.Resolved)
        {
            if (model.CanPublish) row.Children.Add(Action(pending.Phase == TaskFilePhase.Queued ? "Share file" : "Retry upload", () => _ = model.ActAsync("publish"), idle && !model.NeedsRefresh, "primary small"));
            if (pending.Phase == TaskFilePhase.Attempted) row.Children.Add(Action("Check status", () => _ = model.ActAsync("resolve"), idle && !model.NeedsRefresh));
            row.Children.Add(Action(pending.Phase == TaskFilePhase.Queued ? "Remove unsent copy" : "Stop upload", () => _ = model.ActAsync("cancel"), idle && !model.NeedsRefresh));
        }
        else row.Children.Add(Action("Clear recovery copy", () => _ = model.FinishAsync(), idle && !model.NeedsRefresh));
        foreach (var b in row.Children) b.Margin = new Thickness(0, 0, 6, 4);
        stack.Children.Add(row);
        if (!pending.Resolved && !model.CanPublish && !model.NeedsRefresh && !model.SameTarget) stack.Children.Add(K.Text("Open the original task to retry this saved upload.", "meta", "TextSecondary"));
        stack.Children.Add(K.Text(!pending.Resolved
            ? "Your original file stays encrypted on this device until the result is confirmed. Reopen this task to continue where you left off."
            : pending.Phase == TaskFilePhase.Published ? "Clears only this device’s recovery copy. The shared file stays with its task." : "Clears only this device’s recovery copy. This upload wasn’t shared.", "meta", "TextSecondary"));
        return stack;
    }

    async Task SaveLocal(TaskFileUploadJournal pending)
    {
        _local = null; _copyStatus = null;
        try { _copyStatus = await _seams.Save(this, Path.GetFileName(pending.Name), pending.Bytes) ? "Copy saved." : "Copy cancelled. Your file is unchanged."; }
        catch (Exception) { _copyStatus = "The copy couldn’t be saved. Your original file is kept."; }
        Render();
    }
}
