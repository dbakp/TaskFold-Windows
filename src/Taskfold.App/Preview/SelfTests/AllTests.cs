using Taskfold.App.Views.Rituals;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Runs every feature-area self test (see the file per area next to this one).</summary>
internal static class AllTests
{
    public static void Run()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        // TASKFOLD_SELFTEST_ONLY=drag runs just the drag checks while working on them.
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "drag") { DragTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "bulkedit") { BulkEditSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "redo") { RedoSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "swipe") { SwipeTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "holidays") { HolidayTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "places") { PlaceTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "popover") { TaskPopoverSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "finder") { FinderSearchSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "caladd") { CalendarAddTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "detailall") { DetailTests.Run(); TaskPopoverSelfTests.Run(); TaskPopoverLayoutTests.Run(); TaskTitleTests.Run(); NotesTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "dialog") { DialogSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "moremenu") { TaskPopoverLayoutTests.RunMoreMenuOnly(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "addmenu") { TaskPopoverLayoutTests.RunAddMenuOnly(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "popover2") { TaskPopoverLayoutTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "calboard") { CalendarBoardTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "timeblock") { TimeBlockingTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "editorfix") { TaskEditorFixTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "keys") { KeyboardSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "rowparts") { RowPartsTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "composer") { ComposerSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "motion") { MotionSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "cards") { CardPartsTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "datasafety") { DataSafetySelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "linkschips") { LinkTrayChipsSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "subtaskmenu") { SubtaskMenuSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "ringflight") { RingFlightSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "boardsel") { BoardSelectionSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "selcmds") { SelectionCommandsSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "someday") { SomedayListSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "quitsafety") { QuitSafetySelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "realmouse") { RealMouseSweepTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "reviewfix") { ReviewFixesSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "daily") { DailyTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "parityf") { ParityFSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "parsedecline") { ParseDeclineSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "planwire") { PlanningWiringSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "bsd") { BoardSelectionSelfTests.Run(); BoardDragSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "boarddrag") { BoardDragSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "boardadd") { BoardAddSelfTests.Run(); return; }
        if (System.Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_ONLY") == "boardscroll") { BoardScrollSelfTests.Run(); return; }
        BoardDragSelfTests.Run();   // first: it needs the window layout a fresh run gives
        BoardScrollSelfTests.Run();
        BoardAddSelfTests.Run();
        ReviewFixesSelfTests.Run();
        WorkspaceTests.Run();
        KeyboardSelfTests.Run();
        OrganizeTests.Run();
        RitualsTests.Run();
        DailyTests.Run();
        CalendarBoardTests.Run();
        BoardSelectionSelfTests.Run();
        SelectionCommandsSelfTests.Run();
        TimeBlockingTests.Run();
        CalendarAddTests.Run();
        SettingsTests.Run();
        PaletteTests.Run();
        OnboardingDataTests.Run();
        QuickAddTrayTests.Run();
        DialogSelfTests.Run();
        DetailTests.Run();
        TaskPopoverSelfTests.Run();
        TaskPopoverLayoutTests.Run();
        TaskTitleTests.Run();
        SmartWordsSelfTests.Run();
        ComposerSelfTests.Run();
        ParseDeclineSelfTests.Run();
        TaskEditorFixTests.Run();
        FinderSearchSelfTests.Run();
        NotesTests.Run();
        DragTests.Run();
        CalendarEventsTests.Run();
        CloudCalendarSelfTests.Run();
        WorkflowStarterSelfTests.Run();
        BriefingSelfTests.Run();
        ActivitySelfTests.Run();
        AgentsSelfTests.Run();
        PlatformSelfTests.Run();
        DistributionSelfTests.Run();
        TaskAttachmentsSelfTests.Run(Qa.Check);
        AudioCommentSelfTests.Run(Qa.Check);
        GoalsReviewSelfTests.Run();
        CommentImagePrintTests.Run();
        VoiceSelfTests.Run();
        WidgetSelfTests.Run();
        BulkEditSelfTests.Run();
        RowPartsTests.Run();
        CardPartsTests.Run();
        SubtaskMenuSelfTests.Run();
        RedoSelfTests.Run();
        SwipeTests.Run();
        HolidayTests.Run();
        PlaceTests.Run();
        TeamOrganizationSelfTests.Run(Qa.Check);
        TeamProjectManagementSelfTests.Run(Qa.Check);
        TeamProjectAdoptionSelfTests.Run(Qa.Check);
        TeamTemplateLibrarySelfTests.Run(Qa.Check);
        TeamWorkflowRunSelfTests.Run(Qa.Check);
        TeamTaskDeletionSelfTests.Run(Qa.Check);
        TeamTaskMoveSelfTests.Run(Qa.Check);
        TeamQueueSelfTests.Run(Qa.Check);
        TeamCompletionReviewSelfTests.Run(Qa.Check);
        TeamSelectionSelfTests.Run(Qa.Check);
        TeamInspectorSelfTests.Run(Qa.Check);
        ThemeTests.Run();
        MotionSelfTests.Run();
        RingFlightSelfTests.Run();
        DataSafetySelfTests.Run();
        LinkTrayChipsSelfTests.Run();
        SomedayListSelfTests.Run();
        QuitSafetySelfTests.Run();
        RealMouseSweepTests.Run();
        ParityFSelfTests.Run();
        PlanningWiringSelfTests.Run();
    }
}
