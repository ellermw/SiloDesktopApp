using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;

/// <summary>
/// Stand-ins for the farm pictures a server serves at /profile-avatars/: a coloured ground with a light disc, one colour per
/// icon, made here so no official artwork is kept in this repository.
/// </summary>
internal static class FarmAvatarArt
{
    internal static HttpResponseMessage Response(string path)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png(Path.GetFileNameWithoutExtension(path))) };
        response.Content.Headers.ContentType = new("image/png");
        return response;
    }

    internal static byte[] Png(string id)
    {
        const int size = 128;
        var seed = id.Aggregate(17u, (hash, letter) => unchecked(hash * 31 + letter));
        var ground = new[] { (byte)(60 + seed % 140), (byte)(60 + seed / 7 % 140), (byte)(60 + seed / 49 % 140) };
        var light = new byte[] { 244, 236, 214 };
        var rows = new byte[size * (1 + size * 3)];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var disc = (x - 64) * (x - 64) + (y - 70) * (y - 70) < 40 * 40;
                (disc ? light : ground).CopyTo(rows, y * (1 + size * 3) + 1 + x * 3);
            }
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(rows);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, size);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), size);
        header[8] = 8; header[9] = 2; // eight bits a channel, RGB
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Chunk(png, "IHDR"u8, header);
        Chunk(png, "IDAT"u8, packed.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        png.Write(type);
        png.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var part in type) crc = Next(crc, part);
        foreach (var part in data) crc = Next(crc, part);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        png.Write(number);
        static uint Next(uint crc, byte value)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            return crc;
        }
    }
}
