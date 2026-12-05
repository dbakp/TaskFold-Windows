using System;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>The real per-user registry (HKEY_CURRENT_USER). Windows only.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsRegistryStore : IRegistryStore
{
    /// <inheritdoc />
    public string? GetString(string subKey, string? name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(name ?? "") as string;
    }

    /// <inheritdoc />
    public void SetString(string subKey, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
        key.SetValue(name ?? "", value, RegistryValueKind.String);
    }

    /// <inheritdoc />
    public byte[]? GetBytes(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(name) as byte[];
    }

    /// <inheritdoc />
    public void DeleteValue(string subKey, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    /// <inheritdoc />
    public void DeleteTree(string subKey) => Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
}
