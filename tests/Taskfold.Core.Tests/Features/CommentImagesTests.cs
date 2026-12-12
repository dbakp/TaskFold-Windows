using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Comment image attachments: the same data-URI shape and 5 MB limit as the Mac.</summary>
public class CommentImagesTests
{
    [Fact]
    public void AttachmentHasTheMacShape()
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        var a = CommentImages.Attachment(bytes, "Pasted image abcd1234.png", "image/png", "id-1", new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));
        Assert.Equal("id-1", a.StrOr("id"));
        Assert.Equal("Pasted image abcd1234.png", a.StrOr("name"));
        Assert.Equal(4, a["size"]!.GetValue<int>());
        Assert.Equal("image/png", a.StrOr("type"));
        Assert.Equal("data:image/png;base64,AQIDBA==", a.StrOr("url"));
        Assert.Equal("2026-03-01T09:00:00Z", a.StrOr("uploadedAt"));
        Assert.True(CommentImages.IsImage(a));
    }

    [Fact]
    public void ImagesRoundTripThroughTheUri()
    {
        var bytes = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var a = CommentImages.Attachment(bytes, "x.png", "image/png");
        Assert.True(CommentImages.TryRead(a, out var back, out var type));
        Assert.Equal(bytes, back);
        Assert.Equal("image/png", type);
    }

    [Fact]
    public void OversizeAndEmptyImagesAreRefused()
    {
        var big = Assert.Throws<FeatureFailure>(() => CommentImages.Attachment(new byte[CommentImages.MaximumBytes + 1], "x.png", "image/png"));
        Assert.Equal("Choose an image smaller than 5 MB.", big.Message);
        Assert.Equal(5 * 1024 * 1024, CommentImages.MaximumBytes);
        Assert.NotNull(CommentImages.Attachment(new byte[CommentImages.MaximumBytes], "x.png", "image/png"));
        Assert.Throws<FeatureFailure>(() => CommentImages.Attachment([], "x.png", "image/png"));
    }

    [Fact]
    public void NonDataLinksAndBrokenValuesAreNotImages()
    {
        Assert.False(CommentImages.TryRead(R.O(("url", "https://example.com/a.png")), out _, out _));
        Assert.False(CommentImages.TryRead(R.O(("url", "data:image/png;base64,@@@")), out _, out _));
        Assert.False(CommentImages.TryRead(R.O(("url", "data:image/png,abc")), out _, out _));
        Assert.False(CommentImages.IsImage(R.O(("url", "data:application/pdf;base64,AAAA"))));
    }

    [Fact]
    public void CommentCarriesTheAttachmentOnlyWhenThereIsOne()
    {
        var plain = CommentImages.Comment("hi", "u", "Ana", id: "c1", now: new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));
        Assert.Null(CommentImages.AttachmentOf(plain));
        Assert.Equal("Ana", plain.StrOr("authorName"));
        var a = CommentImages.Attachment([9], "x.png", "image/png");
        Assert.NotNull(CommentImages.AttachmentOf(CommentImages.Comment("", "u", "Ana", a)));
    }

    [Fact]
    public void NamesAndTypesAreSafe()
    {
        Assert.Matches("^Pasted image [0-9a-f]{8}\\.png$", CommentImages.PastedName());
        Assert.Equal("image/jpeg", CommentImages.TypeForFileName("Photo.JPG"));
        Assert.Null(CommentImages.TypeForFileName("notes.pdf"));
        Assert.Equal("evil.png", CommentImages.SafeFileName("..\\..\\evil.png"));
        Assert.Equal("Attachment", CommentImages.SafeFileName(".."));
        Assert.Equal("Attachment", CommentImages.SafeFileName(""));
    }
}
