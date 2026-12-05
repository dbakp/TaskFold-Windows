using System.Security.Cryptography;
using System.Text;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public sealed class SecretVaultTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "tf-vault-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

    private sealed class XorProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plain, byte[] entropy) => plain.Select(b => (byte)(b ^ 0x5A)).Concat(entropy.Take(1)).ToArray();
        public byte[] Unprotect(byte[] data, byte[] entropy)
        {
            if (data.Length == 0 || data[^1] != entropy[0]) throw new CryptographicException("bad entropy");
            return data.Take(data.Length - 1).Select(b => (byte)(b ^ 0x5A)).ToArray();
        }
    }

    [Fact]
    public void SetGetRemove()
    {
        var v = new FileSecretVault(dir, new PlainSecretProtector());
        Assert.Null(v.Get("calendar.google"));
        v.Set("calendar.google", "token-ü-1");
        Assert.Equal("token-ü-1", v.Get("calendar.google"));
        v.Set("calendar.google", "token-2");
        Assert.Equal("token-2", v.Get("calendar.google"));
        Assert.True(v.Remove("calendar.google"));
        Assert.False(v.Remove("calendar.google"));
        Assert.Null(v.Get("calendar.google"));
    }

    [Fact]
    public void KeysAreIndependent_AndNeverUsedAsFileNames()
    {
        var v = new FileSecretVault(dir, new PlainSecretProtector());
        v.Set("../../evil", "a");
        v.Set("b", "b");
        Assert.Equal("a", v.Get("../../evil"));
        Assert.Equal("b", v.Get("b"));
        Assert.All(Directory.GetFiles(dir), f => Assert.Equal(dir, Path.GetDirectoryName(f)));
        Assert.Equal(2, Directory.GetFiles(dir, "*.secret").Length);
    }

    [Fact]
    public void ProtectorOutputIsWhatIsStored_AndWrongKeyFailsClosed()
    {
        var v = new FileSecretVault(dir, new XorProtector());
        v.Set("k", "hello");
        Assert.DoesNotContain("hello", Encoding.UTF8.GetString(File.ReadAllBytes(v.PathFor("k"))));
        Assert.Equal("hello", v.Get("k"));
        File.WriteAllBytes(v.PathFor("k"), new byte[] { 1, 2, 3 });
        Assert.Null(v.Get("k"));
    }

    [Fact]
    public void FilesArePrivateOnUnix()
    {
        if (OperatingSystem.IsWindows()) return;
        var v = new FileSecretVault(dir, new PlainSecretProtector());
        v.Set("k", "x");
        v.Set("k", "y"); // overwrite keeps the mode
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(v.PathFor("k")));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }
}
