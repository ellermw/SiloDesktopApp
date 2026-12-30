using System.Globalization;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>
/// "Catch Me Up" for one title page and profile: the read the page holds, the recaps the dialog asks for and
/// follows while they are written, and the dialog's own switches. Call it from one thread; it raises
/// <see cref="Changed"/> on the caller's context. A page change or another profile disposes it.
/// </summary>
public sealed class TitleRecapSession : IDisposable
{
    public const string SoFarKind = "so_far", PreviouslyKind = "previously", LastSeasonKind = "last_season", EpisodeKind = "episode";
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly string[] Kinds = [SoFarKind, PreviouslyKind, LastSeasonKind];

    private readonly TitleRecapApi _api;
    private readonly ApiRequestContext _context;
    private readonly string _language;
    private readonly Func<string, CancellationToken, Task<TitleRecapPlayEpisode?>>? _resolveEpisode;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly HashSet<string> _asked = [], _refused = [], _translations = [];
    private readonly Dictionary<string, long> _accepted = [];
    private CancellationTokenSource? _dialog;
    private CancellationToken? _polling;
    private long _issued, _applied, _appliedOriginal, _appliedEarlier, _episodeRevision;
    private int? _fileId;
    private int _reading;
    private bool _lastSeasonWanted, _filePending, _disabled, _readFailed, _earlierFailed;
    private string? _episodeFor, _earlierKey;

    public TitleRecapSession(TitleRecapApi api, ApiRequestContext context, string contentId, bool isMovie, string language,
        Func<string, CancellationToken, Task<TitleRecapPlayEpisode?>>? resolveEpisode = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, int? fileId = null)
    {
        _api = api; _context = context; _language = language; _resolveEpisode = resolveEpisode;
        _delay = delay ?? Task.Delay;
        _token = _lifetime.Token;
        ContentId = contentId;
        IsMovie = isMovie;
        _fileId = fileId;
        // What the page showed last time is shown again while it is read anew.
        if (api.Recall(context, contentId, language) is { } memory && (fileId == null || memory.Read.Target?.FileId == SelectedFile))
        {
            Read = memory.Read;
            Episode = memory.Episode;
        }
    }

    public event Action? Changed;

    public string ContentId { get; }
    public string Language => _language;
    public bool IsMovie { get; }
    public TitleRecapRead? Read { get; private set; }
    /// <summary>The recaps as written, read once a "Show original" switch is on.</summary>
    public TitleRecapRead? Original { get; private set; }
    public bool OriginalFailed { get; private set; }
    public IReadOnlyList<TitleRecapEarlierItem> Earlier { get; private set; } = [];
    public TitleRecapPlayEpisode? Episode { get; private set; }
    public bool DialogOpen { get; private set; }
    public bool ShowOriginal { get; private set; }
    public bool LastSeasonOpen { get; private set; }
    public bool ShowLastSeasonOriginal { get; private set; }
    /// <summary>Whether <see cref="Read"/> was asked for with last season opened, so it holds its bullets.</summary>
    public bool LastSeasonLoaded { get; private set; }
    public bool LastSeasonFailed { get; private set; }
    /// <summary>The opened group's own read, keeping the translation until its original bullets arrive.</summary>
    public TitleRecapRead? LastSeasonRead => !LastSeasonLoaded ? null
        : ShowLastSeasonOriginal && Original?.LastSeason?.Bullets != null ? Original : Read;

    /// <summary>Whether there is a recap to offer: the More entry, and the line when the server suggests it.</summary>
    public bool Available => TitleRecapRules.HasAnyRecap(Read);

    /// <summary>Whether this recap will not be written: refused, or accepted and its writer then lost.</summary>
    public bool IsRefused(string kind)
        => _readFailed || Section(Read, kind)?.State == "not_started" && _refused.Contains(AskedFor(kind));

    public static TitleRecapSection? Section(TitleRecapRead? read, string kind) => kind switch
    {
        SoFarKind => read?.SoFar,
        PreviouslyKind => read?.Previously,
        _ => read?.LastSeason,
    };

    private void Notify()
    {
        if (!_token.IsCancellationRequested) Changed?.Invoke();
    }

    /// <summary>Reads the capability and, when the server offers recaps, where they stand.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var capability = await _api.GetCapabilityAsync(_context, _token);
            if (_token.IsCancellationRequested) return;
            _disabled = !TitleRecapRules.IsOn(capability);
            if (_disabled)
            {
                _applied = ++_issued; // No in-flight reply may restore a disabled companion.
                _filePending = false;
                Forget();
                return;
            }
            await ReadAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Notify(); }
    }

    /// <summary>The page chose a version: the recaps are those of the file it will play.</summary>
    public Task SelectFileAsync(int fileId)
    {
        if (_fileId == fileId && (Read != null || _reading > 0)) return Task.CompletedTask;
        _fileId = fileId;
        _filePending = _reading > 0;
        if (Read?.Target?.FileId == SelectedFile) return Task.CompletedTask;
        if (Read != null) Forget();
        if (_filePending) return Task.CompletedTask;
        return TitleRecapRules.IsOn(_api.PeekCapability(_context)) ? ReadAsync() : Task.CompletedTask;
    }

    /// <summary>Watch state or the catalog moved: what Play would start may have moved with it.</summary>
    public Task RefreshAsync()
    {
        _earlierKey = null;
        _episodeFor = null;
        ++_episodeRevision;
        return LoadAsync();
    }

    private void Forget()
    {
        Read = null;
        Original = null;
        OriginalFailed = false;
        Episode = null;
        _episodeFor = _earlierKey = null;
        Earlier = [];
        _api.Remember(_context, ContentId, null, _language);
        Notify();
    }

    // An answer asked for before the page chose a version still counts when it is about that version.
    private bool IsStale(long sequence, long applied, int? fileId, TitleRecapRead? read = null)
        => _token.IsCancellationRequested || sequence < applied
           || _fileId is { } chosen && fileId != chosen && read?.Target?.FileId != chosen.ToString(CultureInfo.InvariantCulture);

    /// <summary>One read. False when the server refused it for good, so nothing waits for it any longer.</summary>
    private async Task<bool> ReadAsync()
    {
        if (_disabled || _token.IsCancellationRequested) return false;
        _filePending = false;
        var result = await ReadOnceAsync();
        // A version selected during a read needs its own answer even when the old request failed.
        return _reading == 0 && _filePending ? await ReadAsync() : result;
    }

    private async Task<bool> ReadOnceAsync()
    {
        var sequence = ++_issued;
        var fileId = _fileId;
        var open = _lastSeasonWanted;
        TitleRecapRead read;
        _reading++;
        try { read = await _api.ReadAsync(_context, ContentId, fileId, open, original: false, _language, _token); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            if (IsStale(sequence, _applied, fileId)) return true;
            var transient = TvProblems.IsTransient(error);
            Log("read", error);
            if (open && !LastSeasonLoaded) LastSeasonFailed = true;
            if (!transient)
            {
                _readFailed = true;
                ConfirmSections(sequence, failed: true);
            }
            Notify();
            return transient;
        }
        finally { _reading--; }
        if (IsStale(sequence, _applied, fileId, read)) return true;
        _applied = sequence;
        _filePending = _readFailed = false;
        if (_fileId != null && read.Target?.FileId != SelectedFile) { Forget(); return false; }
        // Keep an unchanged original on screen through polls, but never publish it beside a new boundary or text.
        if (Original != null && !SameRecap(Read, read)) Original = null;
        if (Read?.Target?.ContentId != read.Target?.ContentId || Read?.Target?.FileId != read.Target?.FileId || read.Previously?.State != "ready")
        {
            Earlier = [];
            _earlierKey = null;
            _earlierFailed = false;
        }
        if (Read?.Target?.ContentId != read.Target?.ContentId)
        {
            Episode = null;
            _episodeFor = null;
        }
        Read = read;
        ConfirmSections(sequence, failed: false);
        LastSeasonLoaded = open;
        LastSeasonFailed = false;
        _api.Remember(_context, ContentId, new(read, Episode), _language);
        Notify();
        _ = FollowDialog();
        var episode = ResolveEpisodeAsync();
        if (ReferenceEquals(Read, read) && Original == null && (ShowOriginal || ShowLastSeasonOriginal)) await ReadOriginalAsync();
        await episode;
        return true;
    }

    private static bool SameRecap(TitleRecapRead? previous, TitleRecapRead current)
        => previous?.Target?.ContentId == current.Target?.ContentId && previous?.Target?.FileId == current.Target?.FileId
           && previous?.Target?.ResumeSeconds == current.Target?.ResumeSeconds
           && Kinds.All(kind => JsonSerializer.Serialize(Section(previous, kind)) == JsonSerializer.Serialize(Section(current, kind)));

    private async Task ResolveEpisodeAsync()
    {
        if (IsMovie || _resolveEpisode == null || Read?.Target?.ContentId is not { Length: > 0 } target
            || _episodeFor == target || !Available) return;
        _episodeFor = target;
        var revision = ++_episodeRevision;
        TitleRecapPlayEpisode? episode;
        try { episode = await _resolveEpisode(target, _token); }
        catch (Exception) { episode = null; }
        if (_token.IsCancellationRequested || revision != _episodeRevision || _episodeFor != target || Read?.Target?.ContentId != target) return;
        if (episode == null) { _episodeFor = null; return; }
        Episode = episode;
        _api.Remember(_context, ContentId, new(Read, Episode), _language);
        Notify();
    }

    /// <summary>
    /// The viewer opened the dialog: each recap nothing is stored for, and none is being written, is asked for
    /// once, in the order the dialog shows them.
    /// </summary>
    public Task OpenAsync()
    {
        if (DialogOpen) return Task.CompletedTask;
        _dialog = CancellationTokenSource.CreateLinkedTokenSource(_token);
        DialogOpen = true;
        _asked.Clear();
        _readFailed = false;
        Notify();
        return FollowDialog();
    }

    public void Close()
    {
        DialogOpen = false;
        _dialog?.Cancel();
        _dialog?.Dispose();
        _dialog = null;
    }

    // What was accepted for one episode says nothing about the next. A recap that moves to another language,
    // because the server could not read the subtitles it meant to use, is another recap: it is asked for in its turn,
    // and what was refused or accepted for the first says nothing about it.
    private string AskedFor(string kind)
    {
        var target = Read?.Target;
        var point = kind == SoFarKind ? target?.ResumeSeconds.ToString(CultureInfo.InvariantCulture) : null;
        var language = kind == EpisodeKind ? null : Section(Read, kind)?.Language;
        return $"{target?.ContentId}:{target?.FileId}:{kind}:{point}:{language}";
    }
    private string TranslationKey(string kind) => $"{AskedFor(kind)}:{_language}";
    private string EpisodeKey(TitleRecapEarlierItem item) => $"{AskedFor(EpisodeKind)}:{item.Episode?.Id}:{_language}";

    private string? SelectedFile => _fileId?.ToString(CultureInfo.InvariantCulture);

    // Only a read issued after acceptance can confirm that a writer has started (or disappeared).
    private void Confirm(string key, long sequence, string? state, bool failed = false)
    {
        if (!_accepted.TryGetValue(key, out var at) || sequence <= at) return;
        if (!failed && state == "preparing") return;
        _accepted.Remove(key);
        if (failed || state == "not_started") _refused.Add(key);
        else _translations.Remove(key);
    }

    private void ConfirmSections(long sequence, bool failed)
    {
        foreach (var kind in Kinds)
        {
            var section = Section(Read, kind);
            Confirm(AskedFor(kind), sequence, section?.State, failed);
            Confirm(TranslationKey(kind), sequence, section?.Translation?.State, failed);
        }
    }

    private async Task RequestAsync(string kind, string key, CancellationToken open)
    {
        if (_refused.Remove(key)) Notify();
        try
        {
            await _api.RequestAsync(_context, ContentId, kind, SelectedFile, null, _language, open);
            if (open.IsCancellationRequested || key != AskedFor(kind) && key != TranslationKey(kind))
            {
                // A discarded answer cannot confirm this reservation if the language comes back.
                if (!open.IsCancellationRequested) _asked.Remove(key);
                _translations.Remove(key);
                return;
            }
            _accepted[key] = _issued;
            await ReadAsync();
            Poll();
        }
        catch (Exception error)
        {
            if (open.IsCancellationRequested) { _translations.Remove(key); return; }
            // A transient translation failure blocks polls only until OpenAsync clears _asked.
            if (TvProblems.IsTransient(error) && _translations.Remove(key)) _asked.Add(key);
            _refused.Add(key);
            Notify();
        }
    }

    private Task FollowDialog()
    {
        if (_dialog is not { } dialog || Read == null) return Task.CompletedTask;
        var open = dialog.Token;
        // Reserve all missing sections before sending: a synchronous first reply must not skip or duplicate the rest.
        var missing = Kinds.Where(kind => Section(Read, kind)?.State == "not_started")
            .Select(kind => (Kind: kind, Key: AskedFor(kind)))
            .Where(job => _asked.Add(job.Key) && !_accepted.ContainsKey(job.Key)).ToArray();
        List<Task> requests = [];
        foreach (var job in missing)
        {
            if (open.IsCancellationRequested) break;
            if (job.Key == AskedFor(job.Kind)) requests.Add(RequestAsync(job.Kind, job.Key, open));
            else _asked.Remove(job.Key);
        }
        TranslateSection(PreviouslyKind);
        TranslateSection(SoFarKind);
        // Only an opened group is translated, so a group nobody opens costs nothing.
        if (LastSeasonOpen && LastSeasonLoaded) TranslateSection(LastSeasonKind);
        _ = ReadEarlierAsync(again: false);
        Poll();
        return Task.WhenAll(requests);
    }

    // A ready recap in another language than the interface's is translated once; a refusal is final.
    private void TranslateSection(string kind)
    {
        if (_dialog == null || Read?.Target == null || Section(Read, kind) is not { State: "ready", Translation.State: "not_started" }) return;
        var key = TranslationKey(kind);
        if (_asked.Contains(key) || !_translations.Add(key)) return;
        _ = RequestAsync(kind, key, _dialog.Token);
        Notify();
    }

    public string? TranslationState(TitleRecapSection? section)
    {
        var state = section?.Translation?.State;
        if (state is not ("not_started" or "preparing")) return state;
        var kind = ReferenceEquals(section, Read?.SoFar) ? SoFarKind : ReferenceEquals(section, Read?.Previously) ? PreviouslyKind : LastSeasonKind;
        var key = TranslationKey(kind);
        if (_readFailed || state == "not_started" && _refused.Contains(key)) return "failed";
        return _translations.Contains(key) ? "preparing" : state;
    }

    public string? EpisodeTranslationState(TitleRecapEarlierItem? item)
    {
        if (item?.Translation is not { State: "not_started" or "preparing" } translation) return item?.Translation?.State;
        var key = EpisodeKey(item);
        if (_earlierFailed || _refused.Contains(key)) return "failed";
        return translation.State == "preparing" || _translations.Contains(key) ? "preparing" : null;
    }

    /// <summary>The viewer opened an episode of the timeline: its events are translated once.</summary>
    public async Task OpenEpisodeAsync(TitleRecapEarlierItem item)
    {
        if (_dialog == null || item.Translation?.State != "not_started" || item.Episode is not { } episode || Read?.Target is not { } target) return;
        var key = EpisodeKey(item);
        if (!_translations.Add(key)) return;
        var open = _dialog.Token;
        _refused.Remove(key);
        Notify();
        try
        {
            await _api.RequestAsync(_context, ContentId, EpisodeKind, target.FileId, episode.Id, _language, open);
            if (open.IsCancellationRequested || key != EpisodeKey(item))
            {
                _translations.Remove(key);
                return;
            }
            _accepted[key] = _issued;
            await ReadEarlierAsync(again: true);
            Poll();
        }
        catch (Exception error)
        {
            if (open.IsCancellationRequested || TvProblems.IsTransient(error)) _translations.Remove(key);
            if (open.IsCancellationRequested) return;
            _refused.Add(key);
            Notify();
        }
    }

    private async Task ReadEarlierAsync(bool again)
    {
        if (!DialogOpen || IsMovie || Read?.Target is not { } target || Read.Previously?.State != "ready") return;
        var key = $"{target.ContentId}:{target.FileId}:{ShowOriginal}";
        if (!again && key == _earlierKey) return;
        _earlierKey = key;
        var sequence = ++_issued;
        try
        {
            var list = await _api.ReadRecappedAsync(_context, ContentId, target.FileId, ShowOriginal, _language, _token);
            if (_token.IsCancellationRequested || sequence < _appliedEarlier || key != _earlierKey) return;
            _appliedEarlier = sequence;
            _earlierFailed = false;
            Earlier = list.Items ?? [];
            foreach (var item in Earlier) Confirm(EpisodeKey(item), sequence, item.Translation?.State);
            Notify();
            Poll();
        }
        catch (Exception error)
        {
            if (_token.IsCancellationRequested || sequence < _appliedEarlier || key != _earlierKey) return;
            if (TvProblems.IsTransient(error)) { _earlierKey = null; return; }
            _appliedEarlier = sequence;
            _earlierFailed = true;
            foreach (var item in Earlier) Confirm(EpisodeKey(item), sequence, item.Translation?.State, failed: true);
            Notify();
        }
    }

    private bool SectionsPreparing => !_readFailed && Kinds.Any(kind => TitleRecapRules.IsPreparing(Section(Read, kind))
        || _accepted.ContainsKey(AskedFor(kind)) || _accepted.ContainsKey(TranslationKey(kind)));
    private bool EpisodesPreparing => !_earlierFailed && Read?.Previously?.State == "ready" && Earlier.Any(item =>
        item.Translation?.State == "preparing" || _accepted.ContainsKey(EpisodeKey(item)));

    private void Poll()
    {
        if (_dialog is not { } dialog || _polling == dialog.Token || !(SectionsPreparing || EpisodesPreparing)) return;
        _ = PollAsync(dialog.Token);
    }

    private async Task PollAsync(CancellationToken open)
    {
        _polling = open;
        try
        {
            while (!open.IsCancellationRequested && (SectionsPreparing || EpisodesPreparing))
            {
                await _delay(PollInterval, open);
                if (open.IsCancellationRequested) break;
                if (EpisodesPreparing) await ReadEarlierAsync(again: true);
                if (SectionsPreparing && !await ReadAsync()) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log("poll", error); }
        finally { if (_polling == open) _polling = null; }
    }

    /// <summary>"Show original" or "Show translation" for everything but last season, which has its own.</summary>
    public Task SetOriginalAsync(bool original)
    {
        ShowOriginal = original;
        Notify();
        var earlier = ReadEarlierAsync(again: false);
        return original ? Task.WhenAll(earlier, ReadOriginalAsync()) : earlier;
    }

    public Task SetLastSeasonOriginalAsync(bool original)
    {
        ShowLastSeasonOriginal = original;
        Notify();
        return original ? ReadOriginalAsync() : Task.CompletedTask;
    }

    /// <summary>Opening the group reads its bullets; a closed group reads nothing of last season.</summary>
    public async Task SetLastSeasonOpenAsync(bool open)
    {
        LastSeasonOpen = open;
        Notify();
        if (!open) return;
        if (!_lastSeasonWanted || !LastSeasonLoaded)
        {
            _lastSeasonWanted = true;
            await ReadAsync();
        }
        else _ = FollowDialog();
    }

    private async Task ReadOriginalAsync()
    {
        if (Read is not { Target: { } target } source) return;
        var sequence = ++_issued;
        var fileId = _fileId;
        OriginalFailed = false;
        try
        {
            var read = await _api.ReadAsync(_context, ContentId, fileId, _lastSeasonWanted, original: true, _language, _token);
            if (!ReferenceEquals(Read, source) || IsStale(sequence, _appliedOriginal, fileId, read)) return;
            _appliedOriginal = sequence;
            // The last track can disappear between the translation and its original. There is then no
            // point to compare, but the target boundary and every other substantive section must match.
            var lost = TitleRecapRules.HasRecap(source.SoFar)
                && read.SoFar is { State: "empty", Reason: TitleRecapRules.NoSubtitlesReason, Events: not { Count: > 0 } };
            var matches = read.Target is { } original && original.ContentId == target.ContentId && original.FileId == target.FileId
                && original.ResumeSeconds == target.ResumeSeconds && Kinds.All(kind =>
                {
                    var expected = Section(source, kind);
                    var actual = Section(read, kind);
                    if (lost && kind == SoFarKind) return true;
                    if (lost && (expected == null && actual?.State == "empty" || actual == null && expected?.State == "empty")) return true;
                    return expected?.State == actual?.State && expected?.UpToSeconds == actual?.UpToSeconds
                        && expected?.Range?.Season == actual?.Range?.Season && expected?.Range?.FirstEpisode == actual?.Range?.FirstEpisode
                        && expected?.Range?.LastEpisode == actual?.Range?.LastEpisode;
                });
            Original = matches ? read : null;
            OriginalFailed = !matches;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { return; }
        catch (Exception)
        {
            if (!ReferenceEquals(Read, source) || IsStale(sequence, _appliedOriginal, fileId)) return;
            _appliedOriginal = sequence;
            OriginalFailed = true;
        }
        Notify();
    }

    // A recap that stops updating leaves its reason behind; no content, address or credential is written.
    private static void Log(string step, Exception error)
        => LocalLog.AppendLine("media_detail_errors.txt", $"action=TitleRecap | step={step} | error={error.GetType().Name} | status={(error as ApiException)?.StatusCode} | hresult=0x{error.HResult:X8}");

    public void Dispose()
    {
        if (_token.IsCancellationRequested) return;
        Close();
        _lifetime.Cancel();
        _lifetime.Dispose();
        Changed = null;
    }
}
