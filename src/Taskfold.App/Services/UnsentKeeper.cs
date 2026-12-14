using System;
using Taskfold.App.Views.Data;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// Keeps what a person typed into a task but has not saved yet (the Mac's editor sessions): the editor checkpoints into the encrypted recovery
/// vault while it is typed, drops the copy once the save is confirmed, and quitting writes what is still pending. Back up and restore lists
/// whatever is left under "Unsent task edits".
/// </summary>
public static class UnsentKeeper
{
    static RecoveryVault? _vault;
    static string _key = "";

    /// <summary>The vault of the open workspace (cached per account and data folder), or null when no workspace is open.</summary>
    public static RecoveryVault? Vault(AppHost host)
    {
        if (host.Mode == AccountMode.SignedOut || string.IsNullOrEmpty(host.UserId)) return null;
        var key = host.Paths.Backups + "|" + host.UserId;
        if (_vault is null || _key != key) { _vault = BackupView.Vault(host); _key = key; }
        return _vault;
    }

    /// <summary>Writes the copy. False when it could not be kept (the caller keeps the editor open or says so).</summary>
    public static bool Keep(AppHost host, UnsentEdit edit)
    {
        try
        {
            if (Vault(host) is not { } vault) return false;
            vault.SaveUnsent(edit);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Forgets the copy of a task (its save was confirmed).</summary>
    public static void Clear(AppHost host, string taskId)
    {
        try { Vault(host)?.DiscardUnsent(taskId); } catch (Exception) { /* a leftover copy is harmless: the list drops it when it matches the task */ }
    }

    /// <summary>True when the task already holds everything the copy has (it was saved after all), so the copy has nothing to give back.</summary>
    public static bool IsStale(AppHost host, UnsentEdit edit)
    {
        if (!string.IsNullOrWhiteSpace(edit.Comment)) return false;
        if (host.Find("tasks", edit.TaskId) is not { } task) return false;
        return (edit.Title is null || edit.Title.Trim() == task.StrOr("title").Trim()) && (edit.Notes is null || edit.Notes == task.StrOr("description"));
    }
}
