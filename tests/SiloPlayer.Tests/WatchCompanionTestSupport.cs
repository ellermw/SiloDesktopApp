using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.WatchCompanion;

namespace SiloPlayer.Tests;

/// <summary>A scripted Watch Companion server that records what it was asked.</summary>
internal sealed class FakeCompanionApi : IWatchCompanionApi
{
    public Func<Task<WatchCompanionCapability>> OnCapability { get; set; } = () => Task.FromResult(Capability());
    public Func<int, Task<WatchDialogueLines>> OnLines { get; set; } = _ => Task.FromResult(Lines("The tide turns soon."));
    public Func<WatchCompanionReadRequest, Task<WatchCompanionSections>> OnSections { get; set; } = _ => Task.FromResult(Sections());
    public Func<WatchRecapRequest, Task<WatchRecapSection>> OnRecap { get; set; } = _ => Task.FromResult(Section(WatchCompanionStates.Preparing));
    public Func<string?, Task<WatchEarlierEpisodes>> OnEarlier { get; set; } = _ => Task.FromResult(new WatchEarlierEpisodes());
    public Func<WatchQuestion, CancellationToken, Task<WatchAnswer>> OnAsk { get; set; } = (_, _) => Task.FromResult(new WatchAnswer { State = "ready" });

    public int CapabilityReads;
    public readonly List<(int At, string? Language)> LineReads = [];
    public readonly List<WatchCompanionReadRequest> SectionReads = [];
    public readonly List<WatchRecapRequest> Recaps = [];
    public readonly List<string?> EarlierReads = [];
    public readonly List<(WatchQuestion Question, CancellationToken Token)> Questions = [];

    public Task<WatchCompanionCapability> GetCapabilityAsync(ApiIdentityContext owner, CancellationToken ct) { CapabilityReads++; return OnCapability(); }
    public Task<WatchDialogueLines> GetDialogueLinesAsync(ApiIdentityContext owner, string contentId, int fileId, int atSeconds, string? language, CancellationToken ct)
    { LineReads.Add((atSeconds, language)); return OnLines(atSeconds); }
    public Task<WatchCompanionSections> GetSectionsAsync(ApiIdentityContext owner, WatchCompanionReadRequest request, CancellationToken ct)
    { SectionReads.Add(request); return OnSections(request); }
    public Task<WatchRecapSection> RequestRecapAsync(ApiIdentityContext owner, WatchRecapRequest request, CancellationToken ct)
    { Recaps.Add(request); return OnRecap(request); }
    public Task<WatchEarlierEpisodes> GetEarlierAsync(ApiIdentityContext owner, string contentId, int fileId, string? cursor, CancellationToken ct)
    { EarlierReads.Add(cursor); return OnEarlier(cursor); }
    public Task<WatchAnswer> AskAsync(ApiIdentityContext owner, WatchQuestion question, CancellationToken ct)
    { Questions.Add((question, ct)); return OnAsk(question, ct); }

    public static WatchCompanionCapability Capability(bool recaps = true, bool? ask = true, string state = "available", bool allowed = true)
        => new() { State = state, Allowed = allowed, JustSaid = true, Recaps = recaps, Ask = ask, TextProvider = "set", Revision = "r1" };
    public static WatchRecapSection Section(string state, string? reason = null) => new() { State = state, Reason = reason };
    public static WatchCompanionSections Sections(WatchRecapSection? previously = null, WatchRecapSection? lastSeason = null, WatchRecapSection? soFar = null,
        bool chipHidden = false) => new()
        {
            ChipHidden = chipHidden,
            Previously = previously ?? Section("empty", "nothing_earlier"),
            LastSeason = lastSeason ?? Section("empty", "not_a_premiere"),
            SoFar = soFar,
        };
    public static WatchDialogueLines Lines(params string[] text) => new()
    { State = "ready", Language = "en", Lines = [.. text.Select((line, index) => new WatchDialogueLine { Text = line, StartSeconds = 1200 + index, EndSeconds = 1201 + index })] };
    public static WatchRecapSection Previously(string text = "Mara found the letter.") => new()
    {
        State = "ready", Language = "en",
        Bullets = [Bullet(text, 5), Bullet("The council met.", 3), new() { Text = "A storm came." }],
    };
    public static WatchRecapBullet Bullet(string text, int episode) => new()
    { Text = text, Episode = new() { Id = $"episode:s02e0{episode}", Season = 2, Number = episode }, Line = new() { Text = "I hid it.", StartSeconds = 90 } };
    public static WatchRecapSection LastSeason(string state = "ready", bool opened = false) => new()
    { State = state, Range = new() { Season = 1, FirstEpisode = 8, LastEpisode = 10 }, Bullets = opened ? [Bullet("The ship left port.", 9)] : null };
    public static WatchRecapSection SoFar(string state, double? upTo = null, params string[] events) => new()
    {
        State = state, UpToSeconds = upTo, Exact = state == "ready",
        Events = events.Length == 0 ? null : [.. events.Select(text => new WatchSoFarEvent { Text = text, Line = new() { Text = "Cut the rope.", StartSeconds = 250 } })],
    };
    public static WatchRecapSection Translated(WatchRecapSection section, string state)
    { section.Language = "fr"; section.Translation = new() { State = state, Language = "en" }; return section; }
    public static ApiException Refused(int status, double? retryAfter = null) => new("refused", "Refused.", status, retryAfterSeconds: retryAfter);
}

/// <summary>The session with a clock the test moves and a player it plays. Everything runs on the test's own thread.</summary>
internal sealed class CompanionHarness : IWatchCompanionHost, IDisposable
{
    public const string Content = "episode:s02e06";
    public const int File = 48213;
    public const string Attempt = "attempt-1";
    public static readonly ApiIdentityContext Owner = new(1, 1, "https://example.test", "profile-1");

    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private long _pauses;
    public readonly DashboardManualTime Clock = new();
    public readonly FakeCompanionApi Api;
    public readonly WatchCompanionCapabilityCache Capabilities;
    public readonly WatchCompanionSession Session;
    public readonly List<(double Seconds, double? Line)> Seeks = [];
    public bool SeekAccepted = true;
    public int Reports;
    public Func<Task<AcceptedProgressReport>> OnReport;
    public int Changes;

    public CompanionHarness(FakeCompanionApi? api = null)
    {
        // Without the runner's context every continuation runs where its answer arrives, so a check that nothing happened is certain.
        SynchronizationContext.SetSynchronizationContext(null);
        RequireInlineContinuations();
        Api = api ?? new();
        Capabilities = new(Api, Clock);
        Session = new(Api, Capabilities, this, Clock);
        Session.Changed += () => Changes++;
        OnReport = () => Task.FromResult(Playing(Position));
    }

    // A check that nothing happened would pass by accident if continuations were still on their way.
    private static void RequireInlineContinuations()
    {
        var gate = new TaskCompletionSource();
        var ran = false;
        async Task Wait() { await gate.Task.ConfigureAwait(false); ran = true; }
        _ = Wait();
        gate.SetResult();
        if (!ran) throw new InvalidOperationException("Companion tests need continuations to run where their answer arrives.");
    }

    public double Position { get; private set; }
    public WatchCompanionView View => Session.View;
    public static AcceptedProgressReport Playing(double position, string session = "session-1") => new(session, position, false, 0);
    public static WatchCompanionPlay Play(int file = File, string? attempt = Attempt, string session = "session-1") => new(Owner, Content, file, session, attempt);

    /// <summary>Playing at <paramref name="position"/>, with the first report of play accepted unless told otherwise.</summary>
    public CompanionHarness Start(double position = 30, bool accepted = true, WatchCompanionPlay? play = null)
    {
        At(position);
        Session.SetPlay(play ?? Play());
        if (accepted) Session.NoteProgressAccepted(Playing(position));
        return this;
    }

    public void At(double position) { Position = position; Session.SetPosition(position); }
    public void Advance(double seconds) => Clock.Advance(TimeSpan.FromSeconds(seconds));

    /// <summary>The viewer pauses: the player numbers the pause, and a moment later the server accepts its report.</summary>
    public long Pause(double position, bool accepted = true)
    {
        At(position);
        Session.SetPaused(true, ++_pauses);
        if (accepted) AcceptPause(_pauses, position);
        return _pauses;
    }

    public void AcceptPause(long number, double position) => Session.NoteProgressAccepted(new("session-1", position, true, number));
    public void Resume() => Session.SetPaused(false, _pauses);
    public void HoldPause(double position) { Pause(position); Advance(2); }
    /// <summary>The viewer seeks, and the playhead is there at once.</summary>
    public void SeekTo(double position) { Session.NoteViewerSeek(position); At(position); }

    public Task<AcceptedProgressReport> ReportPositionAsync() { Reports++; return OnReport(); }

    public bool Seek(double seconds, double? line)
    {
        Seeks.Add((seconds, line));
        if (!SeekAccepted) return false;
        Session.NoteViewerSeek(seconds, replay: true);
        return true;
    }

    public void Dispose()
    {
        Session.Dispose();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }
}
