using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class ProfileInitialsTests
{
    [Theory]
    [InlineData("Ada Lovelace", "AL")]
    [InlineData("Ada", "A")]
    [InlineData("Augusta Ada King-Noel Lovelace", "AL")]
    [InlineData("  ada   lovelace  ", "AL")]
    [InlineData("🚀 Ada Lovelace 🎉", "AL")]
    [InlineData("Émile Zola", "ÉZ")]
    [InlineData("山田 太郎", "山太")]
    public void FromName(string name, string expected) => Assert.Equal(expected, ProfileInitials.Make(name));

    [Theory]
    [InlineData("🚀", "grace.hopper@example.com", "GH")]
    [InlineData("", "ada_lovelace+tasks@x.com", "AL")]
    [InlineData("", "ada@x.com", "A")]
    [InlineData("", "@example.com", "")]
    [InlineData("ada@example.com", "", "A")]
    [InlineData("ada@example.com", "ada@example.com", "A")]
    [InlineData("", "", "")]
    [InlineData("🎉", "", "")]
    public void FromEmail(string name, string email, string expected) => Assert.Equal(expected, ProfileInitials.Make(name, email));

    [Fact]
    public void BucketIsStableCaseInsensitiveAndInRange()
    {
        Assert.Equal(ProfileInitials.Bucket("ada@example.com", 6), ProfileInitials.Bucket("ada@example.com", 6));
        Assert.Equal(ProfileInitials.Bucket("Ada Lovelace", 6), ProfileInitials.Bucket("ada lovelace", 6));
        foreach (var seed in new[] { "a", "bb", "Grace Hopper", "山田" })
            Assert.InRange(ProfileInitials.Bucket(seed, 6), 0, 5);
        Assert.Equal(0, ProfileInitials.Bucket("", 0));
    }

    [Fact]
    public void BucketMatchesFnv1a() => Assert.Equal(0xE40C292Cu % 6, (uint)ProfileInitials.Bucket("a", 6));
}
