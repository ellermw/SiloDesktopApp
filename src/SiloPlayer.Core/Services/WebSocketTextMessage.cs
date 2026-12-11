using System.Text;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Collects the fragments of one WebSocket text message. A receive call returns whatever bytes
/// fit its buffer, so a fragment can end in the middle of a UTF-8 character: the bytes are kept
/// and decoded once, when the message is complete. The size is bounded so a peer cannot grow one
/// unfinished message until memory runs out.
/// </summary>
public sealed class WebSocketTextMessage(int maxBytes = WebSocketTextMessage.DefaultMaxBytes)
{
    /// <summary>Far above any event or playback frame the server sends, which are small JSON objects.</summary>
    public const int DefaultMaxBytes = 16 * 1024 * 1024;

    private readonly MemoryStream _bytes = new();
    private readonly int _maxBytes = maxBytes > 0 ? maxBytes : throw new ArgumentOutOfRangeException(nameof(maxBytes));

    /// <summary>Adds a fragment. False means the message passed the limit and the connection must be dropped.</summary>
    public bool TryAppend(ReadOnlySpan<byte> fragment)
    {
        if (fragment.Length > _maxBytes - _bytes.Length)
        {
            _bytes.SetLength(0);
            return false;
        }
        _bytes.Write(fragment);
        return true;
    }

    /// <summary>Returns the completed message and starts the next one.</summary>
    public string Take()
    {
        var text = Encoding.UTF8.GetString(_bytes.GetBuffer(), 0, checked((int)_bytes.Length));
        _bytes.SetLength(0);
        return text;
    }
}
