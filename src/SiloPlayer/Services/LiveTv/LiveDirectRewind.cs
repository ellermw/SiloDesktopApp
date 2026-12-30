using Microsoft.Win32.SafeHandles;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

/// <summary>
/// One file per random access interval, in the user's private cache. All access is serialized on
/// relay workers. Closing a handle unlinks its file, including when the process dies. No database,
/// persistent names, program metadata or grant addresses. Disk trouble only shortens rewind.
/// </summary>
internal sealed class LiveDirectRewind(string directory, long maximumBytes = LiveDirectRewind.MaxBytes,
    Func<long>? freeSpace = null) : IDisposable
{
    internal const long MaxBytes = 4L * 1024 * 1024 * 1024;
    private const long Reserve = 256L * 1024 * 1024;
    private const int MaxPiece = 64 * 1024 * 1024;
    private const int MaxHandles = 7200;

    private sealed class Piece(long offset, LiveDirectCut cut, SafeFileHandle file)
    {
        public long Offset { get; } = offset;
        public double Start { get; } = cut.Seconds;
        public byte[] Tables { get; } = cut.Tables;
        public SafeFileHandle File { get; } = file;
        public int Length { get; set; }
    }

    private readonly LinkedList<Piece> _pieces = [];
    private long _space;
    internal long Bytes { get; private set; }
    // Directory entries on Windows may still report zero bytes until the last open handle closes.
    internal long LengthOnDisk => _pieces.Sum(piece => RandomAccess.GetLength(piece.File));
    internal int Count => _pieces.Count;
    internal long? FirstOffset => _pieces.First?.Value.Offset;
    // The last piece is still open. It is readable on the way back up to the live stream.
    internal double? Start => Count > 1 ? _pieces.First!.Value.Start : null;

    /// <summary>Sweep remnants of an abnormal shutdown. Never follow a directory or touch somebody else's file.</summary>
    internal static void Clear(string directory)
    {
        try
        {
            if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var path in Directory.EnumerateFiles(directory, "*.ts"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
                    try { File.Delete(path); }
                    catch (Exception error) when (DiskError(error)) { /* Still held by an active player. */ }
        }
        catch (Exception error) when (DiskError(error)) { }
    }

    public void Trim(double end, double seconds)
    {
        while (_pieces.First is { } first && (!(seconds > 0) || first.Value.Start < end - seconds))
            Drop();
    }

    public void Append(long offset, ReadOnlySpan<byte> bytes, IReadOnlyList<LiveDirectCut> cuts, double end, double seconds)
    {
        Trim(end, seconds);
        if (!(seconds > 0)) return;
        try
        {
            var from = 0;
            foreach (var cut in cuts)
            {
                if (cut.Seconds < end - seconds) continue;
                if (cut.Offset < 0)
                {
                    // The coded picture confirmed a PES that began in an earlier write.
                    Split(offset + cut.Offset, cut);
                    continue;
                }
                Write(bytes[from..cut.Offset]);
                from = cut.Offset;
                Open(offset + from, cut);
            }
            Write(bytes[from..]);
        }
        catch (Exception error) when (DiskError(error)) { Dispose(); }
    }

    private void Split(long offset, LiveDirectCut cut)
    {
        if (_pieces.Last?.Value is not { } piece || offset < piece.Offset) return;
        var keep = (int)(offset - piece.Offset);
        if (keep >= piece.Length) return;
        var prefix = new byte[piece.Length - keep];
        for (var at = 0; at < prefix.Length;)
        {
            var read = RandomAccess.Read(piece.File, prefix.AsSpan(at), keep + at);
            if (read == 0) return;
            at += read;
        }
        RandomAccess.SetLength(piece.File, keep);
        piece.Length = keep;
        Bytes -= prefix.Length;
        Open(offset, cut);
        Write(prefix);
    }

    private void Open(long offset, LiveDirectCut cut)
    {
        while (Count >= MaxHandles) Drop();
        var available = freeSpace?.Invoke() ?? new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
        _space = available - Reserve;
        // Leave room for the next pictures as well. Reclaim the oldest complete files first.
        while (Count != 0 && _space < Math.Min(8 * 1024 * 1024, maximumBytes))
        {
            _space += _pieces.First!.Value.Length;
            Drop();
        }
        if (_space <= 0) return;
        Directory.CreateDirectory(directory);
        var file = File.OpenHandle(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".ts"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        _pieces.AddLast(new Piece(offset, cut, file));
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || Count == 0) return;
        while (Count > 1 && (Bytes + bytes.Length > maximumBytes || _space < bytes.Length))
        {
            _space += _pieces.First!.Value.Length;
            Drop();
        }
        var piece = _pieces.Last!.Value;
        if (Bytes + bytes.Length > maximumBytes || _space < bytes.Length || piece.Length + bytes.Length > MaxPiece)
        {
            // Never leave a hole for a reader to cross. Try again at the next random access point.
            Dispose();
            return;
        }
        RandomAccess.Write(piece.File, bytes, piece.Length);
        piece.Length += bytes.Length;
        Bytes += bytes.Length;
        _space -= bytes.Length;
    }

    /// <summary>The last complete random access point at or before the requested time, clamped at either end.</summary>
    public (long Offset, byte[] Tables)? At(double seconds)
    {
        var piece = _pieces.Last?.Previous;
        if (piece == null) return null;
        while (piece.Previous != null && piece.Value.Start > seconds) piece = piece.Previous;
        return (piece.Value.Offset, piece.Value.Tables);
    }

    public int Read(long offset, Span<byte> destination)
    {
        for (var item = _pieces.Last; item != null; item = item.Previous)
        {
            var piece = item.Value;
            if (offset < piece.Offset) continue;
            var at = offset - piece.Offset;
            if (at >= piece.Length) break;
            try { return RandomAccess.Read(piece.File, destination[..Math.Min(destination.Length, piece.Length - (int)at)], at); }
            catch (Exception error) when (DiskError(error)) { Dispose(); return 0; }
        }
        return 0;
    }

    private static bool DiskError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private void Drop()
    {
        var first = _pieces.First!.Value;
        _pieces.RemoveFirst();
        Bytes -= first.Length;
        first.File.Dispose();
    }

    public void Dispose()
    {
        while (Count != 0) Drop();
    }
}
