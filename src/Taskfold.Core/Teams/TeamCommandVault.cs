namespace Taskfold.Core;

/// <summary>
/// The Mac's <c>ReviewedTeamCommandVault</c>: one saved (reviewed) team command per account, server and command kind, kept in the
/// secret vault (DPAPI on Windows) so a request whose answer was lost is retried as the same body, never rebuilt. The stored value is
/// the command's own JSON; the command type parses and validates it again on read. Never part of portable backups or the task cache.
/// </summary>
public sealed class TeamCommandVault(ISecretVault vault, string prefix, int maximumBytes = 20_000)
{
    readonly object _gate = new();

    string Key(string account, string origin)
    {
        if (!CloudText.CanonicalId(account) || CloudText.Origin(origin) is null) throw TeamValue.Invalid;
        return prefix + account + "." + CloudText.Sha256Hex(origin);
    }

    /// <summary>The saved command's JSON, or null. A value that is too large or unreadable is refused.</summary>
    public string? Pending(string account, string origin)
    {
        lock (_gate)
        {
            var text = vault.Get(Key(account, origin));
            if (text is null) return null;
            if (System.Text.Encoding.UTF8.GetByteCount(text) > maximumBytes) throw TeamValue.Invalid;
            return text;
        }
    }

    /// <summary>Saves the command before it is sent. When another is already saved it must be the same one; otherwise the person must finish it first.</summary>
    public void Begin(string account, string origin, string json)
    {
        lock (_gate)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(json) > maximumBytes) throw TeamValue.Invalid;
            var old = vault.Get(Key(account, origin));
            if (old is not null)
            {
                if (old == json) return;
                throw new BackendException(BackendErrorKind.InvalidRequest, "Finish or review your saved team request first.");
            }
            vault.Set(Key(account, origin), json);
        }
    }

    /// <summary>Clears the saved command, but only if it is still <paramref name="expectedJson"/>: another window's newer request survives.</summary>
    public void Clear(string account, string origin, string expectedJson)
    {
        lock (_gate)
        {
            var old = vault.Get(Key(account, origin));
            if (old is null) return;
            if (old != expectedJson) throw new OperationCanceledException("The saved request changed.");
            vault.Remove(Key(account, origin));
        }
    }

    /// <summary>Atomically swaps the saved command for its next state.</summary>
    public void Replace(string account, string origin, string expectedJson, string nextJson)
    {
        lock (_gate)
        {
            if (vault.Get(Key(account, origin)) != expectedJson) throw new OperationCanceledException("The saved request changed.");
            if (System.Text.Encoding.UTF8.GetByteCount(nextJson) > maximumBytes) throw TeamValue.Invalid;
            vault.Set(Key(account, origin), nextJson);
        }
    }

    /// <summary>Forgets whatever is saved for the account (sign-out, account removal).</summary>
    public void RemoveAccount(string account, string origin) { lock (_gate) vault.Remove(Key(account, origin)); }
}
