using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Player;
using SiloPlayer.Services;

internal static partial class SubtitleIdentityNativeFixture
{
    private static async Task VerifyAiCancellationAsync(StackPanel parent, Func<Task> showDialog, PlayerService service,
        PlaybackStartResponse session, MpvPlayer mpv, Wire wire)
    {
        var track = session.SubtitleUrls.Single(item => item.Index == 2);
        await service.SetSubtitleTrackAndPersistAsync(track.Index + 1, track.Language, track);
        var previousSid = mpv.GetPropertyDouble("sid");
        Require(previousSid > 0 && mpv.IsPaused, "the fixture establishes a real previous subtitle and user pause");
        var preferenceWrites = wire.PreferenceWrites;
        var path = Path.Combine(Program.ResultDirectory, "cancelled-ai-fixture.vtt");
        await File.WriteAllTextAsync(path, "WEBVTT\n\n");
        var owner = Call(service, "CaptureSubtitleOperationOwner", session);
        Set(service, "_liveSubtitleJobId", 77L);
        Set(service, "_liveSubtitleFileId", session.MediaFileId);
        Set(service, "_liveSubtitleFileLoadGeneration", Get(service, "_fileLoadGeneration"));
        Set(service, "_liveSubtitlePath", path);
        Set(service, "_preLiveSubtitleSid", (int)previousSid);
        Set(service, "_liveSubtitleOperationOwner", owner);
        using var cues = JsonDocument.Parse("""{"job_id":77,"cues":[{"start":0,"end":5,"text":"temporary translation"}]}""");
        Call(service, "ApplySubtitleTranslationCues", cues.RootElement);
        Require(mpv.GetPropertyDouble("sid") != previousSid && (int)Get(service, "_liveSubtitleSid")! > 0,
            "live AI cues displace the previous native subtitle");

        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = (IServiceProvider)field.GetValue(null)!;
        var toast = new ToastService();
        var container = new ToastContainer();
        parent.Children.Add(container);
        toast.Register(container, parent.DispatcherQueue);
        field.SetValue(null, new PresentationServices(previousServices, service, toast));
        wire.AiJobStatus = "cancelled";
        var statusEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.BeforeAiJob = () => { statusEntered.TrySetResult(); return releaseStatus.Task; };
        Task? showing = null;
        async Task SubmitAsync(string language)
        {
            showing = showDialog();
            await UntilAsync(() => AiDialogs(parent.XamlRoot).OfType<SubtitleAiDialog>().Any(dialog => dialog.IsLoaded));
            var dialog = AiDialogs(parent.XamlRoot).OfType<SubtitleAiDialog>().Single(item => item.IsLoaded);
            var target = (ComboBox)dialog.FindName("TargetLanguageComboBox");
            target.SelectedItem = target.Items.OfType<ComboBoxItem>().Single(item => item.Tag?.ToString() == language);
            var submit = (Button)dialog.FindName("SubmitButton");
            ((IInvokeProvider)new ButtonAutomationPeer(submit).GetPattern(PatternInterface.Invoke)).Invoke();
            await statusEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await showing.WaitAsync(TimeSpan.FromSeconds(4));
            showing = null;
        }
        try
        {
            await SubmitAsync("fr");
            Require(wire.AiStarts == 1 && wire.AiJobReads == 1 && (long)Get(service, "_liveSubtitleJobId")! == 77,
                "the initial job read is in flight immediately after dialog acceptance");

            // The server deduplicates the second translation without attaching live delivery.
            wire.AiStartJobId = 78;
            statusEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeAiJob = () => { statusEntered.TrySetResult(); return releaseSecond.Task; };
            await SubmitAsync("de");
            Require(wire.AiStarts == 2 && wire.AiJobReads == 2 && (long)Get(service, "_liveSubtitleJobId")! == 77 &&
                mpv.GetPropertyDouble("sid") == (int)Get(service, "_liveSubtitleSid")!,
                "a second running job is monitored independently without replacing live cues");

            // No terminal socket event arrives until after the first status read.
            releaseStatus.TrySetResult();
            await UntilAsync(() => (long)Get(service, "_liveSubtitleJobId")! == 0 &&
                AiDescendants(container).OfType<TextBlock>().Any(label => label.Text == "Subtitle processing failed"));
            Require(mpv.GetPropertyDouble("sid") == previousSid && mpv.IsPaused && !File.Exists(path) &&
                service.ActiveSubtitleServerIndex == track.Index && wire.PreferenceWrites == preferenceWrites && wire.AiInventoryReads == 0,
                "cancelled status restores the native subtitle and leaves pause, preference and stored inventory intact");
            using var late = JsonDocument.Parse("""{"job_id":77,"message":"Subtitle job was cancelled"}""");
            Call(service, "ApplySubtitleTranslationFailed", late.RootElement);
            await Task.Delay(125);
            Require(AiDescendants(container).OfType<TextBlock>().Count(label => label.Text == "Subtitle processing failed") == 1,
                "a late realtime failure does not notify twice");
            await MediaParityNativeFixture.CaptureAsync(parent, "playback-subtitle-job-cancellation.png");

            var newerOwner = Call(service, "CaptureSubtitleOperationOwner", session);
            Require(Call(service, "AcceptSubtitleAiJob", 79L, newerOwner) is true, "a newer job owns automatic selection");
            wire.AiJobStatus = "completed";
            wire.AiResultSubtitleId = 91;
            wire.DownloadedInventory = new() { Subtitles = [new() { Id = 91, Language = "de", Format = "srt" }] };
            releaseSecond.TrySetResult();
            await UntilAsync(() => session.SubtitleUrls.Any(row => row.Id == 91));
            Require(wire.AiInventoryReads == 1 && service.ActiveSubtitleServerIndex == track.Index &&
                mpv.GetPropertyDouble("sid") == previousSid && mpv.IsPaused && wire.PreferenceWrites == preferenceWrites,
                "an earlier non-live completion refreshes inventory without selecting or saving over a newer choice");
            Program.Log("PASS: independent job reconciliation restores a cancelled live track and retains earlier non-live results.");
        }
        finally
        {
            releaseStatus.TrySetResult();
            releaseSecond.TrySetResult();
            wire.BeforeAiJob = null;
            foreach (var dialog in AiDialogs(parent.XamlRoot)) dialog.Hide();
            if (showing != null) await showing.WaitAsync(TimeSpan.FromSeconds(4));
            lock (Get(service, "_liveSubtitleLock")!) Call(service, "ClearLiveSubtitleTranslationLocked", false);
            toast.Unregister();
            parent.Children.Remove(container);
            field.SetValue(null, previousServices);
        }

        static async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
            Require(condition(), "the fixture's expected subtitle state arrived");
        }
    }
}
