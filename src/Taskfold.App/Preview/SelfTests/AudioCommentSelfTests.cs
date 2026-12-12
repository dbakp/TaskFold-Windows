using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the audio comments panel: the real control, recording session, publisher and service over scripted devices and servers.</summary>
public static class AudioCommentSelfTests
{
    static string TextOf(Button b) => (b.Content as string ?? string.Join(" ", b.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text))).Trim();
    static Button? Btn(Control root, string text) => root.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => TextOf(b) == text);
    static bool Shows(Control root, string text) => root.GetLogicalDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains(text));
    static void Click(Control root, string text) { Btn(root, text)?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
    static void Settle(AudioRig r) { AudioRig.Until(() => true); System.Threading.Thread.Sleep(60); Dispatcher.UIThread.RunJobs(); }

    static void ToReview(AudioRig r)
    {
        Click(r.Panel, "Record"); AudioRig.Until(() => r.Panel.Session!.IsRecording);
        Click(r.Panel, "Stop recording"); AudioRig.Until(() => r.Panel.Session!.Draft.Clip is not null);
    }

    public static void Run(Action<bool, string> check)
    {
        var saved = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags();
            var flags = TeamFeatureFlags.Current;
            check(flags.AudioDraftsEnabled && flags.AudioPublishingEnabled && !flags.TeamAudioPublishingEnabled && !flags.AudioRestorationEnabled, "Audio switches match the Mac: personal drafts and publishing on, team publishing and restoration off");

            // ---- the list and playback
            var r = AudioRig.Sample();
            check(Shows(r.Panel, "Walkthrough of the new onboarding flow") && Shows(r.Panel, "Two things to change before Friday."), "Published comments list their captions");
            check(Shows(r.Panel, "1:14") && Shows(r.Panel, "0:19") && Shows(r.Panel, "0:41"), "Each comment shows its duration");
            check(Shows(r.Panel, "You") && Shows(r.Panel, "Priya Raman"), "Each comment names its author (You, or the person)");
            check(r.Panel.GetLogicalDescendants().OfType<Button>().Count(b => TextOf(b) == "Play") == 3, "Every comment has Play");
            check(r.Panel.GetLogicalDescendants().OfType<Button>().Count(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Remove this audio comment") == 2, "Only the author's own comments can be removed (not another person's in your Inbox task)");
            Click(r.Panel, "Play"); AudioRig.Until(() => r.Player.PlayingId is not null);
            check(r.Reader.Items.Any(i => i.Id == r.Player.PlayingId) && r.Reader.Downloads == 1, "Play downloads, verifies and plays the first comment");
            check(Btn(r.Panel, "Stop") is not null, "While playing the button says Stop");
            Click(r.Panel, "Stop"); AudioRig.Until(() => r.Player.PlayingId is null);
            check(r.Player.PlayingId is null, "Stop ends playback");
            Click(r.Panel, "Play"); AudioRig.Until(() => r.Player.Played.Count == 2);
            check(r.Reader.Downloads == 1, "A second play reuses the verified clip instead of downloading again");
            r.Player.Stop();

            var broken = AudioRig.Sample(x => x.Reader.FailDownload = true);
            Click(broken.Panel, "Play"); AudioRig.Until(() => broken.Service.Message.Length > 0);
            check(broken.Player.Played.Count == 0 && Shows(broken.Panel, "no longer available"), "A failed download plays nothing and says the conversation is unavailable");

            var mute = AudioRig.Sample(); mute.Player.IsAvailable = false;
            Click(mute.Panel, "Play"); AudioRig.Until(() => mute.Service.Message.Length > 0);
            check(Shows(mute.Panel, "can’t play audio comments"), "No audio device says so instead of failing silently");

            var remove = AudioRig.Sample();
            remove.Panel.GetLogicalDescendants().OfType<Button>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Remove this audio comment").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); AudioRig.Until(() => remove.Reader.Removed.Count == 1);
            check(remove.Reader.Removed.Count == 1 && remove.Service.Timeline(remove.Row).All(t => t.Id != remove.Reader.Removed[0]), "Remove asks the server and drops the row once confirmed");

            // ---- the timeline merge
            var timeline = r.Service.Timeline(r.Row);
            var merged = ConversationTimelineEntry.Merge([], timeline, CloudServices.Account, AudioRig.Target.TaskId, AudioRig.Target.Generation, "");
            check(merged.Count == 3 && merged.Select(m => m.Timestamp).SequenceEqual(merged.Select(m => m.Timestamp).Order(StringComparer.Ordinal)), "Audio entries merge into the timeline oldest first");
            check(ConversationTimelineEntry.Merge([], timeline, CloudServices.Account, AudioRig.Target.TaskId, Guid.NewGuid().ToString(), "").Count == 0, "Another task incarnation's audio never joins the timeline");

            // ---- recording and review
            var rec = AudioRig.Sample();
            check(Btn(rec.Panel, "Record") is not null && Shows(rec.Panel, "Up to 2 minutes."), "A personal task offers Record with the two-minute note");
            Click(rec.Panel, "Record"); AudioRig.Until(() => rec.Panel.Session!.IsRecording);
            check(rec.Recorder.Starts == 1 && Btn(rec.Panel, "Stop recording") is not null, "Record opens the recorder and offers Stop recording");
            Click(rec.Panel, "Stop recording"); AudioRig.Until(() => rec.Panel.Session!.Draft.Clip is not null);
            check(Shows(rec.Panel, "0:23 · AAC audio"), "Stopping checks the file and shows its duration in review");
            check(Btn(rec.Panel, "Play recording") is not null && Btn(rec.Panel, "Replace recording") is not null && Btn(rec.Panel, "Review who can listen") is not null, "Review offers Play, Replace and Review who can listen");
            _ = rec.Panel.PlayDraftAsync(); AudioRig.Until(() => rec.Player.PlayingId == "draft");
            check(rec.Player.PlayingId == "draft", "Review plays the reviewed recording before anything is published");
            rec.Player.Stop();
            rec.Panel.Discard();
            check(rec.Panel.Session!.Draft.Clip is null && Btn(rec.Panel, "Record") is not null, "Discard drops the recording and offers Record again");

            var denied = AudioRig.Sample(); denied.Recorder.Granted = false;
            Click(denied.Panel, "Record"); AudioRig.Until(() => denied.Panel.Session!.Notice.Length > 0);
            check(Shows(denied.Panel, "Microphone access is off") && Btn(denied.Panel, "Record") is not null, "Denied microphone access says so and keeps Record");

            var absent = AudioRig.Sample(); absent.Recorder.IsAvailable = false; absent.Recorder.UnavailableReason = "No microphone was found.";
            Click(absent.Panel, "Record"); AudioRig.Until(() => absent.Panel.Session!.Notice.Length > 0);
            check(Shows(absent.Panel, "No microphone was found.") && absent.Recorder.Starts == 0, "An unavailable recorder is reported and never started");
            var unavailable = new UnavailableAudioRecorder("Recording is only available in the Windows app.");
            check(!unavailable.IsAvailable && !unavailable.RequestAccessAsync().GetAwaiter().GetResult(), "The portable build's recorder reports itself unavailable");

            var paused = AudioRig.Make(publishingOn: false, arrange: x => x.Reader.Add("x", 5000, "2026-12-01T10:00:00Z"));
            ToReview(paused);
            check(Btn(paused.Panel, "Review who can listen") is null && Shows(paused.Panel, "Publishing is paused"), "With publishing off a recording can be reviewed but not published");

            // ---- publishing
            var pub = AudioRig.Sample(); ToReview(pub);
            Click(pub.Panel, "Review who can listen"); AudioRig.Until(() => pub.Publisher!.ReviewedApproval is not null);
            check(Shows(pub.Panel, "Only you can access this task.") && Shows(pub.Panel, "Downloaded copies cannot be recalled."), "Review who can listen shows the audience and the recall warning");
            var saved1 = pub.Publisher!.Journals();
            check(saved1.Count == 1 && saved1[0].Clip is not null && pub.Publishing.Calls.SequenceEqual(["review"]), "The recording is frozen in the journal before anything is published");
            Click(pub.Panel, "Publish to task"); AudioRig.Until(() => pub.Publisher!.State == AudioPublicationState.Published); Settle(pub);
            var after = pub.Publisher.Journals();
            check(after.Count == 1 && after[0].Receipt is not null && after[0].Clip is null, "A confirmed publication keeps only its receipt; the local audio is released");
            check(Shows(pub.Panel, "Published to this task."), "After publishing the panel says so and offers another recording");

            var lost = AudioRig.Sample(); ToReview(lost);
            Click(lost.Panel, "Review who can listen"); AudioRig.Until(() => lost.Publisher!.ReviewedApproval is not null);
            lost.Publishing.LoseNext = true;
            Click(lost.Panel, "Publish to task"); AudioRig.Until(() => lost.Publishing.Calls.Count(c => c.StartsWith("publish")) == 1); Settle(lost);
            check(Shows(lost.Panel, "Publication couldn’t be confirmed. Your private recording is preserved.") && Btn(lost.Panel, "Try again") is not null && Btn(lost.Panel, "Check status") is not null && Btn(lost.Panel, "Close original publication") is not null,
                "A lost reply keeps the recording and offers Try again, Check status and Close original publication");
            var pendingJournal = lost.Publisher!.Journals().Single();
            check(pendingJournal.IsPending && pendingJournal.Clip is not null && pendingJournal.Approval is not null, "The unconfirmed journal keeps the exact audio and the reviewed audience");
            Click(lost.Panel, "Try again"); AudioRig.Until(() => lost.Publisher!.State == AudioPublicationState.Published); Settle(lost);
            var sends = lost.Publishing.Calls.Where(c => c.StartsWith("publish")).ToList();
            check(sends.Count == 2 && sends.Distinct().Count() == 1, "Try again sends the same operation (never a second comment)");

            var reopened = AudioRig.Sample(); ToReview(reopened);
            Click(reopened.Panel, "Review who can listen"); AudioRig.Until(() => reopened.Publisher!.ReviewedApproval is not null);
            reopened.Publishing.LoseNext = true; Click(reopened.Panel, "Publish to task"); AudioRig.Until(() => reopened.Publishing.Calls.Count(c => c.StartsWith("publish")) == 1); Settle(reopened);
            var again = new AudioCommentsPanel(reopened.Row, new AudioAccess(AudioRig.Target, true), new AudioPanelSeams
            {
                Service = reopened.Service, Recorder = () => new FakeAudioRecorder(), Publisher = _ => reopened.Publisher, Account = () => AudioRig.Account, Who = (_, _) => "You",
            });
            again.LoadAsync().GetAwaiter().GetResult(); Dispatcher.UIThread.RunJobs();
            check(Btn(again, "Try again") is not null && Shows(again, "Not confirmed yet"), "Reopening the task finds the saved unconfirmed publication");

            var closing = AudioRig.Sample(); ToReview(closing);
            Click(closing.Panel, "Review who can listen"); AudioRig.Until(() => closing.Publisher!.ReviewedApproval is not null);
            closing.Publishing.LoseNext = true; Click(closing.Panel, "Publish to task"); AudioRig.Until(() => closing.Publishing.Calls.Count(c => c.StartsWith("publish")) == 1); Settle(closing);
            Click(closing.Panel, "Close original publication"); AudioRig.Until(() => closing.Publisher!.State == AudioPublicationState.Closed); Settle(closing);
            check(Shows(closing.Panel, "The original publication is closed. Your private recording is preserved."), "Closing the original publication says so");
            check(closing.Panel.Session!.Draft.Clip is not null && closing.Panel.Journal is null && Btn(closing.Panel, "Replace recording") is not null, "Closing the original publication returns the private recording to review");
            check(closing.Publisher!.Journals().Single().ClosedProof is not null, "The closed proof is saved with the journal");

            // ---- team and local
            var team = AudioRig.Sample(canRecord: false);
            check(Btn(team.Panel, "Record") is null && !Shows(team.Panel, "Up to 2 minutes.") && team.Panel.GetLogicalDescendants().OfType<Button>().Any(b => TextOf(b) == "Play"), "A task whose recording is off (team) hides recording but still plays published comments");
            var task = new System.Text.Json.Nodes.JsonObject { ["id"] = Guid.NewGuid().ToString(), ["task_generation"] = Guid.NewGuid().ToString(), ["project_id"] = Guid.NewGuid().ToString(), ["user_id"] = AudioRig.Account };
            var team2 = new System.Text.Json.Nodes.JsonObject { ["team_id"] = Guid.NewGuid().ToString(), ["id"] = task["project_id"]!.ToString(), ["user_id"] = "other" };
            check(!AudioCommentTaskAdmission.RecordingOffered(task, [team2]) && AudioCommentTaskAdmission.RecordingOffered(task, [new System.Text.Json.Nodes.JsonObject { ["id"] = task["project_id"]!.ToString() }]), "Team-project tasks do not offer recording; personal ones do");
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-selftest-audio" + Environment.ProcessId);
            var host = Fixtures.Host(dir);
            check(AudioAccess.For(host.Rows("tasks").First(), host) is null && AudioCommentsPanel.Build(host.Rows("tasks").First(), host) is null, "A local workspace has no audio panel (publishing needs an account)");
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
        finally { TeamFeatureFlags.Current = saved; }
    }
}
