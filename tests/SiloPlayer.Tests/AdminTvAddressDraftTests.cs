using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminTvAddressDraftTests
{
    private static AdminTvAddressDraft Web(string value, string headers = "", bool allow = false) => new(AdminTvAddressMode.Url, value, allow, headers);
    private static AdminTvAddressDraft File(string value, bool allow = false) => new(AdminTvAddressMode.File, value, allow, "A: b");

    private static void Same(string expected, JsonObject? body) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), body), body?.ToJsonString());

    [Fact]
    public void NothingIsSentWhileTheStoredOneIsKept()
    {
        Assert.Null(AdminTvAddressDraft.Keep.Body());
        Assert.Null(AdminTvAddressDraft.Keep.Problem());
    }

    [Fact]
    public void AWebAddressIsSentWithItsSwitchAndHeadersAndAFileByItself()
    {
        // A WinUI text box ends its lines with a carriage return.
        Same("""{"url":"https://example.test/list","allow_private":true,"headers":{"User-Agent":"Silo","X-Token":"a:b"}}""",
            Web(" https://example.test/list ", "User-Agent: Silo\r\rX-Token: a:b", allow: true).Body());
        Same("""{"url":"https://example.test/list"}""", Web("https://example.test/list").Body());
        // A file has no request, so no headers; its streams can still be on a private network.
        Same("""{"file":"lists/home.txt","allow_private":true}""", File("lists/home.txt", allow: true).Body());
        Same("""{"file":"lists/home.txt"}""", File("lists/home.txt").Body());
    }

    [Theory]
    [InlineData("", "", AdminTvAddressFault.Empty, 0)]
    [InlineData("ftp://example.test/x", "", AdminTvAddressFault.NotWeb, 0)]
    [InlineData("example.test/x", "", AdminTvAddressFault.NotWeb, 0)]
    [InlineData("http://my host/x", "", AdminTvAddressFault.Malformed, 0)]
    [InlineData("http://name:secret@example.test/x", "", AdminTvAddressFault.UserInfo, 0)]
    [InlineData("http://example.test/x", "ok: 1\rbroken", AdminTvAddressFault.HeaderLine, 2)]
    [InlineData("http://example.test/x", "\n\nbad name: 1", AdminTvAddressFault.HeaderLine, 3)]
    [InlineData("http://example.test/x", "empty:", AdminTvAddressFault.HeaderLine, 1)]
    public void WhatIsWrongIsNamedBeforeAnythingIsSent(string value, string headers, AdminTvAddressFault fault, int line) =>
        Assert.Equal(new AdminTvAddressProblem(fault, line), Web(value, headers).Problem());

    [Theory]
    [InlineData("../etc/passwd", true)]
    [InlineData("lists\\..\\x", true)]
    [InlineData("/srv/list.txt", true)]
    [InlineData("lists/home..txt", false)]
    public void AFileStaysInsideTheImportFolder(string value, bool wrong) => Assert.Equal(wrong, File(value).Problem()?.Fault == AdminTvAddressFault.FilePath);

    [Fact]
    public void GoodAddressesPass()
    {
        Assert.Null(Web("http://192.0.2.10:5004/a?user=me@home").Problem());
        Assert.Null(Web("HTTPS://example.test").Problem());
        Assert.Null(File("lists/home.txt").Problem());
        Assert.Equal("Enter a file path.", File(" ").ProblemText(File(" ").Problem()));
        Assert.Equal("Line 2 must use the format Name: value.", AdminTvAddressDraft.HeadersProblemText(new(AdminTvAddressFault.HeaderLine, 2)));
    }

    [Fact]
    public void AnotherWayToNameItDropsWhatWasTyped()
    {
        var file = Web("https://example.test/list", "A: b", allow: true).By(AdminTvAddressMode.File);
        Assert.Equal(new AdminTvAddressDraft(AdminTvAddressMode.File, "", true, "A: b"), file);
        Assert.False(file.OffersHeaders(AdminTvAddressKind.Playlist));
        Assert.True(file.OffersPrivate(AdminTvAddressKind.Playlist));
        Assert.False(file.OffersPrivate(AdminTvAddressKind.Guide));
        Assert.False(AdminTvAddressDraft.OffersFile(AdminTvAddressKind.Tuner));
    }

    [Fact]
    public void ARefusalIsSaidByTheFieldAndTheHostThatWasSent()
    {
        static Dictionary<string, string> At(string field) => new() { [field] = "from the server" };
        const string blocked = "Address is blocked by server network policy. Enable Allow private network addresses if it\u2019s on your local network.";
        Assert.Equal(blocked, Web("http://192.168.1.50/x").RefusalText(At("playlist.url"), AdminTvAddressKind.Playlist));
        Assert.Equal(blocked, Web("http://[::1]/x").RefusalText(At("url"), AdminTvAddressKind.Guide));
        Assert.Equal("Enter the tuner\u2019s network address, such as http://192.168.1.50.", Web("http://8.8.8.8").RefusalText(At("tuner.base_url"), AdminTvAddressKind.Tuner));
        Assert.Equal("Invalid address. Check for typos or spaces.", Web("http://example.test").RefusalText(At("tuner.base_url"), AdminTvAddressKind.Tuner));
        Assert.Equal("from the server", Web("http://192.168.1.50/x").RefusalText(At("playlist.headers"), AdminTvAddressKind.Playlist));
        Assert.Null(Web("http://192.168.1.50/x").RefusalText(At("name"), AdminTvAddressKind.Playlist));
    }

    [Fact]
    public void TheHelpNamesTheImportFolderOrSaysThereIsNone()
    {
        var file = File("");
        Assert.Contains("/srv/tv on the server", file.Help(AdminTvAddressKind.Playlist, new() { ImportDir = "/srv/tv" }));
        Assert.StartsWith("No TV import folder is configured.", file.Help(AdminTvAddressKind.Guide, new()));
        // Not known yet.
        Assert.StartsWith("Place the XMLTV file in the server\u2019s TV import folder", file.Help(AdminTvAddressKind.Guide, null));
        Assert.Equal("Network address of the tuner, such as http://192.168.1.50.", Web("").Help(AdminTvAddressKind.Tuner, null));
    }

    [Fact]
    public void AFileAddedBeforeIsFoundByItsPath()
    {
        AdminTvSourceRecord[] added = [AdminTvSourcesServer.Record(("address_file", "lists/home.m3u"), ("address_origin", null))];
        Assert.Equal("s1", File("./lists/home.m3u").SameFile(added)?.Id);
        Assert.Null(File("lists/other.m3u").SameFile(added));
        Assert.Null(Web("lists/home.m3u").SameFile(added));
    }

    [Fact]
    public void AnAddressIsNeverPrinted() => Assert.DoesNotContain("secret", Web("http://example.test/secret").ToString());
}
