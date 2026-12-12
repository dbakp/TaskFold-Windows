using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The assignee choices for a selection of shared tasks (the Mac's <c>TeamTaskBatchRecipientPicker</c>): only people who can edit every selected project,
/// so no member of the batch is assigned to someone who cannot work on it. The first project's context carries the catalog; the others narrow it.
/// </summary>
public sealed class IntersectingRecipientsService(ITeamTaskRecipientsService inner, IReadOnlyList<TeamTaskRecipientContext> projects) : ITeamTaskRecipientsService
{
    public async Task<TeamTaskRecipientCatalog> ReadAsync(TeamTaskRecipientContext context, CancellationToken ct = default)
    {
        var first = await inner.ReadAsync(context, ct).ConfigureAwait(false);
        var allowed = first.People.Select(p => p.Id).ToHashSet();
        foreach (var other in projects.Where(p => p.Project != context.Project))
        {
            var catalog = await inner.ReadAsync(other, ct).ConfigureAwait(false);
            allowed.IntersectWith(catalog.People.Select(p => p.Id));
        }
        allowed.Add(context.Account);
        var rows = new JsonArray();
        foreach (var person in first.People.Where(p => allowed.Contains(p.Id)))
            rows.Add(new JsonObject { ["user_id"] = person.Id, ["role"] = person.Role == TeamProjectRole.Manager ? "manager" : "editor", ["display_name"] = person.DisplayName });
        var raw = new JsonObject
        {
            ["recipient_protocol"] = 1, ["account"] = context.Account, ["team_id"] = context.Team, ["project_id"] = context.Project, ["access_token"] = context.AccessToken, ["recipients"] = rows,
        };
        return new TeamTaskRecipientCatalog(raw, context);
    }
}
