using System.Text;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>Where direct-connection diagnostics go. Every line written here has already passed <see cref="DirectConnectionLogRedaction"/>.</summary>
public interface IDirectConnectionLog
{
    void Write(string message);
}

/// <summary>The app's log sink: <c>direct_connections.txt</c> beside the other local logs.</summary>
public sealed class LocalDirectConnectionLog : IDirectConnectionLog
{
    public const string FileName = "direct_connections.txt";
    public static LocalDirectConnectionLog Instance { get; } = new();
    public void Write(string message) => LocalLog.AppendLine(FileName, message);
}

/// <summary>
/// Removes anything that looks like a ticket, key or token from text before it is logged: long hex runs, node and private
/// keys, long base64 or base64url runs, dotted token shapes, URL queries and credentials, and any literal secret the caller names.
/// Control characters are dropped and the text is bounded.
/// </summary>
public static partial class DirectConnectionLogRedaction
{
    public const int MaxLength = 1024;
    private const string Redacted = "<redacted>";

    public static string Redact(string? text, IEnumerable<string?>? knownSecrets = null)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var value = text.Length > MaxLength * 4 ? text[..(MaxLength * 4)] : text;
        if (knownSecrets != null)
            foreach (var secret in knownSecrets)
                if (secret is { Length: >= 8 }) value = value.Replace(secret, Redacted, StringComparison.OrdinalIgnoreCase);
        value = LocalLog.RedactDiagnosticText(value);
        value = UrlQueryRegex().Replace(value, "${url}?" + Redacted);
        value = PrefixedKeyRegex().Replace(value, "${prefix}" + Redacted);
        value = DottedTokenRegex().Replace(value, Redacted);
        value = HexRunRegex().Replace(value, Redacted);
        value = Base64RunRegex().Replace(value, Redacted);
        var builder = new StringBuilder(Math.Min(value.Length, MaxLength));
        foreach (var c in value)
        {
            if (builder.Length >= MaxLength) { builder.Append('…'); break; }
            builder.Append(char.IsControl(c) ? ' ' : c);
        }
        return builder.ToString();
    }

    [GeneratedRegex(@"(?<url>\b[a-zA-Z][a-zA-Z0-9+.-]*://[^\s?#""']+)\?[^\s""']*")]
    private static partial Regex UrlQueryRegex();

    [GeneratedRegex(@"(?<prefix>\b(?:nodekey|privkey|discokey|mkey|nlpub|ticket|token|key)[:=]\s*)[^\s,;""'}]+", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixedKeyRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]{4,})+\b")]
    private static partial Regex DottedTokenRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{32,}\b")]
    private static partial Regex HexRunRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/_-])[A-Za-z0-9+/_-]{24,}={0,2}")]
    private static partial Regex Base64RunRegex();
}
