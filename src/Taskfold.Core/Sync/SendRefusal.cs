namespace Taskfold.Core;

/// <summary>
/// A queued change the server refuses for a reason retrying cannot fix (a constraint, a missing parent) must never hold
/// back the read that shows server data. The refused change stays queued and the user is told about it.
/// Port of the Mac's <c>SendRefusal</c> (SyncScheduling.swift).
/// </summary>
public static class SendRefusal
{
    /// <summary>True for a plain server refusal. Conflicts, sign-in, transport and workspace-access errors have their own handling.</summary>
    public static bool IsRefusal(BackendException e) => e.Kind is BackendErrorKind.Rejected or BackendErrorKind.InvalidRequest;

    /// <summary>
    /// Moves a refused head behind the others so independent changes still reach the server. Changes to the same record
    /// keep their order, and nothing moves unless some write behind the head has not been refused. Null when it must stay put.
    /// </summary>
    public static List<Mutation>? Rotated(IReadOnlyList<Mutation> pending, IReadOnlySet<string> refused)
    {
        if (pending.Count < 2) return null;
        var head = pending[0];
        if (!refused.Contains(head.Id)) return null;
        var rest = pending.Skip(1).ToList();
        if (!rest.Any(m => !refused.Contains(m.Id))) return null;
        if (rest.Any(m => m.Table == head.Table && string.Equals(m.RecordId, head.RecordId, StringComparison.OrdinalIgnoreCase))) return null;
        rest.Add(head);
        return rest;
    }

    public static string Notice(int refused, string reason)
    {
        var noun = refused == 1 ? "1 saved change" : $"{refused} saved changes";
        var verb = refused == 1 ? "stays" : "stay";
        var why = string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason})";
        return $"{noun} couldn't be applied by the server and {verb} on this device{why}. Everything else is up to date.";
    }
}
