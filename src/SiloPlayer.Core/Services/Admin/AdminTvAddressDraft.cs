using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvAddressMode { Keep, Url, File }

/// <summary>What an address is of, for its words.</summary>
public enum AdminTvAddressKind { Playlist, Guide, Tuner }

public enum AdminTvAddressFault { Empty, NotWeb, Malformed, UserInfo, FilePath, HeaderLine }

/// <summary>What is wrong with an address before it is sent.</summary>
/// <param name="Line">The first request header line that is not <c>Name: value</c>, from 1.</param>
public sealed record AdminTvAddressProblem(AdminTvAddressFault Fault, int Line = 0);

/// <summary>
/// The address part of a form (WebUI <c>AddressDraft</c>). An address is write-only: the form never has the stored one. <c>Keep</c> sends nothing,
/// so the stored address, its headers and its private-network switch stay; a new one replaces all three. It may hold an account's password: it is
/// not logged, not kept as a key, and not named in an error.
/// </summary>
public sealed partial record AdminTvAddressDraft(AdminTvAddressMode Mode, string Value = "", bool AllowPrivate = false, string Headers = "")
{
    public static AdminTvAddressDraft Keep { get; } = new(AdminTvAddressMode.Keep);
    public static AdminTvAddressDraft Web { get; } = new(AdminTvAddressMode.Url);

    public bool Replaces => Mode != AdminTvAddressMode.Keep;

    /// <summary>The other way to name it; what was typed for the first is dropped, the rest stays.</summary>
    public AdminTvAddressDraft By(AdminTvAddressMode mode) => mode == Mode ? this : this with { Mode = mode, Value = "" };

    public AdminTvAddressProblem? Problem()
    {
        if (Mode == AdminTvAddressMode.Keep) return null;
        var value = Value.Trim();
        if (value.Length == 0) return new(AdminTvAddressFault.Empty);
        // A path inside the import folder: relative, and never climbing out.
        if (Mode == AdminTvAddressMode.File)
            return value.StartsWith('/') || value.Split('/', '\\').Contains("..") ? new(AdminTvAddressFault.FilePath) : null;
        if (!WebAddress().IsMatch(value)) return new(AdminTvAddressFault.NotWeb);
        // The server refuses a user name or password before the host.
        if (Credentials().IsMatch(value)) return new(AdminTvAddressFault.UserInfo);
        if (!Uri.TryCreate(value, UriKind.Absolute, out _)) return new(AdminTvAddressFault.Malformed);
        return ParseHeaders(Headers, out _) is > 0 and var line ? new(AdminTvAddressFault.HeaderLine, line) : null;
    }

    /// <summary>Reads the header lines. Answers the first line that is not <c>Name: value</c>, from 1, or 0.</summary>
    internal static int ParseHeaders(string text, out IReadOnlyDictionary<string, string> headers)
    {
        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        headers = read;
        // A text box ends its lines with a carriage return.
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var at = 0; at < lines.Length; at++)
        {
            var line = lines[at].Trim();
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon < 1) return at + 1;
            var (name, value) = (line[..colon].Trim(), line[(colon + 1)..].Trim());
            if (value.Length == 0 || !HeaderName().IsMatch(name)) return at + 1;
            read[name] = value;
        }
        return 0;
    }

    /// <summary>What the draft sends: <c>{url, allow_private?, headers?}</c> or <c>{file, allow_private?}</c>; null to keep what is stored.</summary>
    public JsonObject? Body()
    {
        if (Mode == AdminTvAddressMode.Keep) return null;
        var value = Value.Trim();
        // A file is not fetched, so it has no headers; the streams it lists may still be on a private network.
        var body = new JsonObject { [Mode == AdminTvAddressMode.File ? "file" : "url"] = value };
        if (AllowPrivate) body["allow_private"] = true;
        if (Mode == AdminTvAddressMode.File) return body;
        ParseHeaders(Headers, out var headers);
        if (headers.Count == 0) return body;
        var sent = new JsonObject();
        foreach (var (name, header) in headers) sent[name] = header;
        body["headers"] = sent;
        return body;
    }

    /// <summary>The source already read from the file this names. A web address is asked of the server, which alone has the stored ones.</summary>
    public T? SameFile<T>(IEnumerable<T> sources) where T : AdminTvAnySource
    {
        var file = Value.Trim();
        if (file.StartsWith("./", StringComparison.Ordinal)) file = file[2..];
        return Mode == AdminTvAddressMode.File && file.Length > 0 ? sources.FirstOrDefault(source => source.AddressFile == file) : null;
    }

    // --- In words ---------------------------------------------------------------

    /// <summary>What is wrong with the address itself, for the line under its field.</summary>
    public string? ProblemText(AdminTvAddressProblem? problem) => problem?.Fault switch
    {
        AdminTvAddressFault.Empty => Text.T(Mode == AdminTvAddressMode.File ? "live.address.fileRequired" : "live.address.required"),
        AdminTvAddressFault.NotWeb => Text.T("live.address.notWeb"),
        AdminTvAddressFault.Malformed => Text.T("live.address.malformed"),
        AdminTvAddressFault.UserInfo => Text.T("live.address.userInfo"),
        AdminTvAddressFault.FilePath => Text.T("live.address.filePath"),
        _ => null,
    };

    /// <summary>What is wrong with the request headers, for the line under theirs.</summary>
    public static string? HeadersProblemText(AdminTvAddressProblem? problem) => problem is { Fault: AdminTvAddressFault.HeaderLine } wrong
        ? Text.T("live.address.headerLine", ("line", Text.Digits(wrong.Line))) : null;

    public string FieldLabel(AdminTvAddressKind of) => Text.T(Mode == AdminTvAddressMode.File ? "live.address.fileName"
        : of == AdminTvAddressKind.Tuner ? "live.address.tunerAddress" : "live.address.webAddress");

    /// <summary>The example in the empty field, the same in every language.</summary>
    public string Example(AdminTvAddressKind of) => Mode != AdminTvAddressMode.File ? "https://" : of == AdminTvAddressKind.Guide ? "lists/guide.xml" : "lists/home.m3u";

    public const string HeadersExample = "User-Agent: Example/1.0";

    /// <param name="settings">Null until they are read. Settings that name no folder are of a server without one.</param>
    public string Help(AdminTvAddressKind of, AdminTvSourcesSettings? settings)
    {
        var guide = of == AdminTvAddressKind.Guide;
        if (Mode == AdminTvAddressMode.File)
            return !string.IsNullOrEmpty(settings?.ImportDir)
                ? Text.T(guide ? "live.address.fileHelpInGuide" : "live.address.fileHelpInPlaylist", ("folder", Text.Path(settings.ImportDir)))
                : Text.T(settings != null ? "live.address.noFolder" : guide ? "live.address.fileHelpGuide" : "live.address.fileHelpPlaylist");
        return Text.T(of == AdminTvAddressKind.Tuner ? "live.address.tunerHelp" : guide ? "live.address.webHelpGuide" : "live.address.webHelpPlaylist");
    }

    public static string HeadersHelp(AdminTvAddressKind of) => Text.T(of == AdminTvAddressKind.Playlist ? "live.address.headersHelpPlaylist" : "live.address.headersHelp");

    /// <summary>A file can be named, too: a tuner has an address of its own kind only.</summary>
    public static bool OffersFile(AdminTvAddressKind of) => of != AdminTvAddressKind.Tuner;

    /// <summary>Whether the private-network switch is asked. The streams a playlist file lists may be on one; a guide file is only read.</summary>
    public bool OffersPrivate(AdminTvAddressKind of) => of == AdminTvAddressKind.Playlist || of == AdminTvAddressKind.Guide && Mode == AdminTvAddressMode.Url;

    public bool OffersHeaders(AdminTvAddressKind of) => of != AdminTvAddressKind.Tuner && Mode == AdminTvAddressMode.Url;

    /// <summary>What stands for the stored address where the field keeps it, when it is neither a file nor a host.</summary>
    public static string StoredText(AdminTvAddressKind of, bool stored) => Text.T(!stored ? "live.address.notSet" : OffersFile(of) ? "live.address.isSetEither" : "live.address.isSet");

    // --- The server's refusal ------------------------------------------------------

    /// <summary>Whether the server's name of a refused field is one the address field answers for.</summary>
    public static bool IsAddressField(string field) => AddressField().IsMatch(field);

    /// <summary>
    /// The server's refusal of where a source is read from, by the field it names, in the page's words. Of an address that was sent, the server
    /// judges what it can without looking the name up: an IP address it may not go to, or an address it cannot use.
    /// </summary>
    public string? RefusalText(IReadOnlyDictionary<string, string> refusals, AdminTvAddressKind of)
    {
        var refused = refusals.FirstOrDefault(pair => IsAddressField(pair.Key));
        if (refused.Key == null) return null;
        if (!UrlField().IsMatch(refused.Key)) return refused.Value;
        var isIp = Uri.TryCreate(Value.Trim(), UriKind.Absolute, out var uri) && uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        return Text.T(!isIp ? "live.address.malformed" : of == AdminTvAddressKind.Tuner ? "live.address.notATuner" : "live.failure.blockedAddress");
    }

    // The text of a record would show the address.
    public override string ToString() => nameof(AdminTvAddressDraft) + " " + Mode;

    [GeneratedRegex(@"^https?://[^\s/]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WebAddress();
    [GeneratedRegex(@"^https?://[^/?#]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Credentials();
    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderName();
    [GeneratedRegex(@"^(playlist|tuner)(\.|$)|^(url|file|headers|allow_private)$", RegexOptions.CultureInvariant)]
    private static partial Regex AddressField();
    [GeneratedRegex(@"(^|\.)(url|base_url)$", RegexOptions.CultureInvariant)]
    private static partial Regex UrlField();
}
