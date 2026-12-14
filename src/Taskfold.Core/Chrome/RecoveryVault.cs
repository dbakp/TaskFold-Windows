using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One encrypted recovery copy on this device.</summary>
/// <param name="Id">Unique id.</param>
/// <param name="Path">The file.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="Kind">"Manual" or "Daily".</param>
/// <param name="Records">Rows in the copy.</param>
public sealed record RecoveryEntry(string Id, string Path, DateTimeOffset CreatedAt, string Kind, int Records);

/// <summary>
/// Encrypted recovery copies of an account's workspace on this device (the Mac's per-account backup vault): AES-256-GCM
/// (<see cref="RecoveryCrypto"/>) with a device key kept in the secret vault, at most 20 copies, oldest dropped first.
/// File name: <c>yyyyMMddTHHmmssZ.kind.records.id.tfrecovery</c>.
/// </summary>
public sealed partial class RecoveryVault
{
    /// <summary>Copies kept per account.</summary>
    public const int Retention = 20;
    const string Extension = ".tfrecovery";

    readonly string _directory;
    readonly ISecretVault _keys;
    readonly string _account;
    readonly TimeProvider _time;

    /// <param name="root">The backups folder (<see cref="AppPaths.Backups"/>).</param>
    /// <param name="keys">Where the device key lives.</param>
    /// <param name="account">The account (or local) id; each account has its own folder and key.</param>
    public RecoveryVault(string root, ISecretVault keys, string account, TimeProvider? time = null)
    {
        _directory = Path.Combine(root, string.Concat(account.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')));
        _keys = keys; _account = account; _time = time ?? TimeProvider.System;
    }

    string KeyName => "recovery.key." + _account.ToLowerInvariant();

    byte[] Key(bool create)
    {
        if (_keys.Get(KeyName) is { Length: > 0 } stored)
        {
            try { return Convert.FromBase64String(stored); } catch (FormatException) { }
        }
        if (!create) throw new BackupFailure("This recovery backup is damaged or its device key is unavailable.");
        var key = RecoveryCrypto.NewKey();
        _keys.Set(KeyName, Convert.ToBase64String(key));
        return key;
    }

    /// <summary>Saves a copy of the workspace and drops copies beyond the retention.</summary>
    public RecoveryEntry Save(Snapshot snapshot, string kind = "Manual")
    {
        var now = _time.GetUtcNow();
        var backup = WorkspaceBackup.Make(snapshot, _account, now);
        var sealedBytes = RecoveryCrypto.Seal(backup.Data(), Key(create: true));
        Directory.CreateDirectory(_directory);
        var records = backup.Tables.Where(t => WorkspaceBackup.WorkTables.Contains(t.Key)).Sum(t => t.Value.Count);
        var path = Path.Combine(_directory, $"{now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture)}.{kind.ToLowerInvariant()}.{records}.{backup.Id}{Extension}");
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, sealedBytes);
        File.Move(temp, path, true);
        Prune();
        return Describe(path)!;
    }

    /// <summary>The copies on this device, newest first.</summary>
    public List<RecoveryEntry> Entries()
        => !Directory.Exists(_directory) ? [] : Directory.EnumerateFiles(_directory, "*" + Extension).Select(Describe).OfType<RecoveryEntry>().OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id, StringComparer.Ordinal).ToList();

    /// <summary>Decrypts and reads a copy. Throws <see cref="BackupFailure"/> when the key is missing or the file is damaged.</summary>
    public WorkspaceBackup Open(RecoveryEntry entry)
    {
        var data = File.ReadAllBytes(entry.Path);
        return WorkspaceBackup.Read(RecoveryCrypto.Open(data, Key(create: false)));
    }

    /// <summary>Whether a daily copy is due: none made in the last 24 hours (manual copies count).</summary>
    public bool DailyDue() => Entries().FirstOrDefault() is not { } latest || _time.GetUtcNow() - latest.CreatedAt >= TimeSpan.FromHours(24);

    /// <summary>Deletes every copy and the device key (used when an account is removed).</summary>
    public void Erase()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch (IOException) { }
        _keys.Remove(KeyName);
    }

    /// <summary>Daily copies kept beyond the newest <see cref="Retention"/> when the workspace has collapsed since (so a good history is not rotated out by empty copies).</summary>
    public const int CollapseGuard = 3;

    /// <summary>
    /// Each kind keeps its own newest <see cref="Retention"/> copies, so daily copies never push out a manual copy or the one made before a restore.
    /// When the newest daily copy holds less than half the rows of an earlier one (the workspace collapsed), the newest few copies from before the drop stay too.
    /// </summary>
    void Prune()
    {
        foreach (var kind in Entries().GroupBy(e => e.Kind, StringComparer.OrdinalIgnoreCase))
        {
            var list = kind.ToList();
            var keep = list.Take(Retention).ToHashSet();
            if (kind.Key.Equals("Daily", StringComparison.OrdinalIgnoreCase) && list.Count > 0)
                foreach (var good in list.Skip(Retention).Where(e => e.Records > list[0].Records * 2).Take(CollapseGuard)) keep.Add(good);
            foreach (var old in list.Where(e => !keep.Contains(e)))
                try { File.Delete(old.Path); } catch (IOException) { }
        }
    }

    static RecoveryEntry? Describe(string path)
    {
        var parts = Path.GetFileName(path).Split('.');
        if (parts.Length < 5 || !DateTimeOffset.TryParseExact(parts[0], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var records)) return null;
        var kind = parts[1].Length == 0 ? "Manual" : char.ToUpperInvariant(parts[1][0]) + parts[1][1..];
        return new RecoveryEntry(parts[3], path, at, kind, records);
    }
}
