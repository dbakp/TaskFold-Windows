using System.Text.Json.Nodes;

namespace Taskfold.Core;

public sealed partial class Backend
{
    /// <summary>Calls a Supabase edge function (<c>POST /functions/v1/{name}</c>) with the signed-in session and returns the JSON object it answers with.</summary>
    public async Task<JsonObject> InvokeFunctionAsync(string name, JsonObject body, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) throw new ArgumentException("Not a function name.", nameof(name));
        var text = await RequestAsync(HttpMethod.Post, "/functions/v1/" + name, body, true, null, ct, timeout: timeout ?? DefaultTimeout).ConfigureAwait(false);
        return Rec.Parse(text) as JsonObject ?? throw new BackendException(BackendErrorKind.Rejected, "The service answered in a way Taskfold could not read.");
    }

    /// <summary>The Todoist import edge function (<c>import-todoist</c>); it can run for several minutes.</summary>
    public Task<JsonObject> ImportTodoistAsync(TodoistImportFlow.Request request, CancellationToken ct = default)
        => InvokeFunctionAsync("import-todoist", request.Body(), TimeSpan.FromSeconds(240), ct);
}
