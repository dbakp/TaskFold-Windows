namespace Taskfold.Core;

/// <summary>Minimal per-user registry surface so the registration logic can be tested without touching the real registry. Paths are relative to HKEY_CURRENT_USER.</summary>
public interface IRegistryStore
{
    /// <summary>Reads a string value; <paramref name="name"/> null is the key's default value. Null when missing.</summary>
    string? GetString(string subKey, string? name);
    /// <summary>Writes a string value, creating the key.</summary>
    void SetString(string subKey, string? name, string value);
    /// <summary>Reads a binary value, null when missing.</summary>
    byte[]? GetBytes(string subKey, string name);
    /// <summary>Removes one value (no error when missing).</summary>
    void DeleteValue(string subKey, string name);
    /// <summary>Removes a key and everything below it (no error when missing).</summary>
    void DeleteTree(string subKey);
}

/// <summary>Outcome of an idempotent registration call.</summary>
public enum RegistrationChange
{
    /// <summary>Everything already matched.</summary>
    Unchanged,
    /// <summary>Written for the first time.</summary>
    Created,
    /// <summary>A stale value (old install path) was rewritten.</summary>
    Repaired,
}

/// <summary>Registers the <c>taskfold://</c> URL scheme under HKCU\Software\Classes\taskfold (no admin rights needed).</summary>
public sealed class ProtocolRegistration
{
    private const string Root = @"Software\Classes\taskfold";
    private const string IconKey = Root + @"\DefaultIcon";
    private const string CommandKey = Root + @"\shell\open\command";
    private readonly IRegistryStore registry;

    /// <summary>Creates the service over a registry store.</summary>
    public ProtocolRegistration(IRegistryStore registry) => this.registry = registry;

    /// <summary>The command stored for <paramref name="exePath"/>: <c>"C:\...\Taskfold.exe" "%1"</c>.</summary>
    public static string CommandFor(string exePath) => $"\"{exePath}\" \"%1\"";

    /// <summary>The command currently registered, or null.</summary>
    public string? CurrentCommand => registry.GetString(CommandKey, null);

    /// <summary>True when the scheme is registered for exactly this executable.</summary>
    public bool IsRegistered(string exePath) => string.Equals(CurrentCommand, CommandFor(exePath), StringComparison.OrdinalIgnoreCase);

    /// <summary>Registers (or repairs) the scheme for <paramref name="exePath"/>; writes nothing when already correct.</summary>
    public RegistrationChange Register(string exePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        var existed = CurrentCommand is not null;
        var changed = false;
        changed |= Ensure(Root, null, "URL:Taskfold Protocol");
        changed |= Ensure(Root, "URL Protocol", "");
        changed |= Ensure(IconKey, null, $"\"{exePath}\",0");
        changed |= Ensure(CommandKey, null, CommandFor(exePath));
        return !changed ? RegistrationChange.Unchanged : existed ? RegistrationChange.Repaired : RegistrationChange.Created;
    }

    /// <summary>Removes the scheme registration.</summary>
    public void Unregister() => registry.DeleteTree(Root);

    private bool Ensure(string key, string? name, string value)
    {
        if (registry.GetString(key, name) == value) return false;
        registry.SetString(key, name, value);
        return true;
    }
}

/// <summary>"Open at sign-in": HKCU\Software\Microsoft\Windows\CurrentVersion\Run value "Taskfold".</summary>
public sealed class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    /// <summary>The Run value name.</summary>
    public const string ValueName = "Taskfold";
    private readonly IRegistryStore registry;

    /// <summary>Creates the service over a registry store.</summary>
    public StartupRegistration(IRegistryStore registry) => this.registry = registry;

    /// <summary>The command stored for <paramref name="exePath"/>: <c>"C:\...\Taskfold.exe" --background</c>.</summary>
    public static string CommandFor(string exePath) => $"\"{exePath}\" --background";

    /// <summary>True when a Run value exists (whatever executable it points to).</summary>
    public bool IsEnabled => registry.GetString(RunKey, ValueName) is not null;

    /// <summary>True when the Run value points at <paramref name="exePath"/>.</summary>
    public bool IsEnabledFor(string exePath) => string.Equals(registry.GetString(RunKey, ValueName), CommandFor(exePath), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True unless the user switched the entry off in Task Manager > Startup apps (StartupApproved byte 0 is odd = disabled).
    /// </summary>
    public bool IsApprovedByUser
    {
        get
        {
            // UNVERIFIED-ON-WINDOWS: StartupApproved\Run binary layout (first byte 0x02/0x06 enabled, 0x03 disabled).
            var data = registry.GetBytes(ApprovedKey, ValueName);
            return data is null || data.Length == 0 || (data[0] & 1) == 0;
        }
    }

    /// <summary>Enables (or repairs) the entry for <paramref name="exePath"/>.</summary>
    public RegistrationChange Enable(string exePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        var current = registry.GetString(RunKey, ValueName);
        var wanted = CommandFor(exePath);
        // Re-enabling from Settings should win over an old Task Manager "Disabled" flag.
        registry.DeleteValue(ApprovedKey, ValueName);
        if (current == wanted) return RegistrationChange.Unchanged;
        registry.SetString(RunKey, ValueName, wanted);
        return current is null ? RegistrationChange.Created : RegistrationChange.Repaired;
    }

    /// <summary>Removes the entry.</summary>
    public void Disable()
    {
        registry.DeleteValue(RunKey, ValueName);
        registry.DeleteValue(ApprovedKey, ValueName);
    }
}

/// <summary>In-memory registry used on non-Windows hosts and in tests.</summary>
public sealed class MemoryRegistryStore : IRegistryStore
{
    /// <summary>All values by (key, value name); the default value has the empty name.</summary>
    public Dictionary<(string Key, string Name), object> Values { get; } = new();
    /// <summary>How many writes happened (idempotency checks).</summary>
    public int WriteCount { get; private set; }

    /// <inheritdoc />
    public string? GetString(string subKey, string? name) => Values.TryGetValue((subKey, name ?? ""), out var v) ? v as string : null;
    /// <inheritdoc />
    public void SetString(string subKey, string? name, string value) { Values[(subKey, name ?? "")] = value; WriteCount++; }
    /// <inheritdoc />
    public byte[]? GetBytes(string subKey, string name) => Values.TryGetValue((subKey, name), out var v) ? v as byte[] : null;
    /// <inheritdoc />
    public void DeleteValue(string subKey, string name) => Values.Remove((subKey, name));
    /// <inheritdoc />
    public void DeleteTree(string subKey)
    {
        foreach (var k in Values.Keys.Where(k => k.Key == subKey || k.Key.StartsWith(subKey + "\\", StringComparison.Ordinal)).ToList()) Values.Remove(k);
    }
}

/// <summary>
/// Registers the Application User Model ID that Windows toasts need for an unpackaged app:
/// <c>HKCU\Software\Classes\AppUserModelId\&lt;aumid&gt;</c> with DisplayName and IconUri.
/// </summary>
public sealed class AppUserModelIdRegistration
{
    /// <summary>The app's AUMID.</summary>
    public const string Aumid = "com.dbakp.taskfold.windows";
    private static readonly string Key = @"Software\Classes\AppUserModelId\" + Aumid;
    private readonly IRegistryStore registry;

    /// <summary>Creates the service over a registry store.</summary>
    public AppUserModelIdRegistration(IRegistryStore registry) => this.registry = registry;

    /// <summary>Writes DisplayName (and IconUri when given); only touches values that differ.</summary>
    public RegistrationChange Register(string displayName, string? iconPath = null)
    {
        var existed = registry.GetString(Key, "DisplayName") is not null;
        var changed = Ensure("DisplayName", displayName);
        if (!string.IsNullOrEmpty(iconPath)) changed |= Ensure("IconUri", iconPath);
        return !changed ? RegistrationChange.Unchanged : existed ? RegistrationChange.Repaired : RegistrationChange.Created;
    }

    /// <summary>Removes the registration.</summary>
    public void Unregister() => registry.DeleteTree(Key);

    private bool Ensure(string name, string value)
    {
        if (registry.GetString(Key, name) == value) return false;
        registry.SetString(Key, name, value);
        return true;
    }
}
