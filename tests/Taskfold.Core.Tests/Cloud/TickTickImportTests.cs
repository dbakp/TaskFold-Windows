using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class TickTickImportTests
{
    // A realistic TickTick backup: preamble with a multi-line status legend, quoted fields, commas and line breaks in content,
    // a checklist task, a subtask, a kanban column, a completed task, an unknown column and a weekday repeat.
    const string Backup = """"
"Date: 2026-11-30+0000"
"Version: 7.1"
"Status:
0 Normal
1 Completed
2 Archived"
"Folder Name","List Name","Title","Kind","Tags","Content","Is Check list","Start Date","Due Date","Reminder","Repeat","Priority","Status","Created Time","Completed Time","Order","Timezone","Is All Day","Is Floating","Column Name","Column Order","View Mode","taskId","parentId","Mystery Column"
"Work","Launch","Write the ""launch"" post","TEXT","blog, #writing","First line, with a comma
second line","N","2026-12-04T08:00:00+0000","2026-12-04T08:00:00+0000","TRIGGER:-PT30M","","5","0","2026-11-01T10:00:00+0000","","1024","Europe/Copenhagen","false","false","Doing","1","list","t1","","x"
"Work","Launch","Review copy","TEXT","","","N","","2026-12-05T23:00:00+0000","","","3","0","2026-11-02T10:00:00+0000","","2048","Europe/Copenhagen","true","false","Doing","1","list","t2","t1","x"
"Work","Launch","Old task","TEXT","","","N","","","","","0","2","2026-10-01T10:00:00+0000","2026-10-02T10:00:00+0000","3072","Europe/Copenhagen","true","false","","","list","t3","","x"
"","Personal","Pack for trip","CHECKLIST","","▫Passport
▪Charger
▫Socks","Y","","2026-12-10T00:00:00+0000","","RRULE:FREQ=WEEKLY;INTERVAL=1;BYDAY=MO,WE","1","0","2026-11-03T10:00:00+0000","","4096","Europe/Copenhagen","true","false","","","list","t4","","x"
"","Inbox","Call the dentist","TEXT","","","N","","","","","0","0","2026-11-04T10:00:00+0000","","5120","Europe/Copenhagen","true","false","","","list","t5","","x"
"","Personal","Water the plants","TEXT","","","N","","2026-12-02T23:00:00+0000","","RRULE:FREQ=DAILY;INTERVAL=3;BYDAY=MO,TU,WE,TH,FR","0","0","2026-11-05T10:00:00+0000","","6144","Europe/Copenhagen","true","false","","","list","t6","","x"
"""";

    static ImportTask Task(ImportPlan plan, string id) => plan.Tasks.First(t => t.Key.Id == id);

    [Fact]
    public void CsvParserHandlesPreambleQuotesAndNewlines()
    {
        var records = TickTickBackupImport.ParseCsv(Backup.Replace("\r\n", "\n"));
        Assert.Equal(["Date: 2026-11-30+0000"], records[0].Cells);
        Assert.Equal(["Status:\n0 Normal\n1 Completed\n2 Archived"], records[2].Cells);
        Assert.Equal(7, records[3].Line);
        Assert.Equal(25, records[3].Cells.Count);
        Assert.Equal("Write the \"launch\" post", records[4].Cells[2]);
        Assert.Equal("First line, with a comma\nsecond line", records[4].Cells[5]);
        Assert.Equal(10, records[5].Line);
        Assert.Equal(["c", "d\"e"], TickTickBackupImport.ParseCsv("a,b\r\nc,\"d\"\"e\"\r\n")[^1].Cells);
    }

    [Fact]
    public void CsvParserStripsByteOrderMarkAndKeepsStrayQuotes()
    {
        Assert.Equal(["a", "b"], TickTickBackupImport.ParseCsv("﻿a,b")[0].Cells);
        Assert.Equal(["ab\"c", "d"], TickTickBackupImport.ParseCsv("ab\"c,d")[0].Cells);
        Assert.Equal(["", "x"], TickTickBackupImport.ParseCsv("\"\",x")[0].Cells);
        Assert.Empty(TickTickBackupImport.ParseCsv(""));
    }

    [Fact]
    public void PlanMapsTheBackup()
    {
        var plan = TickTickBackupImport.Plan(Backup);
        // Folder -> parent project, list -> sub-project, Inbox -> no project, kanban column -> section.
        Assert.Equal(["Work", "Launch", "Personal"], plan.Projects.Select(p => p.Name));
        Assert.True(plan.Projects[0].IsGrouping);
        Assert.Equal(plan.Projects[0].Key, plan.Projects[1].ParentKey);
        Assert.Null(plan.Projects[2].ParentKey);
        Assert.Null(Task(plan, "t5").ProjectKey);
        Assert.Equal(["Doing"], plan.Sections.Select(s => s.Name));
        Assert.Equal(plan.Sections[0].Key, Task(plan, "t1").SectionKey);
        // Content, tags, priority (5 -> P1, 3 -> P2), time zone conversion.
        var t1 = Task(plan, "t1");
        Assert.Equal("Write the \"launch\" post", t1.Title);
        Assert.Equal("First line, with a comma\nsecond line", t1.Notes);
        Assert.Equal(1, t1.Priority);
        Assert.Equal(["blog", "writing", "from-ticktick"], t1.Labels);
        Assert.Equal("2026-12-04", t1.DueDate); Assert.Equal("09:00", t1.DueTime);
        Assert.Equal([new ImportReminder(BeforeMinutes: 30)], t1.Reminders);
        Assert.Equal(2, Task(plan, "t2").Priority);
        Assert.Equal("2026-12-06", Task(plan, "t2").DueDate); Assert.Null(Task(plan, "t2").DueTime); // all-day in Copenhagen
        Assert.Equal(t1.Key, Task(plan, "t2").ParentKey);
        Assert.Null(Task(plan, "t2").ProjectKey);
        // Checklist items become subtasks; the done one is kept done.
        var items = plan.Tasks.Where(t => t.ParentKey == Task(plan, "t4").Key).ToList();
        Assert.Equal(["Passport", "Charger", "Socks"], items.Select(t => t.Title));
        Assert.Equal([false, true, false], items.Select(t => t.Completed));
        Assert.Equal("", Task(plan, "t4").Notes);
        // Weekly Mon+Wed is exact; completed is skipped; the habits note is present.
        Assert.Equal([1, 3], Task(plan, "t4").Recurrence!["daysOfWeek"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.DoesNotContain(plan.Tasks, t => t.Key.Id == "t3");
        Assert.Equal(1, plan.CompletedSkipped);
        Assert.Contains(plan.Notes, n => n.Contains("Habits"));
        Assert.Equal(8, plan.Tasks.Count);
    }

    [Fact]
    public void CompletedRowsAreKeptOnRequest()
    {
        var plan = TickTickBackupImport.Plan(Backup, new TickTickImportOptions { IncludeCompleted = true });
        var old = Task(plan, "t3");
        Assert.True(old.Completed);
        Assert.Equal("2026-10-02", old.CompletedAt);
        Assert.Equal(0, plan.CompletedSkipped);
        Assert.DoesNotContain("from-ticktick", TickTickBackupImport.Plan(Backup, new TickTickImportOptions { SourceLabel = null }).Tasks.SelectMany(t => t.Labels));
    }

    [Fact]
    public void EveryThirdWeekdayNeedsALookAndIsInNotes()
    {
        var plan = TickTickBackupImport.Plan(Backup);
        var plants = Task(plan, "t6");
        Assert.Null(plants.Recurrence);
        Assert.Contains("Repeats: RRULE:FREQ=DAILY;INTERVAL=3;BYDAY=MO,TU,WE,TH,FR", plants.Notes);
        Assert.Single(plan.Warnings, w => w.Key == plants.Key);
        Assert.Contains(plan.Preview().Warnings, w => w.Text.Contains("Water the plants"));
    }

    [Fact]
    public void ToleratesMissingColumnsAndRejectsNonBackups()
    {
        const string minimal = "\"Folder Name\",\"List Name\",\"Title\"\n\"\",\"Inbox\",\"Only title\"\n\"\",\"Inbox\",\"\"\n";
        var plan = TickTickBackupImport.Plan(minimal);
        Assert.Equal(["Only title"], plan.Tasks.Select(t => t.Title));
        Assert.Equal(4, plan.Tasks[0].Priority);
        Assert.NotEqual("", plan.Tasks[0].Key.Id);
        Assert.Equal(plan.Tasks[0].Key, TickTickBackupImport.Plan(minimal).Tasks[0].Key); // hashed id is stable
        Assert.Equal("This isn't a TickTick backup file.", Assert.Throws<TickTickBackupException>(() => TickTickBackupImport.Plan("{\"not\": \"csv\"}\nhello")).Message);
        Assert.Equal(2, Assert.Throws<TickTickBackupException>(() => TickTickBackupImport.Plan("\"Date: x\"\n\"A\",\"B\",\"C\"\n")).Line);
        Assert.Equal(2, Assert.Throws<TickTickBackupException>(() => TickTickBackupImport.Plan("\"Title\",\"List Name\"\n\"open quote,x\n")).Line);
        Assert.Equal("A quoted field starting on this line never closes.", Assert.Throws<TickTickBackupException>(() => TickTickBackupImport.ParseCsv("a,\"b")).Message);
    }

    [Fact]
    public void ReminderAndRepeatParsing()
    {
        Assert.Equal(30, TickTickBackupImport.ReminderMinutes("TRIGGER:-PT30M"));
        Assert.Equal(0, TickTickBackupImport.ReminderMinutes("TRIGGER:PT0S"));
        Assert.Equal(1440 + 540, TickTickBackupImport.ReminderMinutes("TRIGGER:-P1DT9H"));
        Assert.Equal(7 * 1440, TickTickBackupImport.ReminderMinutes("-P1W"));
        Assert.Null(TickTickBackupImport.ReminderMinutes("TRIGGER:PT5M")); // after the due time
        Assert.Null(TickTickBackupImport.ReminderMinutes("later"));
        Assert.Null(TickTickBackupImport.ReminderMinutes("-P1H")); // hours need the T designator
        var rule = TickTickBackupImport.ParseRepeat("RRULE:FREQ=MONTHLY;BYDAY=-1FR", null);
        Assert.Equal([new ImportWeekday(5, -1)], rule!.Weekdays);
        var pattern = rule.Pattern().Pattern!;
        Assert.Equal("monthly", pattern["type"]!.GetValue<string>());
        Assert.Equal(5, pattern["weekday"]!.GetValue<int>());
        Assert.Equal(-1, pattern["weekdayOrdinal"]!.GetValue<int>());
        var yearly = TickTickBackupImport.ParseRepeat("RRULE:FREQ=YEARLY;INTERVAL=1;UNTIL=20281231T000000Z", "2026-12-24")!.Pattern().Pattern!;
        Assert.Equal("2028-12-31", yearly["endDate"]!.GetValue<string>());
        Assert.Equal(12, yearly["monthOfYear"]!.GetValue<int>());
        Assert.Equal(24, yearly["dayOfMonth"]!.GetValue<int>());
        Assert.Null(TickTickBackupImport.ParseRepeat("ERULE:NAME=CUSTOM;FREQ=DAILY;TT_SKIP=HOLIDAY", null));
        Assert.Null(TickTickBackupImport.ParseRepeat("RRULE:FREQ=HOURLY", null));
        Assert.Null(TickTickBackupImport.ParseRepeat("RRULE:FREQ=DAILY;BYHOUR=9", null));
        Assert.Equal("it repeats on the last days of the month", TickTickBackupImport.ParseRepeat("RRULE:FREQ=MONTHLY;BYMONTHDAY=-1", null)!.Pattern().Reason);
    }

    [Fact]
    public void DatesAreReadInTheRowsOwnZone()
    {
        Assert.Equal(new ImportDateTime("2026-12-04", "09:00"), TickTickBackupImport.ParseDate("2026-12-04T08:00:00+0000", "Europe/Copenhagen", false, false));
        Assert.Equal(new ImportDateTime("2026-12-06", "00:00"), TickTickBackupImport.ParseDate("2026-12-05T23:00:00+0000", "Europe/Copenhagen", false, true));
        Assert.Equal(new ImportDateTime("2026-12-04", "08:00"), TickTickBackupImport.ParseDate("2026-12-04T08:00:00+0000", "Europe/Copenhagen", true, false)); // floating keeps the literal
        Assert.Equal(new ImportDateTime("2026-12-04", "08:00"), TickTickBackupImport.ParseDate("2026-12-04T08:00:00Z", "Not/AZone", false, false));
        Assert.Equal(new ImportDateTime("2026-12-04", "13:30"), TickTickBackupImport.ParseDate("2026-12-04T08:00:00+0000", "Asia/Kolkata", false, false));
        Assert.Equal(new ImportDateTime("2026-12-04"), TickTickBackupImport.ParseDate("2026-12-04", "", false, true));
        Assert.Null(TickTickBackupImport.ParseDate("soon", "", false, true));
        Assert.Null(TickTickBackupImport.ParseDate("2026-13-45", "", false, true));
    }

    [Fact]
    public void ChecklistsAcceptBothMarkerFamiliesAndPriorityMaps()
    {
        var items = TickTickBackupImport.ChecklistItems("▫ One\r\n- [x] Two\n\n- [ ] Three\n* Four\n✅Five");
        Assert.Equal([("One", false), ("Two", true), ("Three", false), ("Four", false), ("Five", true)], items);
        Assert.Equal([1, 1, 2, 2, 3, 3, 4, 4, 4], new[] { "5", "9", "3", "4", "1", "2", "0", "", "x" }.Select(TickTickBackupImport.PriorityOf));
    }

    [Fact]
    public void WarnsAboutOrphansDuplicatesAndUntitledRows()
    {
        const string csv = "\"Folder Name\",\"List Name\",\"Title\",\"taskId\",\"parentId\",\"Reminder\",\"Due Date\"\n"
            + "\"\",\"\",\"A\",\"1\",\"gone\",\"TRIGGER:-PT5M\",\"\"\n"
            + "\"\",\"\",\"B\",\"1\",\"\",\"\",\"\"\n"
            + "\"\",\"\",\"\",\"2\",\"\",\"\",\"\"\n"
            + "\"\",\"\",\"C\",\"3\",\"\",\"nonsense\",\"2026-12-01\"\n"
            + "single\n";
        var plan = TickTickBackupImport.Plan(csv);
        Assert.Equal(["A", "C"], plan.Tasks.Select(t => t.Title));
        var text = plan.Warnings.Select(w => w.Message).ToList();
        Assert.Contains(text, w => w.Contains("parent task isn't in the backup"));
        Assert.Contains(text, w => w.Contains("repeats an earlier task id"));
        Assert.Contains(text, w => w.Contains("has no title"));
        Assert.Contains(text, w => w.Contains("reminder but no date"));
        Assert.Contains(text, w => w.Contains("(nonsense) can't be read"));
        Assert.Contains(text, w => w.Contains("isn't a task row"));
    }
}
