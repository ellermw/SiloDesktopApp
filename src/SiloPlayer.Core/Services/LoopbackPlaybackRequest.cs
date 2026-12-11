using System.Buffers;
using System.Text;

namespace SiloPlayer.Core.Services;

internal sealed record LoopbackPlaybackRequest(string Method, string Target, Dictionary<string, string> Headers)
{
    internal const int MaxRequestLineBytes = 8 * 1024;
    internal const int MaxRequestHeaderBytes = 64 * 1024;
    internal const int MaxHeaderCount = 100;
    // mpv opens a new connection for every seek, and an old one can linger while
    // its upstream read unwinds. The cap only has to stop unbounded growth.
    internal const int MaxActiveClients = 512;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(10);

    internal static async Task<LoopbackPlaybackRequest?> ReadAsync(Stream stream, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(HeaderTimeout);
        var buffer = ArrayPool<byte>.Shared.Rent(MaxRequestHeaderBytes);
        try
        {
            string[]? requestParts = null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var length = 0;
            var lineStart = 0;
            var headerCount = 0;
            while (length < MaxRequestHeaderBytes)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(length, Math.Min(4096, MaxRequestHeaderBytes - length)), deadline.Token)
                    .ConfigureAwait(false);
                if (read == 0)
                    return null;

                var end = length + read;
                for (; length < end; length++)
                {
                    if (buffer[length] != (byte)'\n')
                    {
                        if (requestParts is null && length >= MaxRequestLineBytes &&
                            (length > MaxRequestLineBytes || buffer[length] != (byte)'\r'))
                            return null;
                        continue;
                    }

                    var lineEnd = length > lineStart && buffer[length - 1] == (byte)'\r' ? length - 1 : length;
                    var line = buffer.AsSpan(lineStart, lineEnd - lineStart);
                    lineStart = length + 1;
                    if (requestParts is null)
                    {
                        requestParts = Encoding.ASCII.GetString(line).Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                        if (requestParts.Length != 3)
                            return null;
                        continue;
                    }

                    if (line.IsEmpty)
                        return new LoopbackPlaybackRequest(requestParts[0], requestParts[1], headers);
                    if (++headerCount > MaxHeaderCount)
                        return null;

                    var separator = line.IndexOf((byte)':');
                    if (separator > 0)
                    {
                        var name = Encoding.ASCII.GetString(line[..separator]).Trim();
                        headers[name] = Encoding.ASCII.GetString(line[(separator + 1)..]).Trim();
                    }
                }
            }
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
