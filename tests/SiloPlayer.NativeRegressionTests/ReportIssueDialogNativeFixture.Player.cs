using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Dialogs;

/// <summary>
/// The report from the player (official #5579 at bc17dc056: playback/WatchIssueReport.tsx, VideoPlayer.tsx
/// handleReportProblem): the episode named with the position, the playback line, no version picker, the playback fields in
/// the sent body, and the pause rule (pause playing video unless in a watch party; resume only that pause, not after
/// View issue). The actual player route is checked in native-more-menu.
/// </summary>
internal static partial class ReportIssueDialogNativeFixture
{
    private static async Task PlayerAsync(Frame frame, IssuesApi api, IssueStatusStore store, AccessibilityService accessibility, Wire wire, int width, string suffix = "")
    {
        wire.Reset();
        var playback = new ReportIssuePlayback("sess-player", 754321.6, "12", PlayerIssueReport.Observations(-0.25, 7, "d3d11va"));
        var model = new ReportIssueViewModel(api, store, "episode", "c-episode",
            PlayerIssueReport.Subject("episode", "c-episode", "Behind Us, a Cliff", "1883", 1, 2), Versions(), "11", playback);
        var dialog = new ReportIssueDialog(model, accessibility) { XamlRoot = frame.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await Until(() => model.StatusState == ReportIssueStatusState.Ready && dialog.IsLoaded);
            await Task.Delay(250); dialog.UpdateLayout();
            Require(Texts(dialog).Contains("1883 · S01E02 · Behind Us, a Cliff · at 12:34") &&
                Texts(dialog).Contains("Playback details (version and timestamp) are included. Only you and the admins can see your report."),
                "the player's subject and playback line: " + string.Join(" | ", Texts(dialog)));
            Require(!Descendants(dialog).OfType<ComboBox>().Any(Shown), "the player's report has no version picker");
            await RequireLayout(frame, dialog, width, "player" + suffix);
            await Capture(dialog, $"report-issue-player{suffix}-{width}.png");

            Press(dialog, "Subtitles");
            await Until(() => Command(dialog, "PrimaryButton").IsEnabled);
            Invoke(Command(dialog, "PrimaryButton"));
            await Until(() => dialog.Model.Created != null);
            var body = wire.Created.Single();
            var observations = body.GetProperty("client_observations");
            Require(body.GetProperty("target").GetProperty("kind").GetString() == "episode" && body.GetProperty("target").GetProperty("content_id").GetString() == "c-episode" &&
                body.GetProperty("playback_session_id").GetString() == "sess-player" && body.GetProperty("position_ms").GetInt64() == 754322 &&
                body.GetProperty("media_file_id").GetString() == "12" && observations.GetProperty("decode_engine").GetString() == "mpv:d3d11va" &&
                observations.GetProperty("dropped_frames").GetInt64() == 7 && observations.GetProperty("subtitle_delay_ms").GetInt64() == -250,
                "the player's sent body: " + body);
            await Until(() => Text(Command(dialog, "PrimaryButton")) == "View issue");
            Invoke(Command(dialog, "CloseButton"));
            await showing;
            Program.Log($"PASS: the player's report at {width}px names the episode at its position, says playback details are included, has no version picker and sends the playback.");
        }
        finally { dialog.Hide(); await Task.Delay(150); }

        // The pause rule, as the player applies it around the dialog.
        foreach (var (paused, party, view, pauses, resumes) in new[]
        {
            (false, false, false, 1, 1), (false, true, false, 0, 0), (true, false, false, 0, 0), (true, true, false, 0, 0), (false, false, true, 1, 0),
        })
        {
            var player = new FakePlayer(paused);
            var made = PlayerIssueReport.PauseForReport(player.Paused, party, player.Pause);
            PlayerIssueReport.ResumeAfterReport(made, view, samePlayback: true, player.Paused, player.Resume);
            Require(player.Pauses == pauses && player.Resumes == resumes && player.Paused == (paused || (view && pauses == 1)),
                $"pause rule (paused {paused}, watch party {party}, view issue {view}): {player.Pauses} pauses, {player.Resumes} resumes");
        }
        Program.Log("PASS: the player's report pauses playing video outside a watch party and resumes only its own pause, not after View issue.");
    }

    private sealed class FakePlayer(bool paused)
    {
        public bool Paused { get; private set; } = paused;
        public int Pauses { get; private set; }
        public int Resumes { get; private set; }
        public void Pause() { Pauses++; Paused = true; }
        public void Resume() { Resumes++; Paused = false; }
    }
}
