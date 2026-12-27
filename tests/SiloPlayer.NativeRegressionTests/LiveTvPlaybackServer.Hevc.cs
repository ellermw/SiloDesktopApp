using System.Globalization;
using System.Text;

/// <summary>A channel whose source sends HEVC: in this size, and in HDR10 or not.</summary>
internal sealed record LiveTvOwnForm(int Width, int Height, bool Hdr = false, bool WithoutPictures = false)
{
    internal LiveTvHevcStream Encoder(double hue, int setup) => new(Width, Height, hue, Hdr, setup) { WithoutPictures = WithoutPictures };
}

// The source's own HEVC, as the server gives it to a player that said it takes it: a playlist for the
// picture and one for its sound, with the same segments, and an init file for each run.
internal sealed partial class LiveTvPlaybackServer
{
    /// <summary>The server gives the source's own HEVC and HDR. An older one does not know what a player says of them.</summary>
    internal bool GivesHevc { get; init; }
    /// <summary>The profile's own limit.</summary>
    internal int? MaxBitrateKbps { get; init; }

    internal sealed partial class Session
    {
        // One for each time the source came back.
        private readonly List<LiveTvHevcStream> _encoders = [];
        private bool _own;

        /// <summary>It plays the source's own HEVC.</summary>
        internal bool IsOwn { get { lock (_gate) return _own; } }

        private void BeginOwn()
        {
            _own = true;
            _encoders.Add(_channel.Own!.Encoder(_channel.Hue, 0));
        }

        private Piece OwnPiece()
        {
            // It comes back with an encoder whose parameter sets are others.
            if (_restarted) _encoders.Add(_channel.Own!.Encoder(_channel.Hue, 3 * _encoders.Count));
            var (picture, sound) = _encoders[^1].Segment(Pictures);
            return new(_next++, SegmentSeconds, _restarted, picture) { Sound = sound, Run = _encoders.Count };
        }

        internal string OwnMaster() => "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",NAME=\"sound\",AUTOSELECT=YES,DEFAULT=YES,CHANNELS=\"2\",URI=\"e/" + Epoch + "/sound.m3u8\"\n"
            + "#EXT-X-STREAM-INF:BANDWIDTH=20000000,CODECS=\"hvc1.2.4.L153.90,mp4a.40.2\",AUDIO=\"sound\"\ne/" + Epoch + "/index.m3u8\n";

        internal string OwnPlaylist(string prefix)
        {
            lock (_gate)
            {
                Advance();
                var listed = _pieces.TakeLast(_listed).ToArray();
                var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:2\n");
                text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{listed[0].Sequence}\n#EXT-X-DISCONTINUITY-SEQUENCE:{listed[0].Run - 1}\n");
                var run = 0;
                foreach (var piece in listed)
                {
                    if (run != 0 && piece.Run != run) text.Append("#EXT-X-DISCONTINUITY\n");
                    if (piece.Run != run) text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MAP:URI=\"{prefix}init_{run = piece.Run:000000}.mp4\"\n");
                    text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{piece.Seconds:0.000000},\n{prefix}seg_{piece.Sequence:000000}.m4s\n");
                }
                return text.ToString();
            }
        }

        internal byte[]? OwnFile(string name)
        {
            var isSound = name.StartsWith("sound_", StringComparison.Ordinal);
            if (isSound) name = name[6..];
            var number = int.Parse(Path.GetFileNameWithoutExtension(name).Split('_')[1], CultureInfo.InvariantCulture);
            lock (_gate)
            {
                if (name.StartsWith("init_", StringComparison.Ordinal)) return isSound ? LiveTvHevcStream.SoundInit() : _encoders[number - 1].PictureInit();
                var piece = _pieces.Find(piece => piece.Sequence == number);
                return isSound ? piece?.Sound : piece?.Bytes;
            }
        }
    }
}
