using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Tests;

public sealed class SidebarShortcutPinsTests
{
    private static PrimaryMenuItem Section(int library, string id, string label = "Row") => SidebarShortcutPins.Shortcut(library, "section", id, label);
    private static PrimaryMenuItem Collection(int library, string id, string label = "Set") => SidebarShortcutPins.Shortcut(library, "collection", id, label);

    [Fact]
    public void SidebarRowsAreTheSectionsAndCollectionsThatNameALibrary()
    {
        PrimaryMenuItem[] shortcuts =
        [
            new() { Type = "library", LibraryId = 1, Label = "Movies" },
            Collection(2, "c1"),
            new() { Type = "collection", CollectionId = "global", Label = "Global" },
            Section(1, "s1"),
        ];
        Assert.Equal(["2:c1", "1:s1"], SidebarShortcutPins.Rows(shortcuts).Select(item => $"{item.LibraryId}:{SidebarShortcutPins.TargetId(item)}"));
        Assert.True(SidebarShortcutPins.HasPinEntry([shortcuts[2]]));
        Assert.False(SidebarShortcutPins.HasPinEntry([shortcuts[0]]));
    }

    [Fact]
    public void LegacyPinsKeepTheirOrderAndSkipOnlyRowsThatCannotBeShortcuts()
    {
        var pins = SidebarShortcutPins.FromLegacy("""
            {"3":[{"type":"collection","id":"a","label":"Alpha"},{"type":"library","id":"x","label":"No"},
                  {"type":"section","id":"b","label":""},{"type":"section","id":7},{"type":"collection","id":"a","label":"Twice"},5],
             "nope":[{"type":"section","id":"c","label":"C"}],"4":7,"5":[{"type":"section","id":"d","label":"Delta"}]}
            """);
        Assert.Equal(["collection:3:a:Alpha", "section:3:b:b", "section:5:d:Delta"],
            pins.Select(pin => $"{pin.Type}:{pin.LibraryId}:{SidebarShortcutPins.TargetId(pin)}:{pin.Label}"));
        Assert.Empty(SidebarShortcutPins.FromLegacy("{broken"));
        Assert.Empty(SidebarShortcutPins.FromLegacy("[1]"));
        Assert.Empty(SidebarShortcutPins.FromLegacy(""));
        Assert.Equal(256, Section(1, "long", new string('a', 300)).Label!.Length);
    }

    [Fact]
    public void OneDestinationIsOneEntry()
    {
        var list = SidebarShortcutPins.With([Section(1, "a", "Old"), Collection(1, "b")], Section(1, "a", "New"), present: true);
        Assert.Equal(["New", "Set"], list.Select(item => item.Label));
        Assert.Equal(3, SidebarShortcutPins.With(list, Section(2, "a"), present: true).Count);
        Assert.Equal(["Set"], SidebarShortcutPins.With(list, Section(1, "a"), present: false).Select(item => item.Label));
        Assert.Equal(2, SidebarShortcutPins.With(list, Section(9, "a"), present: false).Count);
    }

    [Theory]
    [InlineData(true, 22, true)]
    [InlineData(false, 22, false)] // a server without atomic shortcut writes keeps ui.sidebar_pins
    [InlineData(true, 4, false)]   // and so does one before settings revision 5
    public async Task ShortcutPinsNeedRevisionFiveAndAtomicWrites(bool atomic, int revision, bool expected)
    {
        using var server = new Server { Atomic = atomic, Revision = revision, Items = [Section(1, "a")] };
        var service = server.Service(out _);
        Assert.False(service.UsesShortcutPins);
        await service.EnsureLoadedAsync();
        Assert.Equal(expected, service.UsesShortcutPins);
        Assert.Equal(expected, await service.ReadShortcutPinModeAsync());
        Assert.Equal(expected ? 1 : 0, service.PinShortcuts.Count);
        Assert.Equal(1, server.CapabilityReads);
    }

    [Theory]
    [InlineData(404, false)]
    [InlineData(500, null)]
    public async Task AnUnansweredCapabilityQuestionIsNotAnOlderServer(int status, bool? expected)
    {
        using var server = new Server { CapabilityStatus = status };
        var service = server.Service(out _);
        Assert.Equal(expected, await service.ReadShortcutPinModeAsync());
        server.CapabilityStatus = 200;
        Assert.True(await service.ReadShortcutPinModeAsync());
    }

    [Fact]
    public async Task APinIsWrittenAsOneItemAndShownBeforeTheAnswer()
    {
        using var server = new Server();
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var changes = 0;
        service.ShortcutsChanged += (_, _) => changes++;
        server.HoldWrites = true;
        var write = service.SetShortcutPresenceAsync(Collection(3, "c", "Favourites"), present: true);
        Assert.Equal("Favourites", Assert.Single(service.PinShortcuts).Label);
        Assert.Equal(1, changes);
        await server.Release();
        await write;
        Assert.Equal(2, changes);
        Assert.Equal("Favourites", Assert.Single(service.Shortcuts.Items).Label);
        var (method, path, profile, body) = Assert.Single(server.Writes);
        Assert.Equal("PUT /api/v2/settings/values/nav.shortcuts/item", $"{method} {path}");
        Assert.Equal("first", profile);
        Assert.Equal("""{"item":{"type":"collection","library_id":3,"collection_id":"c","label":"Favourites"},"present":true}""", body);

        server.HoldWrites = false;
        await service.SetShortcutPresenceAsync(Section(2, "s", "Recent"), present: true);
        await service.SetShortcutPresenceAsync(Section(2, "s", "Recent"), present: false);
        Assert.Equal("""{"item":{"type":"section","library_id":2,"section_id":"s","label":"Recent"},"present":false}""", server.Writes[^1].Body);
        Assert.Equal("Favourites", Assert.Single(service.PinShortcuts).Label);
    }

    [Fact]
    public async Task WritesGoInTheOrderAskedAndOnlyTheRefusedOneIsTakenBack()
    {
        using var server = new Server { Items = [Section(1, "kept", "Kept")] };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        server.HoldWrites = true;
        var first = service.SetShortcutPresenceAsync(Section(1, "refused", "Refused"), present: true);
        var second = service.SetShortcutPresenceAsync(Section(1, "next", "Next"), present: true);
        Assert.Equal(["Kept", "Refused", "Next"], service.PinShortcuts.Select(item => item.Label));
        await server.WaitForWrite(1);
        Assert.Single(server.Writes);
        await server.Release(HttpStatusCode.Conflict);
        await Assert.ThrowsAsync<ApiException>(() => first);
        Assert.Equal(["Kept", "Next"], service.PinShortcuts.Select(item => item.Label));
        await server.WaitForWrite(2);
        await server.Release();
        await second;
        Assert.Equal(["Kept", "Next"], service.PinShortcuts.Select(item => item.Label));
    }

    [Fact]
    public async Task AnotherProfileNeitherSeesNorSendsTheEarlierProfilesPins()
    {
        using var server = new Server { Items = [Section(1, "a", "First profile")] };
        var service = server.Service(out var client);
        await service.EnsureLoadedAsync();
        server.HoldWrites = true;
        var sent = service.SetShortcutPresenceAsync(Section(1, "sent"), present: true);
        var queued = service.SetShortcutPresenceAsync(Section(1, "queued"), present: true);
        await server.WaitForWrite(1);
        client.SetProfile("second");
        Assert.False(service.UsesShortcutPins);
        Assert.Empty(service.PinShortcuts);
        await server.Release();
        await sent;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Single(server.Writes);
        Assert.Empty(service.PinShortcuts);

        server.Items = [Section(1, "b", "Second profile")];
        await service.EnsureLoadedAsync();
        Assert.Equal("Second profile", Assert.Single(service.PinShortcuts).Label);
    }

    [Fact]
    public async Task AChangeMadeElsewhereIsReadOnceAndAnnouncedOnlyWhenItDiffers()
    {
        using var server = new Server { Items = [Section(1, "a", "A")] };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var changes = 0; var everything = 0;
        service.ShortcutsChanged += (_, _) => changes++;
        service.Changed += (_, _) => everything++;
        await service.RefreshShortcutsAsync();
        Assert.Equal(0, changes);
        server.Items = [Section(1, "a", "A"), Collection(1, "web", "From the web")];
        await service.RefreshShortcutsAsync();
        Assert.Equal(1, changes);
        Assert.Equal(0, everything); // pages that draw cards are not told to rebuild for a pin
        Assert.Equal(["A", "From the web"], service.PinShortcuts.Select(item => item.Label));
    }

    [Fact]
    public async Task DesktopOnlyPinsAreImportedOnceWhenTheSharedListHasNone()
    {
        using var server = new Server
        {
            Items = [new() { Type = "library", LibraryId = 1, Label = "Movies" }],
            Legacy = """{"1":[{"type":"section","id":"s","label":"Recent"}],"2":[{"type":"collection","id":"c","label":"Set"}]}""",
        };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var states = new List<bool>();
        await service.ImportLegacySidebarPinsAsync(null, states.Add);
        Assert.Equal([false, true], states);
        Assert.Equal(["Recent", "Set"], SidebarShortcutPins.Rows(service.PinShortcuts).Select(item => item.Label));
        Assert.Equal(2, server.Writes.Count);
        Assert.Equal(1, server.LegacyReads);

        await service.ImportLegacySidebarPinsAsync(true, states.Add);
        Assert.Equal(1, server.LegacyReads);
        Assert.Equal(2, server.Writes.Count);
    }

    [Fact]
    public async Task PinsAlreadyInTheSharedListStopTheImport()
    {
        using var server = new Server
        {
            Items = [new() { Type = "collection", CollectionId = "global", Label = "Global" }],
            Legacy = """{"1":[{"type":"section","id":"removed-on-the-web","label":"Old"}]}""",
        };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var states = new List<bool>();
        await service.ImportLegacySidebarPinsAsync(null, states.Add);
        Assert.Equal([true], states);
        Assert.Equal(0, server.LegacyReads);
        Assert.Empty(server.Writes);
    }

    [Fact]
    public async Task AnUnfinishedImportSendsOnlyWhatIsStillMissing()
    {
        using var server = new Server
        {
            Legacy = """{"1":[{"type":"section","id":"a","label":"A"},{"type":"section","id":"bad","label":"Bad"},{"type":"section","id":"c","label":"C"}]}""",
        };
        server.Refuse["bad"] = HttpStatusCode.UnprocessableEntity;
        server.Refuse["c"] = HttpStatusCode.Conflict;
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var states = new List<bool>();
        await service.ImportLegacySidebarPinsAsync(null, states.Add);
        Assert.Equal([false], states);
        Assert.Equal(["A"], service.PinShortcuts.Select(item => item.Label));

        server.Refuse.Remove("c");
        server.Writes.Clear();
        states.Clear();
        await service.ImportLegacySidebarPinsAsync(false, states.Add);
        Assert.Equal([false, true], states);
        Assert.Equal(2, server.Writes.Count); // the refused row again, and the one that had not arrived
        Assert.Equal(["A", "C"], service.PinShortcuts.Select(item => item.Label));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task AProfileWithoutDesktopPinsIsMarkedDone(string? legacy)
    {
        using var server = new Server { Legacy = legacy };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var states = new List<bool>();
        await service.ImportLegacySidebarPinsAsync(null, states.Add);
        Assert.Equal([true], states);
        Assert.Empty(server.Writes);
    }

    private sealed class Server : HttpMessageHandler
    {
        public bool Atomic = true, HoldWrites;
        public int Revision = 22, CapabilityStatus = 200, CapabilityReads, LegacyReads;
        /// <summary>The stored ui.sidebar_pins map; null answers 404, as a profile that never saved one.</summary>
        public string? Legacy = "";
        public List<PrimaryMenuItem> Items = [];
        public readonly Dictionary<string, HttpStatusCode> Refuse = [];
        public readonly List<(string Method, string Path, string Profile, string Body)> Writes = [];
        private readonly Queue<TaskCompletionSource<HttpStatusCode>> _held = new();
        private HttpClient? _http;

        public UICustomizationService Service(out SiloApiClient client)
        {
            _http = new HttpClient(this);
            client = new SiloApiClient(_http);
            client.SetBaseUrl("https://shortcut-pins.invalid");
            client.SetProfile("first");
            return new UICustomizationService(new SettingsApi(client));
        }

        public async Task WaitForWrite(int count)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                lock (_held) if (Writes.Count >= count && _held.Count > 0) return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Write {count} did not arrive.");
        }

        public async Task Release(HttpStatusCode status = HttpStatusCode.OK)
        {
            await WaitForWrite(1);
            lock (_held) _held.Dequeue().SetResult(status);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/settings/contract/capabilities")
            {
                CapabilityReads++;
                return CapabilityStatus != 200 ? new((HttpStatusCode)CapabilityStatus) : Json(new
                {
                    api_version = 1, manifest_revision = Revision, client_families = new[] { "desktop", "web" },
                    supports_batched_effective = true, supports_idempotent_writes = true, supports_atomic_shortcuts = Atomic,
                });
            }
            if (path == "/api/v2/settings/values/effective")
                return Json(new { items = new[] { new { key = "nav.shortcuts", value = Document(), source = "profile" } } });
            if (path == "/api/v2/settings/values/ui.sidebar_pins")
            {
                LegacyReads++;
                if (Legacy == null) return new(HttpStatusCode.NotFound);
                return Json(new { key = "ui.sidebar_pins", value = Legacy.Length == 0 ? null : (object)JsonSerializer.Deserialize<JsonElement>(Legacy) });
            }
            if (path == "/api/v2/settings/values/nav.shortcuts/item")
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                var item = JsonDocument.Parse(body).RootElement.GetProperty("item");
                var profile = request.Headers.GetValues("X-Profile-Id").Single();
                TaskCompletionSource<HttpStatusCode>? held = null;
                lock (_held)
                {
                    Writes.Add((request.Method.Method, path, profile, body));
                    if (HoldWrites) _held.Enqueue(held = new(TaskCreationOptions.RunContinuationsAsynchronously));
                }
                var id = item.TryGetProperty("section_id", out var section) ? section.GetString()! : item.GetProperty("collection_id").GetString()!;
                var status = held != null ? await held.Task : Refuse.GetValueOrDefault(id, HttpStatusCode.OK);
                if (status != HttpStatusCode.OK) return new(status);
                Items = SidebarShortcutPins.With(Items, JsonSerializer.Deserialize<PrimaryMenuItem>(item.GetRawText())!,
                    JsonDocument.Parse(body).RootElement.GetProperty("present").GetBoolean());
                return Json(new { key = "nav.shortcuts", value = Document(), scope = "profile", revision = Writes.Count });
            }
            return new(HttpStatusCode.NotFound);
        }

        // As stored: only the members an entry has.
        private object Document() => new
        {
            items = Items.Select(item => new Dictionary<string, object?>
            {
                ["type"] = item.Type, ["library_id"] = item.LibraryId, ["section_id"] = item.SectionId,
                ["collection_id"] = item.CollectionId, ["label"] = item.Label,
            }.Where(member => member.Value != null).ToDictionary(member => member.Key, member => member.Value)).ToList(),
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

        protected override void Dispose(bool disposing)
        {
            if (disposing) _http?.Dispose();
            base.Dispose(disposing);
        }
    }
}
