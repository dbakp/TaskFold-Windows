using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// Binds the Core completion menus (<see cref="QuickCompletionMenu"/>) to the app's own quick-entry parser, so the menu previews exactly what Enter will do.
/// The directory is the open workspace: projects, sections, labels, and the people of shared projects for <c>+person</c>.
/// </summary>
public static class QuickCompletionAdapter
{
    /// <summary>The directory a menu draws from.</summary>
    public static QuickCompletionContext Context(AppHost host, string? currentProject)
        => new()
        {
            Projects = host.Rows("projects").ToList(), Sections = host.Rows("sections").ToList(), Labels = host.Rows("labels").ToList(),
            Members = MemberDirectory.ForEntry(host).ToDictionary(p => p.Key, p => (IReadOnlyList<JsonObject>)p.Value),
            CurrentProject = currentProject ?? "",
        };

    /// <summary>The real parser behind the <see cref="QuickCompletionParser"/> seam.</summary>
    public static QuickCompletionParser Parser(AppHost host, bool planning, JsonObject? task = null)
        => (input, disabled, context) =>
        {
            var entryContext = new QuickEntryContext
            {
                Projects = context.Projects.ToList(), Sections = context.Sections.ToList(), Labels = context.Labels.ToList(),
                Members = context.Members.ToDictionary(p => p.Key, p => p.Value.ToList()), CurrentProject = context.CurrentProject, CurrentUser = host.UserId, Planning = planning, DatePreferences = TaskActions.DateWords(host),
            };
            var entry = new QuickEntry(input, DateTimeOffset.Now, host.Zone, new HashSet<string>(disabled), entryContext, task);
            return new QuickParseResult
            {
                Title = entry.Title,
                Updates = entry.Updates.ToDictionary(p => p.Key, p => p.Value),
                Tokens = entry.Tokens.Select(t => new QuickParseToken(t.Group, t.Text, t.Label)).ToList(),
                Warnings = entry.Warnings,
                ReferenceProjectBlocked = entry.ReferenceProjectBlocked,
            };
        };

    /// <summary>The menu for the text and caret. <paramref name="planning"/> lets "this evening" and "someday" be offered (capture surfaces only).</summary>
    public static QuickCompletionMenu Menu(AppHost host, string input, int caret, string? currentProject, bool planning, IReadOnlySet<string>? disabled = null, JsonObject? task = null)
        => new(input, Parser(host, planning, task), Recurrence.Summary, caret, Context(host, currentProject), disabled);
}
