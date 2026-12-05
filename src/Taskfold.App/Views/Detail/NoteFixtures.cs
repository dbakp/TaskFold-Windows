using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>Invented notes, headings, reminders and pinned notes for the previews and self tests of the notes and inspector work.</summary>
public static class NoteFixtures
{
    /// <summary>A note using every block and inline style the formatting sheet writes.</summary>
    public const string Formatted =
        "# Launch plan\nThe **cache purge** must run *after* the redirects, and ~~the old banner~~ goes last.\n\n" +
        "## Before launch\n- Confirm the DNS records\n- List the old URLs\n  - Marketing pages\n- Run `purge --all` once\n\n" +
        "## Order of work\n1. Redirects\n2. Cache purge\n3. Announce\n\n" +
        "> Ask Maria to double-check the analytics tags.\n\nBrief: [launch brief](https://example.com/launch-brief)";

    static AppHost NewHost() => Preview.Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));

    static JsonObject Row(AppHost host, string title, string? project, string? text = null, int offset = 1)
    {
        var row = MutationCapture.NewTask(AppHost.LocalUserId, project, host.Today.AddDays(offset));
        row["title"] = title; row["description"] = text ?? "";
        row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-2));
        return row;
    }

    static string Commit(AppHost host, JsonObject row)
    {
        host.CommitAsync([new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row }]).GetAwaiter().GetResult();
        return row.Id();
    }

    static string Website(AppHost host) => host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch").Id();

    public static string NoteTask(AppHost host) => Commit(host, Row(host, "Relaunch runbook", Website(host), Formatted));

    public static string HeadingTask(AppHost host)
    {
        var row = Row(host, "Launch week", Website(host), "Everything below belongs to the launch.", 0);
        row["due_date"] = null; row["is_heading"] = true;
        return Commit(host, row);
    }

    /// <summary>A task carrying every reminder kind: planned, before, fixed, repeating (v2), interval (v3), and a place reminder set on another device.</summary>
    public static string ReminderTask(AppHost host)
    {
        var row = Row(host, "Pay the studio invoice", Website(host), "", 2);
        row["due_time"] = "09:30";
        ReminderSpec.SetPlanned(true, row);
        ReminderSpec.Append(ReminderSpec.Relative(-30), row);
        ReminderSpec.Append(ReminderSpec.Absolute(DateTimeOffset.Now.AddDays(1).AddHours(3), null, host.ZoneId), row);
        if (ReminderCalendarSchedule.Make("every Monday and Friday", "08:45", Wire.Day(host.Today), host.ZoneId) is { } calendar)
            ReminderSpec.Append(ReminderSpec.Recurring(calendar), row);
        if (ReminderIntervalSchedule.Create(DateTimeOffset.Now.AddHours(2), 90, 4) is { } interval)
            ReminderSpec.Append(ReminderSpec.Interval(interval), row);
        var specs = row["reminder_specs"] as JsonArray ?? new JsonArray();
        specs.Add(JsonNode.Parse("""{"version":6,"id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","kind":"location","channels":["local"],"enabled":true,"requested_name":"Studio","location_reference":{"version":1,"transition":"arrive","repeats":false}}"""));
        row["reminder_specs"] = specs;
        return Commit(host, row);
    }

    /// <summary>Pins two notes and returns the id of the formatted one.</summary>
    public static string PinnedNotes(AppHost host)
    {
        var first = NoteTask(host);
        var second = Commit(host, Row(host, "Packing list", null, "- Passport\n- Charger\n- Sunscreen"));
        var third = Commit(host, Row(host, "Idea: monthly review", null, "Try a short review on the last Friday of each month."));
        foreach (var id in new[] { first, second, third })
            if (Taskfold.Core.PinnedNotes.Change(id, true, host.Rows("view_orders"), host.UserId) is { } pin)
                host.CommitAsync([pin]).GetAwaiter().GetResult();
        return first;
    }

    static Window Wrap(Control content, double width, double height)
        => new() { Width = width, Height = height, Content = new Border { Background = K.Brush("Surface"), Child = content } };

    /// <summary>Preview screens: "notes", "heading", "reminders", "format", "format-preview", "reminder-repeat", "reminder-interval", "pinned", "pinned-note".</summary>
    public static Func<Window> Screen(string kind) => () =>
    {
        var host = NewHost();
        FeatureRegistry.Register();
        switch (kind)
        {
            case "notes": return DetailFixtures.Preview(NoteTask(host), null, false, 900);
            case "heading": return DetailFixtures.Preview(HeadingTask(host), null, false, 520);
            case "reminders": return DetailFixtures.Preview(ReminderTask(host), "reminders", false, 1300);
            case "format":
            case "format-preview":
            {
                var sheet = new NoteFormatSheet(Formatted, _ => System.Threading.Tasks.Task.FromResult<string?>(null));
                if (kind == "format-preview") sheet.ShowPreview(true);
                return Wrap(sheet, 560, 640);
            }
            case "reminder-repeat":
            case "reminder-interval":
            {
                var task = host.Find("tasks", ReminderTask(host))!;
                var spec = ReminderRows.Describe(task, host.Zone, DateTimeOffset.Now).First(r => r.Spec?.Kind == (kind == "reminder-repeat" ? "recurring" : "interval")).Spec!;
                var sheet = new ReminderSheet(ReminderDraft.Editing(spec, host.Zone, DateTimeOffset.Now), host.Zone, _ => System.Threading.Tasks.Task.FromResult<string?>(null));
                return Wrap(sheet, 520, 760);
            }
            case "pinned": PinnedNotes(host); return Wrap(new PinnedNotesView(), 560, 560);
            case "pinned-note": return Wrap(new PinnedNotesView(PinnedNotes(host)), 560, 680);
            default: throw new ArgumentException(kind);
        }
    };
}
