using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Official 6fe738191: Add a Mac (#6077, addMacAddresses.test.ts) and transcode-node path mappings (#6078, nodePathMappingDrafts.ts). Synthetic values only.</summary>
public sealed class AdminNodesMacPairingTests
{
    private static AdminNodePairingConnections Connections() => new()
    {
        Endpoints = [new AdminNodePairingEndpoint { Kind = "provider", Provider = "tailscale", Url = "https://silo.tail1234.ts.net" }],
        LocalRoute = new AdminNodePairingLocalRoute { SpkiSha256 = "pin=", Url = "http://192.168.1.20:8090" },
    };
    private static Uri U(string url) => new(url);

    [Fact]
    public void AddTranscodeNodeKindsAndDownloadReadTheOfficialEnglish()
    {
        static string T(string key) => AdminPlaybackAdministrationText.T("web.admin.nodes." + key);
        Assert.Equal("How the node runs", T("addTranscode.kindLabel"));
        Assert.Equal("Silo container", T("addTranscode.container"));
        Assert.Equal("Another machine runs the Silo Docker image as a transcode node. You enter its address.", T("addTranscode.containerHint"));
        Assert.Equal("Mac with Apple silicon", T("addTranscode.mac"));
        Assert.Equal("The Silo Node app pairs the Mac with this server, and the Mac converts video with its own hardware.", T("addTranscode.macHint"));
        Assert.Equal("Download Silo Node", T("addMac.downloadApp"));
    }

    // ---- addMacAddresses.test.ts ----

    [Fact]
    public void PinsDirectAddressesOnly()
    {
        var c = Connections();
        Assert.Equal("pin=", AdminNodeMacAddresses.PinFor(U("http://192.168.1.20:8090"), AdminNodeMacConnection.Local, c));
        Assert.Equal("pin=", AdminNodeMacAddresses.PinFor(U("http://10.0.0.5:8090"), AdminNodeMacConnection.Local, c));
        Assert.Equal("pin=", AdminNodeMacAddresses.PinFor(U("https://192.168.1.20:8090"), AdminNodeMacConnection.Local, c));
        Assert.Null(AdminNodeMacAddresses.PinFor(U("https://192.168.1.20"), AdminNodeMacConnection.Local, c));
        Assert.Null(AdminNodeMacAddresses.PinFor(U("https://silo.example.com"), AdminNodeMacConnection.Local, c));
        Assert.Null(AdminNodeMacAddresses.PinFor(U("https://silo.tail1234.ts.net"), AdminNodeMacConnection.Tailscale, c));
    }
    [Fact]
    public void PinsACustomAddressOnlyWhenItIsTheLocalAddress()
    {
        var c = Connections();
        Assert.Equal("pin=", AdminNodeMacAddresses.PinFor(U("http://192.168.1.20:8090"), AdminNodeMacConnection.Custom, c));
        Assert.Null(AdminNodeMacAddresses.PinFor(U("http://proxy.home.example"), AdminNodeMacConnection.Custom, c));
        Assert.Null(AdminNodeMacAddresses.PinFor(U("http://192.168.1.20"), AdminNodeMacConnection.Custom, c));
        Assert.Null(AdminNodeMacAddresses.PinFor(U("http://192.168.1.20:8090"), AdminNodeMacConnection.Local, null));
        Assert.Null(AdminNodeMacAddresses.PinFor(null, AdminNodeMacConnection.Local, c));
    }
    [Fact]
    public void StartsFromTheAddressEachConnectionNeeds()
    {
        var c = Connections();
        Assert.Equal("http://192.168.1.20:8090", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Local, c, "https://silo.example.com"));
        Assert.Equal("https://silo.tail1234.ts.net", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Tailscale, c, "http://192.168.1.20:8090"));
        Assert.Equal("", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Local, null, "https://silo.example.com"));
        Assert.Equal("http://192.168.1.20:8090", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Local, null, "http://192.168.1.20:8090"));
        // The signed-in server stands in for the page's origin: its origin only, without a path or a trailing slash.
        Assert.Equal("https://silo.example.com", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Custom, null, "https://silo.example.com/"));
        Assert.Equal("http://100.100.1.2:8090", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Tailscale, null, "http://100.100.1.2:8090/web"));
        Assert.Equal("", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Tailscale, null, "http://192.168.1.20:8090"));
        Assert.Equal("", AdminNodeMacAddresses.DefaultServerAddress(AdminNodeMacConnection.Custom, null, null));
    }
    [Theory]
    [InlineData("192.168.1.2")] [InlineData("10.1.2.3")] [InlineData("172.20.0.1")] [InlineData("100.101.102.103")] [InlineData("mac.local")] [InlineData("silo.tail1.ts.net")] [InlineData("[fd00::1]")] [InlineData("localhost")] [InlineData("127.0.0.1")]
    public void PrivateHosts(string host) => Assert.True(AdminNodeMacAddresses.IsPrivateHost(host));
    [Theory]
    [InlineData("8.8.8.8")] [InlineData("172.32.0.1")] [InlineData("100.128.0.1")] [InlineData("silo.example.com")] [InlineData("fdroid.example.com")]
    public void PublicHosts(string host) => Assert.False(AdminNodeMacAddresses.IsPrivateHost(host));
    [Theory]
    [InlineData("http://192.168.1.20:8090", "http://192.168.1.20:8090")]
    [InlineData("  https://silo.example.com/  ", "https://silo.example.com")]
    [InlineData("https://silo.example.com:443/silo/", "https://silo.example.com/silo")]
    [InlineData("HTTP://Mac-Mini.Example:8100", "http://mac-mini.example:8100")]
    public void AddressesAreSentWithoutTheirTrailingSlash(string typed, string sent) => Assert.Equal(sent, AdminNodeMacAddresses.Normalize(AdminNodeMacAddresses.ParseUrl(typed)!));
    [Theory]
    [InlineData("")] [InlineData("mac-mini.example:8100")] [InlineData("ftp://silo.example.com")] [InlineData("not a url")] [InlineData("C:\\silo")]
    public void OnlyHttpAndHttpsAddressesParse(string typed) => Assert.Null(AdminNodeMacAddresses.ParseUrl(typed));

    // ---- the form: Create pairing's rules and the body it sends ----

    [Fact]
    public void CreateWaitsForTheConnectionsDocumentANameAndAnAddress()
    {
        var form = new AdminNodeMacPairingForm { SignedIn = "https://silo.example.com" };
        Assert.Equal("", form.ServerAddress); Assert.False(form.CanCreate); // Local, nothing read yet, the signed-in server is public.
        form.Connections = Connections(); Assert.False(form.CanCreate); // Read but not yet known to have loaded.
        form.ConnectionsLoaded = true; Assert.Equal("http://192.168.1.20:8090", form.ServerAddress); Assert.True(form.CanCreate);
        Assert.False(form.PublicAddress); Assert.False(form.Unencrypted); // Pinned: TLS whatever the scheme.
        form.Name = "   "; Assert.False(form.CanCreate); form.Name = "Studio Mac";
        form.Address = "not a url"; Assert.False(form.CanCreate); form.Address = "http://silo.example.com:8090";
        Assert.True(form.PublicAddress); Assert.Equal("pin=", form.Pin); Assert.False(form.Unencrypted);
        form.Choose(AdminNodeMacConnection.Custom); Assert.Null(form.Address); Assert.Equal("https://silo.example.com", form.ServerAddress);
        Assert.False(form.CanCreate); // Custom needs the Mac's address.
        form.Address = "http://proxy.home.example"; Assert.True(form.Unencrypted); Assert.Null(form.Pin);
        form.MacAddress = "http://mac-mini.example:8100/"; Assert.True(form.CanCreate);
        var body = form.Body("rack-a");
        Assert.Equal(new[] { "name", "group", "core_url", "pinned_url" }, body.Keys.ToArray());
        Assert.Equal("Studio Mac", body["name"]); Assert.Equal("rack-a", body["group"]); Assert.Equal("http://proxy.home.example", body["core_url"]); Assert.Equal("http://mac-mini.example:8100", body["pinned_url"]);
    }
    [Fact]
    public void LocalAndTailscaleBodiesCarryThePinOnlyWhereItApplies()
    {
        var form = new AdminNodeMacPairingForm { Connections = Connections(), ConnectionsLoaded = true, SignedIn = "https://silo.example.com" };
        var local = form.Body("");
        Assert.Equal(new[] { "name", "core_url", "spki_sha256" }, local.Keys.ToArray()); Assert.Equal("Mac", local["name"]); Assert.Equal("pin=", local["spki_sha256"]);
        form.Choose(AdminNodeMacConnection.Tailscale);
        var tailnet = form.Body(null);
        Assert.Equal("https://silo.tail1234.ts.net", tailnet["core_url"]); Assert.False(tailnet.ContainsKey("spki_sha256")); Assert.False(tailnet.ContainsKey("pinned_url"));
        form.MacAddress = "http://mac.invalid"; Assert.False(form.Body(null).ContainsKey("pinned_url"));
    }

    // ---- the pairing session: one create, the status poll, cancel, and nothing after close ----

    private const string Created = "{\"id\":\"pair-1\",\"state\":\"pending\",\"name\":\"Studio Mac\",\"core_url\":\"http://192.168.1.20:8090\",\"address_mode\":\"automatic\",\"binary_sha256\":\"00\",\"expires_at\":\"2026-12-10T12:00:00Z\",\"command\":\"synthetic-command\",\"pairing_text\":\"synthetic-pairing-text\"}";
    private static string Pairing(string state, string extra = "") => "{\"id\":\"pair-1\",\"state\":\"" + state + "\",\"name\":\"Studio Mac\",\"core_url\":\"http://192.168.1.20:8090\",\"address_mode\":\"automatic\",\"binary_sha256\":\"00\",\"expires_at\":\"2026-12-10T12:00:00Z\"" + extra + "}";
    private static AdminNodeMacPairingForm Ready() => new() { Name = "Studio Mac", Connections = new() { LocalRoute = new() { Url = "http://192.168.1.20:8090", SpkiSha256 = "pin=" } }, ConnectionsLoaded = true };

    [Fact]
    public async Task CreatesOncePollsUntilConfirmedAndReloadsTheNodes()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var states = new Queue<string>(["pending", "redeemed", "failed", "confirmed"]); var polls = 0;
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Post) return Task.FromResult(AdminMonitorKit.Json(Created, HttpStatusCode.Created));
            Interlocked.Increment(ref polls);
            lock (states) return Task.FromResult(AdminMonitorKit.Json(Pairing(states.Count > 1 ? states.Dequeue() : states.Peek(), ",\"failure\":\"no_videotoolbox\"")));
        };
        using var session = new AdminNodeMacPairingSession(new AdminPlaybackAdministrationApi(kit.Client), owner, TimeSpan.FromMilliseconds(20));
        var nodesChanged = 0; session.NodesChanged += () => Interlocked.Increment(ref nodesChanged);
        string? command = null, text = null; var seen = new List<string>(); session.Changed += () => { lock (seen) if (session.Pairing is { } p) seen.Add(p.State); };
        Assert.True(await session.CreateAsync(Ready(), "rack-a", created => { command = created.Command; text = created.PairingText; }));
        Assert.Equal("synthetic-command", command); Assert.Equal("synthetic-pairing-text", text);
        Assert.False(await session.CreateAsync(Ready(), "rack-a", _ => throw new InvalidOperationException("never twice")));
        for (var i = 0; i < 200 && session.Pairing?.State != "confirmed"; i++) await Task.Delay(20);
        Assert.Equal("confirmed", session.Pairing!.State); Assert.False(session.IsOpen);
        var after = polls; await Task.Delay(150); Assert.Equal(after, polls); // A closed pairing is no longer read.
        lock (seen) { Assert.Contains("redeemed", seen); Assert.Contains("failed", seen); }
        Assert.True(nodesChanged >= 2); // Once after the create, once when confirmed.
        Assert.Equal(1, kit.Http.Requests.Count(line => line.StartsWith("POST /api/v2/admin/node-pairings")));
        using var sent = JsonDocument.Parse(kit.Http.Bodies.First(body => body.Contains("core_url")));
        Assert.Equal(new[] { "name", "group", "core_url", "spki_sha256" }, sent.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("Studio Mac is ready and converts video with VideoToolbox.", AdminNodeMacStatus.For(session.Pairing, session.Name!).Text);
    }
    [Fact]
    public async Task ClosingStopsThePollAndAnAnswerAfterCloseRevealsNothing()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var hold = new TaskCompletionSource();
        kit.Http.Respond = async (request, ct) => { if (request.Method == HttpMethod.Post) { await hold.Task.WaitAsync(ct); return AdminMonitorKit.Json(Created, HttpStatusCode.Created); } return AdminMonitorKit.Json(Pairing("pending")); };
        var session = new AdminNodeMacPairingSession(new AdminPlaybackAdministrationApi(kit.Client), owner, TimeSpan.FromMilliseconds(20));
        var revealed = false; var create = session.CreateAsync(Ready(), null, _ => revealed = true);
        await Task.Delay(50); session.Dispose(); hold.TrySetResult();
        Assert.False(await create); Assert.False(revealed); Assert.False(session.Created);
        await Task.Delay(100); Assert.DoesNotContain(kit.Http.Requests, line => line.StartsWith("GET /api/v2/admin/node-pairings"));

        using var open = new AdminNodeMacPairingSession(new AdminPlaybackAdministrationApi(kit.Client), owner, TimeSpan.FromMilliseconds(20));
        Assert.True(await open.CreateAsync(Ready(), null, _ => { }));
        for (var i = 0; i < 100 && !kit.Http.Requests.Any(line => line.StartsWith("GET /api/v2/admin/node-pairings/pair-1")); i++) await Task.Delay(20);
        open.Dispose(); await Task.Delay(60); var count = kit.Http.Requests.Count; await Task.Delay(150);
        Assert.Equal(count, kit.Http.Requests.Count); // Nothing is read after the dialog closed.
    }
    [Fact]
    public async Task SignOutStopsThePoll()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(request.Method == HttpMethod.Post ? AdminMonitorKit.Json(Created, HttpStatusCode.Created) : AdminMonitorKit.Json(Pairing("pending")));
        using var session = new AdminNodeMacPairingSession(new AdminPlaybackAdministrationApi(kit.Client), owner, TimeSpan.FromMilliseconds(20));
        Assert.True(await session.CreateAsync(Ready(), null, _ => { }));
        await Task.Delay(100); kit.SetRole("user"); await Task.Delay(60); var count = kit.Http.Requests.Count; await Task.Delay(150);
        Assert.Equal(count, kit.Http.Requests.Count);
    }
    [Fact]
    public async Task CancelPairingSendsOneDeleteAndReadsTheOutcome()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var revoked = false;
        kit.Http.Respond = (request, _) => Task.FromResult(request.Method == HttpMethod.Post ? AdminMonitorKit.Json(Created, HttpStatusCode.Created)
            : request.Method == HttpMethod.Delete ? Revoke() : AdminMonitorKit.Json(Pairing(revoked ? "revoked" : "pending")));
        HttpResponseMessage Revoke() { revoked = true; return new HttpResponseMessage(HttpStatusCode.NoContent); }
        using var session = new AdminNodeMacPairingSession(new AdminPlaybackAdministrationApi(kit.Client), owner, TimeSpan.FromSeconds(30));
        Assert.True(await session.CreateAsync(Ready(), null, _ => { }));
        await session.RevokeAsync();
        Assert.Equal("revoked", session.Pairing!.State); Assert.False(session.IsOpen); Assert.Null(session.RevokeError);
        Assert.Single(kit.Http.Requests, line => line == "DELETE /api/v2/admin/node-pairings/pair-1");
        Assert.Equal("This pairing was cancelled.", AdminNodeMacStatus.For(session.Pairing, "Studio Mac").Text);
    }
    [Theory]
    [InlineData(404)] [InlineData(405)] [InlineData(501)] [InlineData(422)]
    public async Task ARefusedCreateShowsTheServersReasonAndRevealsNothing(int status)
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"type\":\"about:blank\",\"status\":" + status + ",\"title\":\"Refused\",\"detail\":\"Synthetic refusal.\"}", (HttpStatusCode)status));
        using var session = new AdminNodeMacPairingSession(new AdminPlaybackAdministrationApi(kit.Client), owner);
        var revealed = false;
        Assert.False(await session.CreateAsync(Ready(), null, _ => revealed = true));
        Assert.False(revealed); Assert.False(session.Created); Assert.Equal("Synthetic refusal.", session.CreateError);
        Assert.Single(kit.Http.Requests); // Never retried.
    }
    [Fact]
    public void StatusLinesFollowTheOfficialWording()
    {
        AdminNodePairing P(string state, string? failure = null) => new() { Id = "pair-1", State = state, Name = "Mac", Failure = failure };
        Assert.Equal((AdminNodeMacStatusKind.Waiting, "Waiting for the Mac…"), (AdminNodeMacStatus.For(null, "Mac").Kind, AdminNodeMacStatus.For(null, "Mac").Text));
        Assert.Equal("The Mac is installing. The server is checking it can reach it…", AdminNodeMacStatus.For(P("redeemed"), "Mac").Text);
        Assert.Equal("This pairing expired. Start again.", AdminNodeMacStatus.For(P("expired"), "Mac").Text);
        var failed = AdminNodeMacStatus.For(P("failed", "address_taken"), "Mac");
        Assert.Equal("Another node already uses the Mac's address.", failed.Text); Assert.Equal("The Mac keeps trying until this pairing expires.", failed.Detail);
        Assert.Equal("Something else answers at the Mac's address. Check the port, or use custom addresses.", AdminNodeMacStatus.FailureText("not_this_node"));
        Assert.Equal("The Mac reported an address outside your network or Tailscale. Use custom addresses.", AdminNodeMacStatus.FailureText("address_not_allowed"));
        Assert.Equal("The Mac's FFmpeg didn't pass the VideoToolbox check. See the node's log on the Mac.", AdminNodeMacStatus.FailureText("no_videotoolbox"));
        Assert.Equal("The server reached the Mac but couldn't read what it can do.", AdminNodeMacStatus.FailureText("capabilities_unreadable"));
        Assert.StartsWith("The server can't reach the Mac.", AdminNodeMacStatus.FailureText("unreachable"));
        Assert.StartsWith("The server can't reach the Mac.", AdminNodeMacStatus.FailureText("something_new"));
        Assert.True(P("failed").IsOpen && P("pending").IsOpen && P("redeemed").IsOpen && !P("confirmed").IsOpen && !P("expired").IsOpen && !P("revoked").IsOpen);
    }

    // ---- capabilities and node rows from an older and a current server ----

    [Fact]
    public async Task NewCapabilitiesAndRowMembersAreOptional()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"mac_pairing\":true,\"path_mappings\":true}"));
        var current = await new AdminPlaybackAdministrationApi(kit.Client).CapabilitiesAsync(owner, default); Assert.True(current.MacPairing && current.PathMappings);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"node_keys\":true}"));
        var older = await new AdminPlaybackAdministrationApi(kit.Client).CapabilitiesAsync(owner, default); Assert.False(older.MacPairing || older.PathMappings);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"items\":[{\"id\":\"n1\",\"name\":\"Mac\",\"type\":\"transcode\",\"url\":\"http://mac.invalid:8100\",\"config_etag\":\"\\\"one\\\"\",\"source_access\":\"local\",\"path_mappings\":[{\"server_path\":\"/mnt/media\",\"node_path\":\"/Volumes/media\"},{\"server_path\":\"/mnt/tv\",\"node_path\":\"/Volumes/tv\"}],\"last_stats\":{\"path_mappings\":{\"count\":2,\"missing\":[1],\"denied\":[0,7],\"fingerprint\":\"f\"}}},{\"id\":\"n2\",\"name\":\"Old\",\"type\":\"transcode\",\"url\":\"http://old.invalid\",\"config_etag\":\"\\\"one\\\"\"}]}"));
        var window = await new AdminPlaybackAdministrationApi(kit.Client).ListNodesAsync(owner, default);
        var mac = window.Items[0]; var old = window.Items[1];
        Assert.Equal(new[] { "/Volumes/tv" }, AdminPlaybackNodePresentation.MissingFolders(mac).ToArray()); Assert.Equal(new[] { "/Volumes/media" }, AdminPlaybackNodePresentation.DeniedFolders(mac).ToArray());
        Assert.Null(old.PathMappings); Assert.Empty(AdminPlaybackNodePresentation.MissingFolders(old)); Assert.Empty(AdminPlaybackNodePresentation.DeniedFolders(old));
        mac.SourceAccess = "core"; Assert.Empty(AdminPlaybackNodePresentation.MissingFolders(mac)); Assert.Empty(AdminPlaybackNodePresentation.DeniedFolders(mac));
    }
    [Fact]
    public void FolderLinesCountInTheOfficialPluralForms()
    {
        Assert.Equal("Library folder missing on this node:", AdminPlaybackAdministrationText.T("web.admin.nodes.missingFolders.line", new { count = 1 }));
        Assert.Equal("3 library folders missing on this node:", AdminPlaybackAdministrationText.T("web.admin.nodes.missingFolders.line", new { count = 3 }));
        Assert.Equal("Library folder this node may not read:", AdminPlaybackAdministrationText.T("web.admin.nodes.deniedFolders.line", new { count = 1 }));
        Assert.Equal("2 library folders this node may not read:", AdminPlaybackAdministrationText.T("web.admin.nodes.deniedFolders.line", new { count = 2 }));
        Assert.Equal("Remove folder 2", AdminPlaybackAdministrationText.T("web.admin.nodes.form.pathMappings.removeAria", new { index = 2 }));
    }

    // ---- nodePathMappingDrafts.ts and the editor's request bodies ----

    private static AdminNodePathMappingDraft Row(string server, string node) => new() { ServerPath = server, NodePath = node };
    [Theory]
    [InlineData("", "", false)] [InlineData("  ", " ", false)] [InlineData("/mnt/media", "/Volumes/media", false)] [InlineData(" /mnt/media ", "/Volumes/media/", false)]
    [InlineData("/mnt/media", "", true)] [InlineData("", "/Volumes/media", true)] [InlineData("mnt/media", "/Volumes/media", true)] [InlineData("/mnt/media", "Volumes", true)]
    [InlineData("/", "/Volumes/media", true)] [InlineData("/mnt/media", " / ", true)]
    public void IncompleteRows(string server, string node, bool incomplete) => Assert.Equal(incomplete, Row(server, node).IsIncomplete);
    [Fact]
    public void RowsAreSentTrimmedWithoutBlankRows()
    {
        var sent = AdminNodePathMappingDraft.ToSend([Row(" /mnt/media ", " /Volumes/media "), Row("", " "), Row("/mnt/tv", "")]);
        Assert.Equal(2, sent.Length); Assert.Equal(("/mnt/media", "/Volumes/media"), (sent[0].ServerPath, sent[0].NodePath)); Assert.Equal(("/mnt/tv", ""), (sent[1].ServerPath, sent[1].NodePath));
        Assert.NotEqual(Row("", "").Id, Row("", "").Id);
    }
    private static AdminPlaybackNode Mac() => new()
    {
        Id = "n1", Name = "Mac", Type = "transcode", Url = "http://mac.invalid:8100", ConfigETag = "\"one\"", SourceAccess = "local",
        PathMappings = [new() { ServerPath = "/mnt/media", NodePath = "/Volumes/media" }],
    };
    [Fact]
    public void AnEditAlwaysSendsTheListAndEmptyRemovesIt()
    {
        var editor = new AdminPlaybackNodeEditor("transcode", Mac());
        var values = editor.Capture(true, true);
        var mappings = Assert.IsType<AdminPlaybackNodePathMapping[]>(values["path_mappings"]); Assert.Equal("/Volumes/media", Assert.Single(mappings).NodePath);
        editor.PathMappings.Clear(); Assert.Empty(Assert.IsType<AdminPlaybackNodePathMapping[]>(editor.Capture(true, true)["path_mappings"]));
    }
    [Fact]
    public void ACreateSendsMappingsOnlyWhenThereAreAny()
    {
        var editor = new AdminPlaybackNodeEditor("transcode", null) { Name = "Mac", Url = "http://mac.invalid:8100" };
        Assert.DoesNotContain("path_mappings", editor.Capture(true, true).Keys);
        editor.PathMappings.Add(Row("", "")); Assert.DoesNotContain("path_mappings", editor.Capture(true, true).Keys);
        editor.PathMappings.Add(Row("/mnt/media", "/Volumes/media")); Assert.Single(Assert.IsType<AdminPlaybackNodePathMapping[]>(editor.Capture(true, true)["path_mappings"]));
    }
    [Fact]
    public void WithoutTheCapabilityTheMemberIsNeverSent()
    {
        var editor = new AdminPlaybackNodeEditor("transcode", Mac());
        Assert.DoesNotContain("path_mappings", editor.Capture(true).Keys); Assert.DoesNotContain("path_mappings", editor.Capture(true, false).Keys);
        Assert.False(editor.ShowsPathMappings(false));
        var proxy = new AdminPlaybackNodeEditor("proxy", null) { Name = "Proxy", Url = "https://proxy.invalid" };
        proxy.PathMappings.Add(Row("/mnt/media", "/Volumes/media")); Assert.DoesNotContain("path_mappings", proxy.Capture(true, true).Keys); Assert.False(proxy.ShowsPathMappings(true));
    }
    [Fact]
    public void AVisibleHalfFilledRowBlocksSaveAndAHiddenOneIsLeftOut()
    {
        var editor = new AdminPlaybackNodeEditor("transcode", Mac());
        editor.PathMappings.Add(Row("/mnt/tv", ""));
        Assert.True(editor.PathMappingsIncomplete(true));
        Assert.Equal("Fill in both folders as full paths that start with /.", Assert.Throws<ArgumentException>(() => editor.Capture(true, true)).Message);
        editor.SourceAccess = "core";
        Assert.False(editor.ShowsPathMappings(true)); Assert.False(editor.PathMappingsIncomplete(true));
        var values = editor.Capture(true, true);
        Assert.Equal("core", values["source_access"]); Assert.Equal("/mnt/media", Assert.Single(Assert.IsType<AdminPlaybackNodePathMapping[]>(values["path_mappings"])).ServerPath);
        Assert.Equal(2, editor.PathMappings.Count); // The half-typed row stays in memory.
    }
    [Fact]
    public async Task TheBodiesCarryPathMappingsUnderTheOfficialNames()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (request, _) =>
        {
            var response = AdminMonitorKit.Json("{\"id\":\"n1\",\"name\":\"Mac\",\"type\":\"transcode\",\"url\":\"http://mac.invalid:8100\",\"config_etag\":\"\\\"two\\\"\"}");
            response.Headers.ETag = new("\"two\""); return Task.FromResult(response);
        };
        var editor = new AdminPlaybackNodeEditor("transcode", Mac());
        await new AdminPlaybackAdministrationApi(kit.Client).UpdateNodeAsync(owner, Mac(), editor.Capture(true, true), default);
        using var body = JsonDocument.Parse(kit.Http.Bodies.Last());
        var row = Assert.Single(body.RootElement.GetProperty("path_mappings").EnumerateArray().ToArray());
        Assert.Equal("/mnt/media", row.GetProperty("server_path").GetString()); Assert.Equal("/Volumes/media", row.GetProperty("node_path").GetString());
    }
    [Fact]
    public async Task TheControllerSendsNoPathMappingsToAServerWithoutTheCapability()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/capabilities")
            ? AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"source_access\":true}")
            : AdminMonitorKit.Json("{\"items\":[{\"id\":\"n1\",\"name\":\"Mac\",\"type\":\"transcode\",\"url\":\"http://mac.invalid:8100\",\"config_etag\":\"\\\"one\\\"\"}]}"));
        using var controller = new AdminPlaybackNodesController(new AdminPlaybackAdministrationApi(kit.Client), authority);
        await controller.OpenAsync();
        var node = controller.State.Window.Items.Single();
        var writes = kit.Http.Requests.Count(line => !line.StartsWith("GET"));
        Assert.False(await controller.UpdateAsync(node, new Dictionary<string, object?> { ["path_mappings"] = Array.Empty<AdminPlaybackNodePathMapping>() }));
        Assert.Equal(writes, kit.Http.Requests.Count(line => !line.StartsWith("GET")));
    }
}
