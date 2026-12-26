using System.Globalization;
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
    private readonly HashSet<string> _sending = [], _refused = [], _translations = [];
    private readonly Dictionary<string, long> _accepted = [];
    private CancellationTokenSource? _dialog;
    private CancellationToken? _polling;
    private long _issued, _applied, _appliedOriginal, _appliedEarlier;
    private int? _fileId;
    private int _reading;
    private bool _lastSeasonWanted;
    private string? _episodeFor, _earlierKey;

    public TitleRecapSession(TitleRecapApi api, ApiRequestContext context, string contentId, bool isMovie, string language,
        Func<string, CancellationToken, Task<TitleRecapPlayEpisode?>>? resolveEpisode = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _api = api; _context = context; _language = language; _resolveEpisode = resolveEpisode;
        _delay = delay ?? Task.Delay;
        _token = _lifetime.Token;
        ContentId = contentId;
        IsMovie = isMovie;
        // What the page showed last time is shown again while it is read anew.
        if (api.Recall(context, contentId) is { } memory)
        {
            Read = memory.Read;
            Episode = memory.Episode;
            _episodeFor = memory.Episode == null ? null : memory.Read.Target?.ContentId;
        }
    }

    public event Action? Changed;

    public string ContentId { get; }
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

    /// <summary>Whether there is a recap to offer: the More entry, and the line when the server suggests it.</summary>
    public bool Available => TitleRecapRules.HasAnyRecap(Read);

    /// <summary>Whether this recap will not be written: refused, or accepted and its writer then lost.</summary>
    public bool IsRefused(string kind)
        => _refused.Contains(kind)
           || Section(Read, kind)?.State == "not_started" && _accepted.TryGetValue(AskedFor(kind), out var at) && _applied > at;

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
            if (!TitleRecapRules.IsOn(await _api.GetCapabilityAsync(_context, _token)))
            {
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
        if (_fileId == fileId) return Task.CompletedTask;
        _fileId = fileId;
        // An answer that already covers this file needs no second read, and a read on its way is checked when it lands.
        if (Read?.Target?.FileId == fileId.ToString(CultureInfo.InvariantCulture) || _reading > 0) return Task.CompletedTask;
        return TitleRecapRules.IsOn(_api.PeekCapability(_context)) ? ReadAsync() : Task.CompletedTask;
    }

    /// <summary>Watch state or the catalog moved: what Play would start may have moved with it.</summary>
    public Task RefreshAsync()
    {
        _earlierKey = null;
        return LoadAsync();
    }

    private void Forget()
    {
        Read = null;
        _api.Remember(_context, ContentId, null);
        Notify();
    }

    // An answer asked for before the page chose a version still counts when it is about that version.
    private bool IsStale(long sequence, long applied, int? fileId, TitleRecapRead? read = null)
        => _token.IsCancellationRequested || sequence < applied
           || _fileId is { } chosen && fileId != chosen && read?.Target?.FileId != chosen.ToString(CultureInfo.InvariantCulture);

    /// <summary>One read. False when the server refused it for good, so nothing waits for it any longer.</summary>
    private async Task<bool> ReadAsync()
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
            // An answer about another file says nothing about the one the page plays now.
            if (!transient && fileId is { } asked && Read?.Target is { } held && held.FileId != asked.ToString(CultureInfo.InvariantCulture))
                Forget();
            else Notify();
            return transient;
        }
        finally { _reading--; }
        // Asked before the page chose its version and about another one: ask again, for the chosen file.
        if (!_token.IsCancellationRequested && sequence >= _applied && IsStale(sequence, _applied, fileId, read)) return await ReadAsync();
        if (IsStale(sequence, _applied, fileId, read)) return true;
        _applied = sequence;
        if (Read?.Target?.ContentId != read.Target?.ContentId || Read?.Target?.FileId != read.Target?.FileId)
        {
            Original = null;
            Earlier = [];
            _earlierKey = null;
        }
        if (_episodeFor != read.Target?.ContentId) Episode = null;
        Read = read;
        LastSeasonLoaded = open;
        LastSeasonFailed = false;
        _api.Remember(_context, ContentId, new(read, Episode));
        Notify();
        FollowDialog();
        await ResolveEpisodeAsync();
        return true;
    }

    private async Task ResolveEpisodeAsync()
    {
        if (IsMovie || _resolveEpisode == null || Read?.Target?.ContentId is not { Length: > 0 } target
            || _episodeFor == target || !Available) return;
        _episodeFor = target;
        TitleRecapPlayEpisode? episode;
        try { episode = await _resolveEpisode(target, _token); }
        catch (Exception) { episode = null; }
        if (_episodeFor != target || Read?.Target?.ContentId != target) return;
        if (episode == null) { _episodeFor = null; return; }
        Episode = episode;
        _api.Remember(_context, ContentId, new(Read, Episode));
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
        List<Task> requests = [];
        // What was on screen at the press: an answer to the first request must not drop the ones after it.
        var read = Read;
        foreach (var kind in Kinds)
            if (Section(read, kind)?.State == "not_started" && _sending.Add(kind)) requests.Add(RequestAsync(kind));
        Notify();
        FollowDialog();
        return Task.WhenAll(requests);
    }

    public void Close()
    {
        DialogOpen = false;
        _dialog?.Cancel();
        _dialog?.Dispose();
        _dialog = null;
    }

    // What was accepted for one episode says nothing about the next.
    private string AskedFor(string kind) => $"{Read?.Target?.ContentId}:{Read?.Target?.FileId}:{kind}";

    private string? SelectedFile => _fileId?.ToString(CultureInfo.InvariantCulture);

    private async Task RequestAsync(string kind)
    {
        _refused.Remove(kind);
        var key = AskedFor(kind);
        _accepted.Remove(key);
        try
        {
            await _api.RequestAsync(_context, ContentId, kind, SelectedFile, null, _language, _token);
            // Only a read issued from here on can say that the writer is gone.
            _accepted[key] = _issued;
            await ReadAsync();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception)
        {
            _refused.Add(kind);
            Notify();
        }
        finally { _sending.Remove(kind); }
    }

    private void FollowDialog()
    {
        if (!DialogOpen) return;
        TranslateSection(PreviouslyKind);
        TranslateSection(SoFarKind);
        // Only an opened group is translated, so a group nobody opens costs nothing.
        if (LastSeasonOpen && LastSeasonLoaded) TranslateSection(LastSeasonKind);
        _ = ReadEarlierAsync(again: false);
        Poll();
    }

    // A ready recap in another language than the interface's is translated once; a refusal is final.
    private void TranslateSection(string kind)
    {
        if (Read?.Target is not { } target || Section(Read, kind) is not { State: "ready", Translation: { State: "not_started" } translation }) return;
        if (_translations.Add($"{target.ContentId}:{target.FileId}:{kind}:{translation.Language}")) _ = TranslateAsync(kind);
    }

    private async Task TranslateAsync(string kind)
    {
        try
        {
            await _api.RequestAsync(_context, ContentId, kind, SelectedFile, null, _language, _token);
            await ReadAsync();
        }
        catch (Exception) { }
    }

    /// <summary>The viewer opened an episode of the timeline: its events are translated once.</summary>
    public async Task OpenEpisodeAsync(TitleRecapEarlierItem item)
    {
        if (item.Translation is not { State: "not_started" } translation || item.Episode is not { } episode || Read?.Target is not { } target
            || !_translations.Add($"{target.FileId}:{episode.Id}:{translation.Language}")) return;
        try
        {
            await _api.RequestAsync(_context, ContentId, EpisodeKind, target.FileId, episode.Id, _language, _token);
            await ReadEarlierAsync(again: true);
        }
        catch (Exception) { }
    }

    private async Task ReadEarlierAsync(bool again)
    {
        if (!DialogOpen || IsMovie || Read?.Target is not { } target || Read.Previously?.State != "ready") return;
        var key = $"{target.FileId}:{ShowOriginal}";
        if (!again && key == _earlierKey) return;
        _earlierKey = key;
        var sequence = ++_issued;
        try
        {
            var list = await _api.ReadRecappedAsync(_context, ContentId, target.FileId, ShowOriginal, _language, _token);
            if (_token.IsCancellationRequested || sequence < _appliedEarlier || key != _earlierKey) return;
            _appliedEarlier = sequence;
            Earlier = list.Items ?? [];
            Notify();
            Poll();
        }
        catch (Exception error)
        {
            // A passing failure is read again the next time the recap is read.
            if (key == _earlierKey && TvProblems.IsTransient(error)) _earlierKey = null;
        }
    }

    private bool SectionsPreparing => Kinds.Any(kind => TitleRecapRules.IsPreparing(Section(Read, kind)));
    private bool EpisodesPreparing => Earlier.Any(item => item.Translation is { State: "preparing" });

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
        else FollowDialog();
    }

    private async Task ReadOriginalAsync()
    {
        var sequence = ++_issued;
        var fileId = _fileId;
        OriginalFailed = false;
        try
        {
            var read = await _api.ReadAsync(_context, ContentId, fileId, _lastSeasonWanted, original: true, _language, _token);
            if (IsStale(sequence, _appliedOriginal, fileId, read)) return;
            _appliedOriginal = sequence;
            Original = read;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { return; }
        catch (Exception)
        {
            if (IsStale(sequence, _appliedOriginal, fileId)) return;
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
