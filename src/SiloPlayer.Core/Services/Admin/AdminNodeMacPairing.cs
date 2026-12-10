using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>How the server and the Mac reach each other in Admin > Nodes > Add a Mac (official #6077 <c>addMacAddresses.ts</c>).</summary>
public enum AdminNodeMacConnection { Local, Tailscale, Custom }

/// <summary>
/// Addresses for Add a Mac, official 6fe738191 <c>web/src/lib/addMacAddresses.ts</c>: which server address the Mac should use for each connection choice,
/// and when to pin the server's TLS key. Where the web falls back to the page's own origin, the desktop passes the server address it is signed in to.
/// </summary>
public static partial class AdminNodeMacAddresses
{
    [GeneratedRegex("^([0-9]+)\\.([0-9]+)\\.([0-9]+)\\.([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4();
    [GeneratedRegex("^100\\.([0-9]+)\\.", RegexOptions.CultureInvariant)]
    private static partial Regex Tailnet();

    /// <summary>Host names and addresses that stay on a home network or a tailnet.</summary>
    public static bool IsPrivateHost(string host)
    {
        var h = host.ToLowerInvariant();
        if (h.StartsWith('[')) h = h[1..];
        if (h.EndsWith(']')) h = h[..^1];
        if (h == "localhost" || h.EndsWith(".local", StringComparison.Ordinal) || h.EndsWith(".ts.net", StringComparison.Ordinal)) return true;
        var v4 = Ipv4().Match(h);
        if (v4.Success)
        {
            var a = Number(v4.Groups[1].Value); var b = Number(v4.Groups[2].Value);
            return a == 10 || a == 127 || a == 172 && b >= 16 && b <= 31 || a == 192 && b == 168 || a == 100 && b >= 64 && b <= 127;
        }
        // An IPv6 literal (its brackets stripped above) in fc00::/7; a name such as fdroid.example.com is not one.
        return h.Contains(':') && (h.StartsWith("fc", StringComparison.Ordinal) || h.StartsWith("fd", StringComparison.Ordinal));
    }

    private static double Number(string digits) => double.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

    private static bool IsTailnetHost(string host)
    {
        var v4 = Tailnet().Match(host);
        return host.ToLowerInvariant().EndsWith(".ts.net", StringComparison.Ordinal) || v4.Success && Number(v4.Groups[1].Value) is >= 64 and <= 127;
    }

    /// <summary>An absolute http or https URL, or null.</summary>
    public static Uri? ParseUrl(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0 || !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Host.Length == 0) return null;
        return url;
    }

    /// <summary>scheme://host[:port], the default port left out (the web's <c>URL.origin</c>).</summary>
    public static string Origin(Uri url) => url.Scheme + "://" + url.Host + (url.IsDefaultPort ? "" : ":" + url.Port.ToString(CultureInfo.InvariantCulture));

    /// <summary>The address as sent: the parsed URL with one trailing slash removed (the web's <c>parsed.toString().replace(/\/$/, "")</c>).</summary>
    public static string Normalize(Uri url)
    {
        var text = url.AbsoluteUri;
        return text.EndsWith('/') ? text[..^1] : text;
    }

    /// <summary>The address the dialog starts from for each connection choice. <paramref name="signedIn"/> stands in for the web page's own origin.</summary>
    public static string DefaultServerAddress(AdminNodeMacConnection connection, AdminNodePairingConnections? connections, string? signedIn)
    {
        var page = ParseUrl(signedIn);
        if (connection == AdminNodeMacConnection.Tailscale)
        {
            var provider = connections?.Endpoints?.FirstOrDefault(endpoint => endpoint is { Kind: "provider", Provider: "tailscale" } && !string.IsNullOrEmpty(endpoint.Url));
            if (provider?.Url is { Length: > 0 } url) return url;
            return page != null && IsTailnetHost(page.Host) ? Origin(page) : "";
        }
        if (connection == AdminNodeMacConnection.Local)
        {
            if (connections?.LocalRoute?.Url is { Length: > 0 } local) return local;
            return page != null && IsPrivateHost(page.Host) ? Origin(page) : "";
        }
        return page == null ? "" : Origin(page);
    }

    /// <summary>
    /// The LAN TLS pin to send with an address, when the address reaches this server's API port directly: the configured local address's host and port, in either scheme
    /// (the listener answers TLS on the same port), or, for the Local network and Tailscale choices, any plain http address. A Custom address is meant for a reverse proxy,
    /// so it gets the pin only when it is the local address. A https address elsewhere is a reverse proxy or the Tailscale plugin, which present their own certificates.
    /// </summary>
    public static string? PinFor(Uri? address, AdminNodeMacConnection connection, AdminNodePairingConnections? connections)
    {
        var pin = connections?.LocalRoute?.SpkiSha256;
        if (address == null || string.IsNullOrEmpty(pin)) return null;
        var local = ParseUrl(connections?.LocalRoute?.Url);
        if (local != null && string.Equals(local.Host, address.Host, StringComparison.OrdinalIgnoreCase) && local.Port == address.Port) return pin;
        return connection != AdminNodeMacConnection.Custom && address.Scheme == "http" ? pin : null;
    }
}

/// <summary>The Add a Mac form (official #6077 AddMacDialog): what it shows and whether Create pairing is available, and the one body it sends.</summary>
public sealed class AdminNodeMacPairingForm
{
    public const int MaxName = 1024;
    public string Name { get; set; } = "Mac";
    public AdminNodeMacConnection Connection { get; private set; } = AdminNodeMacConnection.Local;
    /// <summary>The address the admin typed; null while the choice's default is shown.</summary>
    public string? Address { get; set; }
    public string MacAddress { get; set; } = "";
    public AdminNodePairingConnections? Connections { get; set; }
    /// <summary>True once the connections document has been read: it carries the TLS pin a direct address gets.</summary>
    public bool ConnectionsLoaded { get; set; }
    public string? SignedIn { get; set; }
    /// <summary>Choosing another connection returns the address to that choice's default.</summary>
    public void Choose(AdminNodeMacConnection connection) { Connection = connection; Address = null; }
    public string ServerAddress => Address ?? AdminNodeMacAddresses.DefaultServerAddress(Connection, ConnectionsLoaded ? Connections : null, SignedIn);
    public Uri? Parsed => AdminNodeMacAddresses.ParseUrl(ServerAddress);
    public string? Pin => AdminNodeMacAddresses.PinFor(Parsed, Connection, ConnectionsLoaded ? Connections : null);
    public bool PublicAddress => Parsed is { } parsed && !AdminNodeMacAddresses.IsPrivateHost(parsed.Host);
    public bool Unencrypted => Parsed is { Scheme: "http" } && Pin == null;
    public Uri? MacParsed => AdminNodeMacAddresses.ParseUrl(MacAddress);
    /// <summary>A pairing made without the connections document (while it loads or after it failed) would send the secret over plain HTTP, so it is required.</summary>
    public bool CanCreate => ConnectionsLoaded && Name.Trim().Length > 0 && Name.Trim().Length <= MaxName && Parsed != null && (Connection != AdminNodeMacConnection.Custom || MacParsed != null);
    /// <summary>The create body: name, the group the list is filtered to, core_url, and the pin and Mac address only when they apply.</summary>
    public IReadOnlyDictionary<string, object?> Body(string? group)
    {
        if (!CanCreate || Parsed is not { } parsed) throw new ArgumentException("The pairing is not complete.");
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = Name.Trim() };
        if (!string.IsNullOrEmpty(group)) body["group"] = group;
        body["core_url"] = AdminNodeMacAddresses.Normalize(parsed);
        if (Pin is { } pin) body["spki_sha256"] = pin;
        if (Connection == AdminNodeMacConnection.Custom && MacParsed is { } mac) body["pinned_url"] = AdminNodeMacAddresses.Normalize(mac);
        return body;
    }
    public override string ToString() => nameof(AdminNodeMacPairingForm);
}

/// <summary>One editable path mapping row (official #6078 <c>nodePathMappingDrafts.ts</c>).</summary>
public sealed class AdminNodePathMappingDraft
{
    private static int _next;
    public AdminNodePathMappingDraft(AdminPlaybackNodePathMapping? mapping = null)
    {
        Id = "node-path-mapping-" + Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture);
        ServerPath = mapping?.ServerPath ?? ""; NodePath = mapping?.NodePath ?? "";
    }
    public string Id { get; }
    public string ServerPath { get; set; }
    public string NodePath { get; set; }
    /// <summary>A row the server would refuse: a side left empty or not a full path. A blank row is not incomplete; it is dropped.</summary>
    public bool IsIncomplete
    {
        get
        {
            var server = ServerPath.Trim(); var node = NodePath.Trim();
            if (server.Length == 0 && node.Length == 0) return false;
            return !server.StartsWith('/') || !node.StartsWith('/') || server == "/" || node == "/";
        }
    }
    /// <summary>The rows to send: blank rows dropped, paths trimmed. The server stores them cleaned, so "/Volumes/media/" and "/Volumes/media" are one folder.</summary>
    public static AdminPlaybackNodePathMapping[] ToSend(IEnumerable<AdminNodePathMappingDraft> rows) => rows
        .Select(row => new AdminPlaybackNodePathMapping { ServerPath = row.ServerPath.Trim(), NodePath = row.NodePath.Trim() })
        .Where(row => row.ServerPath.Length > 0 || row.NodePath.Length > 0).ToArray();
    public override string ToString() => nameof(AdminNodePathMappingDraft);
}
