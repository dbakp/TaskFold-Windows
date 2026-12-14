using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Files attached to a personal task: the Mac's data-URL attachment object, 5 MB cap, fallback type.</summary>
public class TaskFileAttachmentsTests
{
    [Fact]
    public void AttachmentHasTheMacShape()
    {
        var a = TaskFileAttachments.Attachment([1, 2, 3, 4], "Quarterly plan.pdf", null, "id-1", new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));
        Assert.Equal("id-1", a.StrOr("id"));
        Assert.Equal("Quarterly plan.pdf", a.StrOr("name"));
        Assert.Equal(4, a["size"]!.GetValue<int>());
        Assert.Equal("application/pdf", a.StrOr("type"));
        Assert.Equal("data:application/pdf;base64,AQIDBA==", a.StrOr("url"));
        Assert.Equal("2026-03-01T09:00:00Z", a.StrOr("uploadedAt"));
        Assert.True(CommentImages.TryRead(a, out var data, out _));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, data);
    }

    [Fact]
    public void UnknownExtensionsFallBackToOctetStreamAndPathsAreStripped()
    {
        var a = TaskFileAttachments.Attachment([9], @"C:\Users\someone\notes.weird");
        Assert.Equal("notes.weird", a.StrOr("name"));
        Assert.Equal("application/octet-stream", a.StrOr("type"));
    }

    [Fact]
    public void OverFiveMegabytesAndEmptyFilesAreRefused()
    {
        var big = Assert.Throws<FeatureFailure>(() => TaskFileAttachments.Attachment(new byte[TaskFileAttachments.MaximumBytes + 1], "big.zip"));
        Assert.Equal("Choose a file smaller than 5 MB.", big.Message);
        Assert.Throws<FeatureFailure>(() => TaskFileAttachments.Attachment([], "empty.txt"));
        Assert.NotNull(TaskFileAttachments.Attachment(new byte[TaskFileAttachments.MaximumBytes], "limit.zip"));
    }

    [Fact]
    public void TotalBytesAddsTheRecordedSizesOfTheTasksFiles()
    {
        var list = TaskFileAttachments.Appended(null, [TaskFileAttachments.Attachment(new byte[1000], "a.zip"), TaskFileAttachments.Attachment(new byte[2500], "b.zip")]);
        Assert.Equal(3500, TaskFileAttachments.TotalBytes(list));
        Assert.Equal(0, TaskFileAttachments.TotalBytes(null));
        Assert.Contains("10 MB", TaskFileAttachments.TotalMessage("b.zip"));
    }

    [Fact]
    public void AppendedKeepsExistingEntriesFirst()
    {
        var existing = new JsonArray(new JsonObject { ["id"] = "a", ["name"] = "one.txt" });
        var list = TaskFileAttachments.Appended(existing, [TaskFileAttachments.Attachment([1], "two.txt", null, "b")]);
        Assert.Equal(2, list.Count);
        Assert.Equal("a", ((JsonObject)list[0]!).StrOr("id"));
        Assert.Equal("b", ((JsonObject)list[1]!).StrOr("id"));
        Assert.Single(existing);
    }
}
