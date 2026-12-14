using System.Text;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Chrome;

public class UnsentEditTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "tf-unsent-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    sealed class Memory : ISecretVault
    {
        public Dictionary<string, string> Values = new();
        public string? Get(string key) => Values.GetValueOrDefault(key);
        public void Set(string key, string value) => Values[key] = value;
        public bool Remove(string key) => Values.Remove(key);
    }

    static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-14T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void KeepsAnEditEncryptedAndReadsItBack()
    {
        var vault = new RecoveryVault(_dir, new Memory(), "acc");
        vault.SaveUnsent(new UnsentEdit("task-1", "Buy milk", "Buy oat milk", "From the corner shop", null, At));
        var file = Directory.EnumerateFiles(_dir, "*.tfedit", SearchOption.AllDirectories).Single();
        Assert.DoesNotContain("oat milk", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        var back = vault.UnsentFor("task-1")!;
        Assert.Equal("Buy oat milk", back.Title);
        Assert.Equal("From the corner shop", back.Notes);
        Assert.Null(back.Comment);
        Assert.Single(vault.UnsentEdits());
    }

    [Fact]
    public void ANewerCopyReplacesTheOldAndAnEmptyOneDropsIt()
    {
        var vault = new RecoveryVault(_dir, new Memory(), "acc");
        vault.SaveUnsent(new UnsentEdit("t", "x", "first", null, null, At));
        vault.SaveUnsent(new UnsentEdit("t", "x", "second", null, "a comment", At.AddMinutes(1)));
        Assert.Equal("second", vault.UnsentFor("t")!.Title);
        Assert.Single(vault.UnsentEdits());
        vault.SaveUnsent(new UnsentEdit("t", "x", null, null, "  ", At.AddMinutes(2)));
        Assert.Null(vault.UnsentFor("t"));
        Assert.Empty(vault.UnsentEdits());
    }

    [Fact]
    public void ADamagedFileIsSkippedButKept()
    {
        var keys = new Memory();
        var vault = new RecoveryVault(_dir, keys, "acc");
        vault.SaveUnsent(new UnsentEdit("t", "x", "typed", null, null, At));
        var file = Directory.EnumerateFiles(_dir, "*.tfedit", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(file, [1, 2, 3, 4]);
        Assert.Empty(vault.UnsentEdits());
        Assert.True(File.Exists(file));
        keys.Values.Clear();   // the device key lost: still no crash
        Assert.Null(vault.UnsentFor("t"));
    }

    [Fact]
    public void TheInboxCopyKeepsEverythingTyped()
    {
        var edit = new UnsentEdit("t", "Old title", "New title", "Some notes", "A comment", At);
        Assert.Equal("New title", edit.InboxTitle);
        Assert.Equal("Some notes\n\nUnsent comment:\nA comment", edit.InboxNotes);
        Assert.Equal("Recovered task edit", new UnsentEdit("t", "", null, "n", null, At).InboxTitle);
        Assert.Equal("Old title", new UnsentEdit("t", "Old title", null, "n", null, At).InboxTitle);
        Assert.Contains("Unsent comment on", new UnsentEdit("t", "Old title", null, null, "c", At).Summary);
        Assert.Contains("Unsent edit to", edit.Summary);
    }

    [Fact]
    public void TheExportedOriginalIsPlainJsonWithTheTypedText()
    {
        var json = JsonNode.Parse(new UnsentEdit("t", "Old", "Typed title", "Typed notes", "Typed comment", At).ExportData())!.AsObject();
        Assert.Equal(UnsentEdit.FormatId, json["format"]!.GetValue<string>());
        Assert.Equal("Typed title", json["title"]!.GetValue<string>());
        Assert.Equal("Typed notes", json["notes"]!.GetValue<string>());
        Assert.Equal("Typed comment", json["comment"]!.GetValue<string>());
    }

    [Fact]
    public void AnExportedCopyIsTheWorkspaceBackup()
    {
        var snapshot = new Snapshot();
        snapshot.Tables["tasks"] = [new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["user_id"] = "acc", ["title"] = "kept", ["completed"] = false, ["priority"] = 4 }];
        var vault = new RecoveryVault(_dir, new Memory(), "acc");
        var entry = vault.Save(snapshot);
        var read = WorkspaceBackup.Read(vault.ExportCopy(entry));
        Assert.Single(read.Tables["tasks"]);
        Assert.Contains("kept", Encoding.UTF8.GetString(vault.ExportCopy(entry)));
    }

    [Fact]
    public void FindsFilesSetAsideNewestFirstAndIgnoresOthers()
    {
        Directory.CreateDirectory(_dir);
        var older = PreservedWorkspaceFile.AsideName(Path.Combine(_dir, "signed-out.json"), At);
        var newer = PreservedWorkspaceFile.AsideName(Path.Combine(_dir, "signed-out.json"), At.AddHours(2));
        File.WriteAllText(older, "old"); File.WriteAllText(newer, "newer!");
        File.WriteAllText(Path.Combine(_dir, "signed-out.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "notes.corrupt-abc"), "not a timestamp");
        var found = PreservedWorkspaceFile.Find(_dir, _dir, Path.Combine(_dir, "missing"));
        Assert.Equal(2, found.Count);
        Assert.Equal(newer, found[0].Path);
        Assert.Equal(6, found[0].Bytes);
        Assert.Equal(At.AddHours(2).ToUnixTimeSeconds(), found[0].PreservedAt.ToUnixTimeSeconds());
    }
}

public class FilterErrorTests
{
    static ListSource Source(params JsonObject[] views) => new() { SavedViews = views.ToList(), UserId = "acc" };

    [Fact]
    public void AMissingViewIsDeleted()
        => Assert.Equal("This saved filter was deleted or is unavailable on this account.", TaskLists.FilterError(Source(), "gone"));

    [Fact]
    public void AnUnreadableQueryGivesItsReason()
    {
        var view = new JsonObject { ["id"] = "v", ["name"] = "Broken", ["query_ast"] = new JsonObject { ["op"] = "nonsense" } };
        Assert.False(string.IsNullOrWhiteSpace(TaskLists.FilterError(Source(view), "v")));
        Assert.Empty(TaskLists.Matching(Source(view), new ListQuery { Scope = TaskScope.Saved("v") }));
    }

    [Fact]
    public void AReadableFilterHasNoError()
    {
        var view = new JsonObject { ["id"] = "v", ["name"] = "Urgent", ["query_ast"] = FilterParser.ParseExpression("p1", new FilterContext()).Document() };
        Assert.Null(TaskLists.FilterError(Source(view), "v"));
    }
}
