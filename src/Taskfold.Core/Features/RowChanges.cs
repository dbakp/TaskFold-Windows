using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Local replay of queued writes onto a snapshot (the subset the feature ports need).</summary>
public static class RowChanges
{
    /// <summary>POST upserts the fields into the row with that id (a retried insert never duplicates), PATCH merges, DELETE removes.</summary>
    public static void Apply(Snapshot snapshot, Mutation change)
    {
        var rows = snapshot.Rows(change.Table);
        var index = rows.FindIndex(r => r.Id() == change.RecordId);
        if (change.Method == Mutation.Delete) { if (index >= 0) rows.RemoveAt(index); return; }
        if (index < 0)
        {
            if (change.Method == Mutation.Patch) return;
            var created = new JsonObject();
            foreach (var (k, v) in change.Fields) created[k] = v?.DeepClone();
            rows.Add(created);
            return;
        }
        foreach (var (k, v) in change.Fields) rows[index][k] = v?.DeepClone();
    }
}
