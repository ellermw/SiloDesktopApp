using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

// A channel's own HEVC comes as fragmented MP4: a playlist for the picture and one for the sound, with
// the same segments under the same numbers, each behind the init file of its run. mpv is given a master
// that names the two, both on the one timeline.
public sealed partial class LiveHlsProxy
{
    private const string IndexName = "index.m3u8", PictureName = "picture.m3u8", SoundName = "sound.m3u8";
    private const int MaxInitBytes = 1024 * 1024;

    private enum Part { Stream, Picture, Sound }

    /// <summary>Where a segment is upstream. Without an init file it is a transport stream, with its sound in it.</summary>
    private sealed record Source(Uri Address, Init? Init, Uri? Sound, Init? SoundInit);

    /// <summary>The init file of one run, read once.</summary>
    private sealed class Init(int number, Uri address, bool isSound, long firstSequence)
    {
        public long FirstSequence { get; } = firstSequence;
        public int Number { get; } = number;
        public Uri Address { get; } = address;
        public bool IsSound { get; } = isSound;
        /// <summary>Null for one that is gone.</summary>
        public Task<InitFile?>? Reading { get; set; }
    }

    private sealed record InitFile(byte[] Bytes, LiveMp4Track? Track);

    /// <summary>One reading of the playlists: the sound's when it has one of its own.</summary>
    private sealed record Reading(LivePlaylistDocument Playlist, Uri From, LivePlaylistDocument? Sound, Uri? SoundFrom);

    private sealed class PassThrough : ILiveRetimer
    {
        public bool Failed => true;
        public void Write(ReadOnlySpan<byte> input, IBufferWriter<byte> output) => output.Write(input);
        public void Complete(IBufferWriter<byte> output) { }
    }

    private readonly List<Init> _inits = [];
    // What FFmpeg reads all segments of a picture, or of a sound, with: the first of each.
    private readonly (LiveMp4Track Track, long FirstSequence)?[] _setUp = new (LiveMp4Track, long)?[2];
    private Uri? _playlist;
    private long _firstSequence;
    private long _delayFloor, _decodeDelay;
    private long _picturesSent;

    public void ContinueFrom(ILiveRelay previous)
    {
        if (previous is not LiveHlsProxy prior || prior._master != _master) return;
        lock (prior._gate) (_playlist, _firstSequence, _delayFloor) = (prior._playlist, prior._firstSequence, prior._map.DelayOf(0));
    }

    private long DecodeDelay(long needed)
    {
        lock (_gate)
        {
            // Once a fragment has gone out, increasing the lead would move the next DTS backwards.
            // Record the larger requirement for the replacement before retiring this load.
            var required = _map.DelayOf(Math.Max(_delayFloor, needed));
            if (_decodeDelay != 0 && required > _decodeDelay) throw new RelayOver(LiveRelayEvent.EpochRetired);
            return _decodeDelay = required;
        }
    }

    /// <summary>Segments with a picture that mpv has been given whole.</summary>
    public long PicturesSent => Interlocked.Read(ref _picturesSent);

    /// <summary>Both playlists as far as both go: a segment is not named to mpv before its sound is there.</summary>
    private async Task<Reading> ReadPlaylistsAsync(Uri address, Uri? sound, CancellationToken ct)
    {
        var (playlist, from) = await ReadPlaylistAsync(address, isMaster: false, LivePlaylistParser.ParseMedia, ct).ConfigureAwait(false);
        lock (_gate)
        {
            // A real epoch change can start its sequence numbers over. A decoder change cannot.
            if (_playlist != from) (_playlist, _firstSequence, _delayFloor) = (from, 0, 0);
            if (_firstSequence > playlist.MediaSequence)
                playlist = playlist with { MediaSequence = _firstSequence, Segments = [.. playlist.Segments.Where(segment => segment.Sequence >= _firstSequence)] };
        }
        if (sound == null) return new(playlist, from, null, null);
        var (heard, heardFrom) = await ReadPlaylistAsync(sound, isMaster: false, LivePlaylistParser.ParseMedia, ct).ConfigureAwait(false);
        // Either window can slide between requests. An empty intersection waits for the next poll.
        var first = Math.Max(playlist.MediaSequence, heard.MediaSequence);
        var newest = heard.Segments.Count == 0 ? -1 : heard.Segments[^1].Sequence;
        if (first != playlist.MediaSequence || (playlist.Segments.Count > 0 && playlist.Segments[^1].Sequence > newest))
            playlist = playlist with { MediaSequence = first, Segments = [.. playlist.Segments.Where(segment => segment.Sequence >= first && segment.Sequence <= newest)] };
        return new(playlist, from, heard, heardFrom);
    }

    /// <summary>Under the lock.</summary>
    private void Keep(Reading now)
    {
        var sounds = now.Sound?.Segments.ToDictionary(segment => segment.Sequence);
        foreach (var segment in now.Playlist.Segments)
        {
            if (Resolve(now.From, segment.Uri) is not { } address) continue;
            var sound = sounds?.GetValueOrDefault(segment.Sequence);
            _sources[segment.Sequence] = new(address, InitOf(now.From, segment, isSound: false),
                sound == null ? null : Resolve(now.SoundFrom!, sound.Uri), sound == null ? null : InitOf(now.SoundFrom!, sound, isSound: true));
        }
        while (_sources.Count > 0 && _sources.Keys.First() is var oldest && oldest < now.Playlist.MediaSequence - KeptAddresses) _sources.Remove(oldest);
    }

    private Init? InitOf(Uri from, LivePlaylistSegment segment, bool isSound)
    {
        if (segment.Map == null || Resolve(from, segment.Map) is not { } address) return null;
        if (_inits.FindLast(init => init.IsSound == isSound && init.Address == address) is { } known) return known;
        var added = new Init(_inits.Count + 1, address, isSound, segment.Sequence);
        _inits.Add(added);
        return added;
    }

    /// <summary>
    /// The playlist as mpv gets it: local addresses, one run. The discontinuities are gone with the
    /// timestamps that made them. Under the lock.
    /// </summary>
    private byte[] TextOf(LivePlaylistDocument playlist, bool sound)
    {
        var isMp4 = playlist.Segments.Any(segment => segment.Map != null);
        var text = new StringBuilder($"#EXTM3U\n#EXT-X-VERSION:{(isMp4 ? 7 : 3)}\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{(long)Math.Ceiling(playlist.TargetDuration)}\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{playlist.MediaSequence}\n");
        if (playlist.HoldBack is { } holdBack) text.Append(CultureInfo.InvariantCulture, $"#EXT-X-START:TIME-OFFSET=-{holdBack:0.###}\n");
        Init? before = null;
        foreach (var segment in playlist.Segments)
        {
            var source = _sources.GetValueOrDefault(segment.Sequence);
            var init = sound ? source?.SoundInit : source?.Init;
            if (init != null && init != before) text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MAP:URI=\"init/{init.Number}.mp4?k={_routeToken}\"\n");
            before = init ?? before;
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{segment.Duration:0.000###},\n{(sound ? "sound" : "seg")}/{segment.Sequence}.{(isMp4 ? "m4s" : "ts")}?k={_routeToken}\n");
        }
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    // The picture first: FFmpeg counts its seeks from the stream it reads first.
    private byte[] MasterText() => Encoding.ASCII.GetBytes($"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO=\"sound\"\n{PictureName}?k={_routeToken}\n"
        + $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",NAME=\"sound\",AUTOSELECT=YES,DEFAULT=YES,URI=\"{SoundName}?k={_routeToken}\"\n");

    /// <summary>The number in a local name such as "seg/41.ts".</summary>
    private static bool TryNumber(string name, string folder, string kind, out long number)
    {
        number = 0;
        return name.Length > folder.Length + kind.Length && name.StartsWith(folder, StringComparison.Ordinal) && name.EndsWith(kind, StringComparison.Ordinal)
            && long.TryParse(name.AsSpan(folder.Length, name.Length - folder.Length - kind.Length), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static (Part Part, long Sequence)? SegmentOf(string? name) => name == null ? null
        : TryNumber(name, "seg/", ".ts", out var number) ? (Part.Stream, number)
        : TryNumber(name, "seg/", ".m4s", out number) ? (Part.Picture, number)
        : TryNumber(name, "sound/", ".m4s", out number) ? (Part.Sound, number) : null;

    private static string MediaType(Part part) => part switch { Part.Picture => "video/mp4", Part.Sound => "audio/mp4", _ => "video/mp2t" };

    // --- init files

    private Task<InitFile?> ReadInitAsync(Init init)
    {
        lock (_gate)
            return init.Reading is { IsFaulted: false } known ? known : init.Reading = Task.Run(() => FetchInitAsync(init, _stop.Token));
    }

    private async Task<InitFile?> FetchInitAsync(Init init, CancellationToken ct)
    {
        for (var failures = 0; ; failures++)
        {
            TimeSpan? asked = null;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(_timings.PlaylistDeadline);
                try
                {
                    using var response = await SendAsync(init.Address, deadline.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotFound) return null;
                    if (response.IsSuccessStatusCode)
                    {
                        await response.Content.LoadIntoBufferAsync(MaxInitBytes, deadline.Token).ConfigureAwait(false);
                        var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
                        var track = LiveMp4Track.Read(bytes);
                        if (track == null || track.IsPicture == init.IsSound)
                        {
                            Log($"load {Load} init {init.Number} cannot be read");
                            _map.MarkUnreliable();
                            return new(bytes, null);
                        }
                        // FFmpeg keeps the clock and the sound's setup of the first: another needs a new player.
                        if (!Fits(init, track)) throw new RelayOver(LiveRelayEvent.EpochRetired);
                        return new(bytes, track);
                    }
                    await ThrowIfOverAsync(response, isMaster: false, deadline.Token).ConfigureAwait(false);
                    asked = RetryAfter(response);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { }
            }
            await Task.Delay(asked ?? Backoff(failures), ct).ConfigureAwait(false);
        }
    }

    private bool Fits(Init init, LiveMp4Track track)
    {
        lock (_gate)
        {
            var first = _setUp[init.IsSound ? 1 : 0] ??= (track, init.FirstSequence);
            if (first.Track.TimeScale == track.TimeScale && first.Track.Setup.AsSpan().SequenceEqual(track.Setup)) return true;
            // Even if the older init was requested by a rewind, restart on the newer side of the seam.
            _firstSequence = Math.Max(_firstSequence, Math.Max(first.FirstSequence, init.FirstSequence));
            return false;
        }
    }

    private async Task ServeInitAsync(Socket client, NetworkStream stream, long number, bool headOnly, CancellationToken ct)
    {
        Init? init;
        lock (_gate) init = _inits.Find(init => init.Number == number);
        InitFile? file = null;
        var status = (Code: 404, Reason: "Not Found");
        if (init != null)
        {
            try { file = await ReadInitAsync(init).WaitAsync(_timings.SegmentGiveUp, ct).ConfigureAwait(false); }
            catch (RelayOver over) { End(over.Reason); }
            catch (TimeoutException) { status = (504, "Gateway Timeout"); }
        }
        if (init is { IsSound: false } && file?.Track is not { IsPicture: true })
            NoteFailedDelivery(client, Part.Picture, headOnly, ct);
        if (file == null)
        {
            await HeaderAsync(stream, status.Code, status.Reason, null, 0, ct).ConfigureAwait(false);
            return;
        }
        await HeaderAsync(stream, 200, "OK", MediaType(init!.IsSound ? Part.Sound : Part.Picture), file.Bytes.Length, ct).ConfigureAwait(false);
        if (!headOnly) await stream.WriteAsync(file.Bytes, ct).ConfigureAwait(false);
    }

    // --- segments

    /// <summary>Null when the init file is gone; an unreadable file still has its original bytes.</summary>
    private async Task<InitFile?> InitOfAsync(Source source, Part part, CancellationToken ct)
        => (part == Part.Sound ? source.SoundInit : source.Init) is { } init ? await ReadInitAsync(init).WaitAsync(ct).ConfigureAwait(false) : null;

    private ILiveRetimer RetimerOf(long sequence, Part part, LiveMp4Track? track) => part == Part.Stream
        ? new LiveTsRetimer(_map.OffsetOf(sequence), picture => _map.Learn(sequence, picture))
        : track == null ? new PassThrough()
        // The picture alone says where its run is: the sound may begin before it.
        : new LiveMp4Retimer(track, _map.OffsetOf(sequence), begins => part == Part.Picture ? _map.Learn(sequence, begins) : null, DecodeDelay);

    private enum PictureTiming { Ready, Missing, Unreadable }

    /// <summary>
    /// The sound of a run was asked for before any of its pictures: the head of the picture it goes with
    /// is read, for where the run is on the timeline. Unreadable times still allow pass-through sound.
    /// </summary>
    private async Task<PictureTiming> LearnFromPictureAsync(long sequence, Source source, CancellationToken ct)
    {
        if (_map.OffsetOf(sequence) != null) return PictureTiming.Ready;
        if (await InitOfAsync(source, Part.Picture, ct).ConfigureAwait(false) is not { } file) return PictureTiming.Missing;
        if (file.Track is not { } track) return PictureTiming.Unreadable;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            for (var failures = 0; _map.OffsetOf(sequence) == null; failures++)
            {
                TimeSpan? asked = null;
                try
                {
                    using var response = await SendAsync(source.Address, ct).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotFound) return PictureTiming.Missing;
                    if (response.IsSuccessStatusCode)
                    {
                        var retimer = RetimerOf(sequence, Part.Picture, track);
                        var unused = new ArrayBufferWriter<byte>(CopyBufferSize);
                        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        while (_map.OffsetOf(sequence) == null)
                        {
                            var read = await body.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct).ConfigureAwait(false);
                            // Its times cannot be read: both go out with their own.
                            if (read == 0) return PictureTiming.Unreadable;
                            retimer.Write(buffer.AsSpan(0, read), unused);
                            if (retimer.Failed) return PictureTiming.Unreadable;
                            unused.ResetWrittenCount();
                        }
                        return PictureTiming.Ready;
                    }
                    await ThrowIfOverAsync(response, isMaster: false, ct).ConfigureAwait(false);
                    asked = RetryAfter(response);
                }
                catch (Exception error) when (error is HttpRequestException or IOException) { }
                await Task.Delay(asked ?? Backoff(failures), ct).ConfigureAwait(false);
            }
            return PictureTiming.Ready;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
