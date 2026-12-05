using System.Security.Cryptography;
using System.Text;

namespace Taskfold.Core;

/// <summary>Small key/value store for secrets other than the session (calendar tokens, automation enrolment).</summary>
public interface ISecretVault
{
    /// <summary>The stored secret, or null when missing or unreadable (for example written by another user).</summary>
    string? Get(string key);
    /// <summary>Stores or replaces a secret.</summary>
    void Set(string key, string value);
    /// <summary>Removes a secret; true when something was removed.</summary>
    bool Remove(string key);
}

/// <summary>Encrypts bytes for storage. <c>entropy</c> binds a ciphertext to its key.</summary>
public interface ISecretProtector
{
    /// <summary>Encrypts.</summary>
    byte[] Protect(byte[] plain, byte[] entropy);
    /// <summary>Decrypts; throws <see cref="CryptographicException"/> on failure.</summary>
    byte[] Unprotect(byte[] protectedData, byte[] entropy);
}

/// <summary>Non-Windows fallback: no encryption, relies on 0600 file permissions.</summary>
public sealed class PlainSecretProtector : ISecretProtector
{
    /// <inheritdoc />
    public byte[] Protect(byte[] plain, byte[] entropy) => plain.ToArray();
    /// <inheritdoc />
    public byte[] Unprotect(byte[] protectedData, byte[] entropy) => protectedData.ToArray();
}

/// <summary>One file per key in a folder (file name is a hash of the key). Files are 0600 on Unix; the protector (DPAPI on Windows) encrypts the content.</summary>
public sealed class FileSecretVault : ISecretVault
{
    private readonly string directory;
    private readonly ISecretProtector protector;
    private readonly object gate = new();

    /// <summary>Creates a vault in <paramref name="directory"/>.</summary>
    public FileSecretVault(string directory, ISecretProtector protector)
    {
        this.directory = directory;
        this.protector = protector;
    }

    /// <summary>The file a key is stored in.</summary>
    public string PathFor(string key) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant() + ".secret");

    /// <inheritdoc />
    public string? Get(string key)
    {
        lock (gate)
        {
            var path = PathFor(key);
            if (!File.Exists(path)) return null;
            try { return Encoding.UTF8.GetString(protector.Unprotect(File.ReadAllBytes(path), Entropy(key))); }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <inheritdoc />
    public void Set(string key, string value)
    {
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            var path = PathFor(key);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var data = protector.Protect(Encoding.UTF8.GetBytes(value), Entropy(key));
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options)) stream.Write(data, 0, data.Length);
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <inheritdoc />
    public bool Remove(string key)
    {
        lock (gate)
        {
            var path = PathFor(key);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    private static byte[] Entropy(string key) => Encoding.UTF8.GetBytes("Taskfold.SecretVault.v1:" + key);
}
