using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The four bundled, account-free workflow definitions (Swift <c>WorkflowStarter</c>). Opening one only previews a reusable copy; the ordinary
/// save and run flows keep their workspace checks and fresh identities. No dates, repeats or reminders are invented.
/// </summary>
public sealed class WorkflowStarter
{
    public static readonly WorkflowStarter WeeklyReset = new("weeklyReset", "Weekly reset", "Clear loose ends and choose what matters next.", "arrow.triangle.2.circlepath");
    public static readonly WorkflowStarter ProjectKickoff = new("projectKickoff", "Project kickoff", "Turn an idea into a clear first milestone.", "flag");
    public static readonly WorkflowStarter MeetingFollowUp = new("meetingFollowUp", "Meeting follow-up", "Capture decisions and turn discussion into action.", "bubble.left.and.bubble.right");
    public static readonly WorkflowStarter TripPreparation = new("tripPreparation", "Trip preparation", "Keep bookings, documents and departure details together.", "suitcase");

    /// <summary>All starters in display order.</summary>
    public static IReadOnlyList<WorkflowStarter> All { get; } = [WeeklyReset, ProjectKickoff, MeetingFollowUp, TripPreparation];

    /// <summary>Stable identifier (the Swift raw value).</summary>
    public string Id { get; }
    public string Name { get; }
    public string Summary { get; }
    /// <summary>The Mac's SF Symbol name; the Windows view maps it to a Fluent icon.</summary>
    public string Symbol { get; }

    WorkflowStarter(string id, string name, string summary, string symbol) { Id = id; Name = name; Summary = summary; Symbol = symbol; }

    /// <summary>Starters whose name or summary contains the trimmed query (case, accent and width insensitive); an empty query returns all.</summary>
    public static IReadOnlyList<WorkflowStarter> Matching(string? query)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return All;
        bool Has(string text) => CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth) >= 0;
        return All.Where(s => Has(s.Name) || Has(s.Summary)).ToList();
    }

    sealed record Section(string Name, (string Title, string Note, int Minutes)[] Steps);

    static readonly Section[] WeeklyResetSections =
    [
        new("Clear the decks", [
            ("Collect loose tasks", "Check your notes and messages. Capture anything that still needs action.", 10),
            ("Review the Inbox", "Give each task a next step, a project or a deliberate decision to let it go.", 10),
            ("Close last week", "Review unfinished work. Reschedule consciously and archive finished projects.", 10)]),
        new("Shape the week", [
            ("Review the calendar", "Look for commitments, deadlines and time you need to protect.", 5),
            ("Choose three outcomes", "Write down the few results that would make this a good week.", 10),
            ("Plan the first next step", "Choose one concrete action for each outcome and give it a realistic place in your day.", 10)]),
    ];

    static readonly Section[] ProjectKickoffSections =
    [
        new("Define the work", [
            ("Write the outcome", "Describe what will be different when this project is finished.", 15),
            ("Define done", "List the acceptance criteria and what is outside the scope.", 15),
            ("Identify dependencies", "Note the people, decisions and materials needed before work can move forward.", 10)]),
        new("Make a start", [
            ("Choose the first milestone", "Pick a small, useful result that can be reviewed early.", 15),
            ("Break down the next actions", "Use specific actions with a clear result. Add owners or dates when ready.", 20),
            ("Schedule a review", "Choose when to check progress and decide what comes next.", 5)]),
    ];

    static readonly Section[] MeetingFollowUpSections =
    [
        new("Capture", [
            ("Summarize the decisions", "Record what was agreed and why. Link the relevant notes in this task.", 10),
            ("List the open questions", "Separate unresolved questions from decisions already made.", 5)]),
        new("Follow through", [
            ("Confirm the next actions", "Make each action concrete, then agree an owner and a realistic due date.", 10),
            ("Share the follow-up", "Send the decisions, open questions and next actions to the relevant people.", 10),
            ("Set a progress check", "Choose when to revisit outstanding actions and dependencies.", 5)]),
    ];

    static readonly Section[] TripPreparationSections =
    [
        new("Before you go", [
            ("Confirm the itinerary", "Check dates, bookings, arrival times and cancellation details.", 15),
            ("Check travel documents", "Check the requirements for your destination and that your documents are valid.", 15),
            ("Plan transport and arrival", "Keep transfer details and arrival instructions somewhere easy to find.", 10)]),
        new("Ready to leave", [
            ("Make a packing checklist", "Include essentials, chargers and anything specific to the trip.", 15),
            ("Save useful details offline", "Keep the information you need accessible without a connection.", 10),
            ("Check departure essentials", "Review the itinerary, documents, keys and transport before leaving.", 5)]),
    ];

    /// <summary>The template document: version 1, kind project, one project, its sections and flat tasks with notes and estimates.</summary>
    public JsonObject Document()
    {
        var sections = Id switch
        {
            "weeklyReset" => WeeklyResetSections,
            "projectKickoff" => ProjectKickoffSections,
            "meetingFollowUp" => MeetingFollowUpSections,
            _ => TripPreparationSections,
        };
        const string project = "starter-project";
        var sectionRows = new JsonArray(); var taskRows = new JsonArray();
        for (var index = 0; index < sections.Length; index++)
        {
            var sectionId = "starter-section-" + index;
            sectionRows.Add(new JsonObject { ["id"] = sectionId, ["name"] = sections[index].Name, ["project_id"] = project, ["order_index"] = index });
            for (var step = 0; step < sections[index].Steps.Length; step++)
            {
                var (title, note, minutes) = sections[index].Steps[step];
                taskRows.Add(new JsonObject
                {
                    ["id"] = "starter-task-" + index + "-" + step, ["title"] = title, ["description"] = note, ["project_id"] = project, ["section_id"] = sectionId,
                    ["priority"] = 4, ["duration_minutes"] = minutes, ["labels"] = new JsonArray(), ["subtasks"] = new JsonArray(),
                });
            }
        }
        return new JsonObject
        {
            ["version"] = 1, ["kind"] = "project",
            ["projects"] = new JsonArray(new JsonObject { ["id"] = project, ["name"] = Name, ["description"] = Summary, ["color"] = "#8b5cf6", ["order_index"] = 0 }),
            ["sections"] = sectionRows, ["tasks"] = taskRows,
        };
    }

    /// <summary>The validated shareable file for this starter.</summary>
    public ProjectTemplateFile File(ProjectTemplateHooks? hooks = null) => new(Name, Document(), hooks);
}
