using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Tv;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What stands under the preview's heading.</summary>
public enum AdminTvPreviewState
{
    /// <summary>The rule names nothing to play.</summary>
    Empty,
    /// <summary>The first answer is on its way.</summary>
    Loading,
    /// <summary>The server had no room; it is asked again by itself.</summary>
    Busy,
    /// <summary>The server had no room three times more. Only the administrator asks again.</summary>
    StillBusy,
    Failed,
    /// <summary>No file matches.</summary>
    Nothing,
    /// <summary>The figures and the next 24 hours.</summary>
    Shown,
}

/// <summary>
/// The live preview over the rules (WebUI <c>ChannelPreviewPane</c>, <c>usePreviewQuery</c>): how many titles and files the draft matches, how soon it
/// repeats, and the next 24 hours as a guide row. Nothing is stored. While the administrator edits, a cheap count answers first and the schedule
/// follows once they stop; what was shown stays until then, so that nothing under it moves. One request of each kind is on its way at most.
/// <para>It belongs to one page and one thread: call it from the page's, and its answers come back there.</para>
/// </summary>
public sealed class AdminTvSchedulePreviewer : IDisposable
{
    /// <summary>How often a busy server is asked again before a button is offered.</summary>
    public const int Retries = 3;
    /// <summary>The most files a channel schedules from.</summary>
    public const int FileLimit = 50_000;
    /// <summary>The wait before asking again when the busy server did not say how long.</summary>
    public static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan PreviewRest = TimeSpan.FromMilliseconds(700), CountRest = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private const int AirtimeShown = 4, KeptAnswers = 12;
    private const double Day = 86_400;

    private readonly Func<JsonObject, CancellationToken, Task<AdminTvSchedulePreview>> _ask;
    private readonly TimeProvider _time;
    private readonly Question _full;
    private readonly Question _count;
    private AdminTvSchedulePreview? _last;
    private AdminTvPreviewLane? _lane;
    private AdminTvSchedulePreview? _laneOf;
    private LiveTimeText _times;
    private bool _disposed;
    private bool _waitingForLibraries;

    /// <param name="times">The viewer's zone and way of writing times, for the guide row.</param>
    public AdminTvSchedulePreviewer(Func<JsonObject, CancellationToken, Task<AdminTvSchedulePreview>> ask, LiveTimeText times, TimeProvider? time = null)
    {
        (_ask, _times, _time) = (ask, times, time ?? TimeProvider.System);
        _full = new(this, PreviewRest);
        _count = new(this, CountRest);
    }

    /// <summary>Something shown changed. Raised on the page's thread, and also when the request changed.</summary>
    public event Action? Changed;

    public LiveTimeText Times
    {
        get => _times;
        set
        {
            if (ReferenceEquals(_times, value)) return;
            (_times, _lane) = (value, null);
            Raise();
        }
    }

    /// <summary>Shows the rule: at once what is known of it, and the rest once it rested. Null for one that names nothing to play.</summary>
    /// <param name="saved">The channel was just saved, which changes what it goes on from: every answer so far is of before. What is shown stays
    /// until the new one is in.</param>
    /// <param name="first">The page opens with it: nobody is typing, so nothing is waited for.</param>
    public void Show(JsonObject? preview, JsonObject? count, bool saved = false, bool first = false)
    {
        if (_disposed) return;
        var wasWaiting = _waitingForLibraries;
        _waitingForLibraries = false;
        if (saved) _full.Forget();
        var changed = _full.Set(preview?.ToJsonString(), first);
        if (saved && !changed) _full.Again();
        // A schedule that is known has the count in it.
        changed |= _count.Set(_full.Answer != null ? null : count?.ToJsonString(), first);
        if (_full.IsEmpty) _last = null;
        else if (_full.Answer != null) _last = _full.Answer;
        if (changed || wasWaiting) Raise();
    }

    internal void WaitForLibraries()
    {
        if (_disposed || _waitingForLibraries) return;
        _waitingForLibraries = true;
        Raise();
    }

    /// <summary>Asks again after the server stayed busy or refused.</summary>
    public void TryAgain()
    {
        if (_disposed || !_full.IsSpent) return;
        _full.Again();
        Raise();
    }

    // --- What to draw -------------------------------------------------------------------------------------------------

    /// <summary>The newest answer, which can be of the rule as it was a moment ago.</summary>
    public AdminTvSchedulePreview? Data => _full.IsEmpty ? null : _full.Answer ?? _last;

    public AdminTvPreviewState State =>
        _full.IsEmpty && _waitingForLibraries ? AdminTvPreviewState.Loading
        : _full.IsEmpty ? AdminTvPreviewState.Empty
        : IsBusy(_full.Failure) ? _full.IsSpent ? AdminTvPreviewState.StillBusy : AdminTvPreviewState.Busy
        : _full.IsSpent ? AdminTvPreviewState.Failed
        : Data is not { } data ? AdminTvPreviewState.Loading
        : data.CandidateCount == 0 ? AdminTvPreviewState.Nothing : AdminTvPreviewState.Shown;

    /// <summary>An answer to the rule as it is now is on its way or will be asked for: what is shown is of before, and is drawn faded.</summary>
    public bool IsWorking => _waitingForLibraries || !_full.IsEmpty && _full.Answer == null && !_full.IsSpent;

    /// <summary>Something is wrong, or still to be done: it is said also where the preview is folded to one line.</summary>
    public bool MustSay => State is not (AdminTvPreviewState.Shown or AdminTvPreviewState.Loading) || Data is { Truncated: true } or { Capped: true };

    /// <summary>The figures of the schedule, for one line.</summary>
    public IReadOnlyList<string> Facts
    {
        get
        {
            if (State != AdminTvPreviewState.Shown || Data is not { } data) return [];
            var facts = new List<string> { Text.Counted("builder.preview.titleCount", data.TitleCount) };
            if (data.CandidateCount != data.TitleCount) facts.Add(Text.Counted("builder.preview.itemCount", data.CandidateCount));
            facts.Add(data.FirstRepeatSeconds is { } repeat
                ? Text.T("builder.preview.firstRepeat", ("title", data.FirstRepeatTitle ?? ""), ("length", Span(repeat)))
                : Text.T("builder.preview.noRepeat"));
            facts.Add(Text.T("builder.preview.length", ("length", Span(data.RuntimeSeconds))));
            return facts;
        }
    }

    /// <summary>What the line beside the heading says of the request: that it runs, or how many titles match. Empty without a rule.</summary>
    public string Status => _waitingForLibraries ? Text.T("rule.preview.loading") : _full.IsEmpty ? ""
        : IsWorking && State == AdminTvPreviewState.Shown ? Text.T("builder.preview.updating")
        : (_full.Answer ?? _count.Answer)?.TitleCount is { } titles ? Text.Counted("builder.preview.titles", titles)
        : IsWorking ? Text.T("rule.preview.loading") : "";

    /// <summary>The status is only read out: what it says is in the figures, or under the heading, already.</summary>
    public bool StatusIsSpokenOnly => !IsWorking && (State == AdminTvPreviewState.Shown || Data?.CandidateCount == 0);

    /// <summary>What stands in place of the row: that the server is busy, or why there is no preview.</summary>
    public string? Problem => State switch
    {
        AdminTvPreviewState.Busy => Text.T("rule.preview.busy", ("seconds", Text.Plain((int)Math.Ceiling(WaitAfter(_full.Failure).TotalSeconds)))),
        AdminTvPreviewState.StillBusy => Text.T("rule.preview.stillBusy"),
        AdminTvPreviewState.Failed => ErrorText(_full.Failure),
        _ => null,
    };

    /// <summary>Nothing matches: what to do about it.</summary>
    public string? NothingHint => State != AdminTvPreviewState.Nothing ? null
        : Text.T(Data!.TitleCount > 0 ? "builder.preview.nothingNoFiles" : "builder.preview.nothingFix");

    /// <summary>More files match than a channel schedules from: a heading, then what it means, each a line.</summary>
    public IReadOnlyList<string> OverLimit
    {
        get
        {
            if (State != AdminTvPreviewState.Shown || Data is not { Truncated: true } data) return [];
            var lines = new List<string> { Text.T("builder.preview.overLimitTitle", ("limit", AdminText.FormatNumber(FileLimit))) };
            if (data.TotalTitleCount is { } total) lines.Add(Text.Counted("builder.preview.overLimitTitles", total));
            lines.Add(Text.T("builder.preview.overLimitNote"));
            return lines;
        }
    }

    public string? CappedNote => State == AdminTvPreviewState.Shown && Data is { Capped: true } ? Text.T("warning.scheduleCapped") : null;

    /// <summary>Who takes the most airtime, said while no program is picked. Empty for movies alone, which take all of it.</summary>
    public string Airtime => Data is { } data && data.Airtime.Any(part => !string.IsNullOrEmpty(part.Title))
        ? Text.T("builder.preview.airtime", ("list", AppStrings.JoinList([.. data.Airtime.Take(AirtimeShown).Select(part => Text.T("builder.preview.share",
            ("title", string.IsNullOrEmpty(part.Title) ? Text.T("builder.preview.movies") : part.Title), ("share", part.Share.ToString("P0", AppStrings.FormatCulture))))])))
        : "";

    /// <summary>The next 24 hours of what is shown, or null where there is no row. The same answer keeps the same row.</summary>
    public AdminTvPreviewLane? Lane
    {
        get
        {
            if (State != AdminTvPreviewState.Shown || Data is not { Slots.Count: > 0 } data) return null;
            if (_lane == null || !ReferenceEquals(_laneOf, data)) (_lane, _laneOf) = (new AdminTvPreviewLane(data, _times), data);
            return _lane;
        }
    }

    /// <summary>"23h 24m", or "1806.4 days" past two days.</summary>
    public static string Span(double seconds) => seconds < 2 * Day
        ? LiveProgramText.Runtime(Math.Max(1, (int)Math.Round(seconds / 60, MidpointRounding.AwayFromZero)))
        : Text.T("builder.preview.days", ("days", Math.Round(seconds / Day, 1, MidpointRounding.AwayFromZero).ToString("0.#", AppStrings.FormatCulture)));

    /// <summary>The server's own sentence for an answer that explains itself, else that there is no preview.</summary>
    private static string ErrorText(Exception? error) => error is ApiException { ProblemType: not null } api && ApiProblemText.Display(api) is { Length: > 0 } text
        ? text : Text.T("rule.preview.failed");

    private static bool IsBusy(Exception? error) => error is ApiException { StatusCode: 503 };

    // Validate before caching or publishing a row. The ruler steps just outside the interval to find local hours and midnights.
    private static bool ValidSchedule(AdminTvSchedulePreview answer)
    {
        if (answer.CountOnly || answer.CandidateCount < 0 || answer.Airtime.Any(part => part == null)) return false;
        if (answer.CandidateCount == 0) return answer.Slots.Count == 0;
        var (from, to) = (answer.From, answer.To);
        if (from < DateTimeOffset.MinValue.AddDays(1) || to > DateTimeOffset.MaxValue.AddDays(-1)
            || to <= from || to - from > TimeSpan.FromHours(24) || answer.Slots.Count is 0 or > 1_500) return false;

        var previousEnd = DateTimeOffset.MinValue;
        foreach (var slot in answer.Slots)
        {
            // The first and last programs can extend past the ends of the visible day.
            if (slot == null || slot.StartAt == default || slot.StartAt < previousEnd || slot.EndAt <= slot.StartAt
                || slot.EndAt <= from || slot.StartAt >= to) return false;
            previousEnd = slot.EndAt;
        }
        return true;
    }

    private static TimeSpan WaitAfter(Exception? error) => error is ApiException { RetryAfterSeconds: { } seconds } && double.IsFinite(seconds) && seconds > RetryWait.TotalSeconds
        ? TimeSpan.FromSeconds(Math.Min(seconds, 3600)) : RetryWait;

    private void Raise()
    {
        if (!_disposed) Changed?.Invoke();
    }

    private void Answered(Question question)
    {
        if (ReferenceEquals(question, _full) && question.Answer != null)
        {
            _last = question.Answer;
            _count.Set(null, false);
        }
        Raise();
    }

    public void Dispose()
    {
        _disposed = true;
        _full.Stop();
        _count.Stop();
    }

    /// <summary>One request that follows the rule: it is asked once the rule rested, and again while the server is busy.</summary>
    private sealed class Question(AdminTvSchedulePreviewer owner, TimeSpan rest)
    {
        private readonly Dictionary<string, (AdminTvSchedulePreview Answer, DateTimeOffset At)> _kept = new(StringComparer.Ordinal);
        private string? _body;
        private CancellationTokenSource? _run;

        public bool IsEmpty => _body == null;
        /// <summary>The answer to the rule as it is now.</summary>
        public AdminTvSchedulePreview? Answer { get; private set; }
        public Exception? Failure { get; private set; }
        /// <summary>It failed, and nothing is on its way any more.</summary>
        public bool IsSpent { get; private set; }

        public bool Set(string? body, bool first)
        {
            if (body == _body) return false;
            Stop();
            (_body, Answer, Failure, IsSpent) = (body, null, null, false);
            if (body == null) return true;
            if (_kept.TryGetValue(body, out var kept) && owner._time.GetUtcNow() - kept.At < Fresh) Answer = kept.Answer;
            else _ = RunAsync(body, first ? TimeSpan.Zero : rest);
            return true;
        }

        public void Again()
        {
            if (_body is not { } body) return;
            Stop();
            (Failure, IsSpent) = (null, false);
            _ = RunAsync(body, TimeSpan.Zero);
        }

        public void Forget() => _kept.Clear();

        public void Stop()
        {
            _run?.Cancel();
            _run = null;
        }

        private async Task RunAsync(string body, TimeSpan wait)
        {
            using var run = new CancellationTokenSource();
            _run = run;
            try
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, owner._time, run.Token);
                for (var repeats = 0; ; repeats++)
                {
                    try
                    {
                        var answer = await owner._ask((JsonObject)JsonNode.Parse(body)!, run.Token);
                        if (run.IsCancellationRequested) return;
                        if (ReferenceEquals(this, owner._full) && !ValidSchedule(answer)) throw new InvalidDataException("Invalid schedule preview.");
                        Keep(body, answer);
                        (Answer, Failure) = (answer, null);
                        break;
                    }
                    // A deadline is a failure; the administrator's own next edit and the end of the session are not.
                    catch (Exception error) when (error is not MonitorAuthorityRetiredException && !run.IsCancellationRequested)
                    {
                        Failure = error;
                        if (!IsBusy(error) || repeats >= Retries)
                        {
                            IsSpent = true;
                            break;
                        }
                        owner.Raise();
                        await Task.Delay(WaitAfter(error), owner._time, run.Token);
                    }
                }
            }
            catch (OperationCanceledException) { return; }
            finally { if (ReferenceEquals(_run, run)) _run = null; }
            owner.Answered(this);
        }

        private void Keep(string body, AdminTvSchedulePreview answer)
        {
            var now = owner._time.GetUtcNow();
            if (_kept.Count >= KeptAnswers)
                foreach (var old in _kept.OrderBy(pair => pair.Value.At).Take(_kept.Count - KeptAnswers + 1).Select(pair => pair.Key).ToArray()) _kept.Remove(old);
            _kept[body] = (answer, now);
        }
    }
}
