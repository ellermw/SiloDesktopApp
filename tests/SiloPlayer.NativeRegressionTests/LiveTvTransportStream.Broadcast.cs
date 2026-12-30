using System.IO.Compression;

/// <summary>A synthetic interlaced broadcast with a DVB subtitle stream before the embedded captions.</summary>
internal sealed partial class LiveTvTransportStream
{
    private const int Ac3Ticks = 2880; // 1536 samples at 48 kHz

    internal byte[] Broadcast(long first)
    {
        if (_soundAt < 0) _soundAt = first;
        using var packets = new MemoryStream();
        // Video PID 256, first audio PID 257 and DVB subtitles PID 258.
        Section(packets, 0, [0x00, 0xb0, 0x0d, 0, 1, 0xc1, 0, 0, 0, 1, 0xf0, 0]);
        Section(packets, TablePid, [0x02, 0xb0, 0x26, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0,
            0x02, 0xe1, 0, 0xf0, 0, 0x81, 0xe1, 1, 0xf0, 0,
            0x06, 0xe1, 2, 0xf0, 10, 0x59, 8, .. "eng"u8, 0x10, 0, 1, 0, 1]);
        Captions?.Begin();
        for (var i = 0; i < BroadcastData.Pictures.Length; i++)
        {
            var shown = first + i * (long)PictureTicks;
            var unit = BroadcastData.Pictures[i];
            if (Captions != null)
            {
                // MPEG-2 user_data ahead of the first slice, without the H.264 SEI wrapper.
                var at = unit.AsSpan().IndexOf("\0\0\x01\x01"u8);
                unit = [.. unit.AsSpan(0, at), 0, 0, 1, 0xb2, .. Captions.Next()[5..^1], .. unit.AsSpan(at)];
            }
            Packets(packets, VideoPid, Piece(0xe0, shown, unit, bounded: false), clock: shown - Lead, random: i == 0);
            for (; _soundAt < shown + PictureTicks; _soundAt += Ac3Ticks)
                Packets(packets, AudioPid, Piece(0xbd, _soundAt, BroadcastData.Silence, bounded: true));
        }
        return packets.ToArray();
    }

    // Generated here once so a test machine needs neither an encoder nor a download. The elementary
    // streams are a second of sky, hills and a moving square, and one silent AC-3 frame. No recording.
    // ffmpeg -f lavfi -i <sky> -f lavfi -i color=white:s=10x10:r=25 -filter_complex
    //   "[0:v][1:v]overlay=x=16+16*n:y=150" -frames:v 25 -c:v mpeg2video -pix_fmt yuv420p
    //   -flags +ilme+ildct -top 1 -q:v 5 -g 25 -bf 0 -an -f mpeg2video fixture.m2v
    // sky = color=c=0x347dbc:s=480x288:r=25,geq=lum='if(gt(Y,226+11*sin(X/50)),57,if(gt(Y,200+18*sin(X/74)),85,if(lt((X-342)^2+(Y-78)^2,36^2),220,108+Y/3)))'
    //   :cb='if(gt(Y,100+9*sin(X/37)),116,if(lt((X-171)^2+(Y-39)^2,18^2),54,184-Y/3))'
    //   :cr='if(gt(Y,100+9*sin(X/37)),88,if(lt((X-171)^2+(Y-39)^2,18^2),148,78+Y/6))'
    // ffmpeg -f lavfi -i anullsrc=cl=5.1:r=48000 -frames:a 1 -c:a ac3 -b:a 384k -f ac3 fixture.ac3
    private static class BroadcastData
    {
        internal static readonly byte[][] Pictures = Split(Unpack("""
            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
            """));
        internal static readonly byte[] Silence = Unpack("""
            H4sIAAAAAAAEAOMu324j4/D6h4Pd/5IWFoGGJgEBJyYOB4dVe2p+fn5+fr7d/7nxdlAmcdTjf6UkqX9+vv/nVZLUz7ezfx5OkvqaH+R44/QfQSWXTiEVDwYg
            yAWKPbudu+2eTcXHx8f75UDUsdu5n59tXZsddQ1EXACqug/Uuu127naIPFjZ7dx9NdfgioBqpIE2mAFNghsDpMxu5883ham51sDAwHYd6IxcoFF4FQFdexao
            Zg+Sk95uu/38LEzN1gUMDIyb2A+APMDAuBXot9lAMyuQbJbO3X5+Ftx5DgwMzFj8mbvt52eYiWszgEblA4MIqOb2cbz+jCcvMKS3YfjzhDzYB1hDxSZ32307
            uIfXAlXxYvqzFyNU9gH9CVSTL4fPn9ginZjAyMP0p0INxAvYQuXjtts1P+Ee3gJUZU5e7GPxJ5ZIJyowdmP4M6fxA8QLo1lhILMCAxUBnxYA68WlxwAGAAA=
            """);

        private static byte[] Unpack(string text)
        {
            using var input = new GZipStream(new MemoryStream(Convert.FromBase64String(text)), CompressionMode.Decompress);
            using var output = new MemoryStream();
            input.CopyTo(output);
            return output.ToArray();
        }

        private static byte[][] Split(byte[] video)
        {
            List<int> offsets = [];
            for (var i = 0; i <= video.Length - 4; i++)
                if (video.AsSpan(i, 4).SequenceEqual("\0\0\x01\0"u8)) offsets.Add(i);
            if (offsets.Count != 25) throw new InvalidDataException("The broadcast sample is incomplete.");
            offsets[0] = 0; // Include the sequence and group headers.
            offsets.Add(video.Length);
            return [.. Enumerable.Range(0, 25).Select(i => video[offsets[i]..offsets[i + 1]])];
        }
    }
}
