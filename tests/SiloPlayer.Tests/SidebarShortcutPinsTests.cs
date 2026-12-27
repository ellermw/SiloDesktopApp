using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models;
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FirstValuesReadCannotHideAWrittenPinOrMissAWebNotification(bool write, bool notify)
    {
        using var server = new Server();
        var service = server.Service(out _);
        var held = server.NextRead = new Pause();
        var first = service.EnsureLoadedAsync();
        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (write) await service.SetShortcutPresenceAsync(Section(1, "a"), true);
        if (notify)
        {
            server.Items.Add(Collection(1, "web"));
            await service.RefreshShortcutsAsync();
        }
        held.Release.SetResult();
        await first;
        Assert.True(service.UsesShortcutPins);
        Assert.Equal(server.Items.Select(item => item.SemanticKey), service.PinShortcuts.Select(item => item.SemanticKey));
    }

    [Fact]
    public async Task DelayedFullRefreshKeepsNewerRealtimeList()
    {
        using var server = new Server();
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var held = server.NextRead = new Pause();
        var full = service.RefreshAsync();
        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        server.Items.Add(Collection(1, "web"));
        await service.RefreshShortcutsAsync();
        Assert.Equal("web", Assert.Single(service.PinShortcuts).CollectionId);
        held.Release.SetResult();
        await full;
        Assert.Equal("web", Assert.Single(service.PinShortcuts).CollectionId);
    }

    [Fact]
    public async Task CardSaveDoesNotRetirePinNotification()
    {
        using var server = new Server();
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        server.Items.Add(Section(1, "web"));
        var held = server.NextRead = new Pause();
        var refresh = service.RefreshShortcutsAsync();
        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await service.SaveCardPresentationAsync(new() { PosterSize = "large" }));
        held.Release.SetResult();
        await refresh;
        Assert.Equal("web", Assert.Single(service.PinShortcuts).SectionId);
    }

    [Fact]
    public async Task DelayedReceiptDoesNotReplaceWebChanges()
    {
        using var server = new Server();
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var held = server.NextReceipt = new Pause();
        var write = service.SetShortcutPresenceAsync(Section(1, "a"), true);
        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        server.Items.Add(Section(1, "web"));
        await service.RefreshShortcutsAsync();
        Assert.Equal(["a", "web"], service.PinShortcuts.Select(item => item.SectionId));
        held.Release.SetResult();
        await write;
        Assert.Equal(["a", "web"], service.PinShortcuts.Select(item => item.SectionId));
    }

    private sealed class Desktop
    {
        public AppSettings Settings = new();
        public readonly List<bool> States = [];
        public Task Import(UICustomizationService service) => service.ImportLegacySidebarPinsAsync(Settings, () =>
        {
            var done = Settings.SidebarPinImports["https://shortcut-pins.invalid|first"];
            if (States.Count == 0 || States[^1] != done) States.Add(done);
            return Task.CompletedTask;
        });
    }

    private const string OnePin = """{"1":[{"type":"section","id":"old","label":"Old"}]}""";

    [Fact]
    public async Task FailedLocalSaveDoesNotBlockAPinDuringImport()
    {
        using var server = new Server();
        var service = server.Service(out _);
        var settings = new AppSettings();
        var pin = Section(1, "new");

        await service.EnsureLoadedForPinToggleAsync(settings, () => Task.FromException(new IOException()));
        await service.SetShortcutPresenceAsync(pin, present: true);

        Assert.Equal("PUT", Assert.Single(server.Writes).Method);
        Assert.Equal(pin.SemanticKey, Assert.Single(server.Items).SemanticKey);
        Assert.Contains(pin.SemanticKey, Assert.Single(settings.SidebarPinImportProgress.Values).Excluded);
    }

    [Fact]
    public async Task FailedInitialValuesReadRemainsEligibleAfterAddingANewPin()
    {
        using var server = new Server { Legacy = OnePin, FailValues = true };
        var service = server.Service(out _);
        var settings = new AppSettings();
        await service.EnsureLoadedAsync();
        Assert.True(service.IsUnavailable);

        server.FailValues = false;
        string? saved = null;
        await service.EnsureLoadedForPinToggleAsync(settings, () =>
        {
            saved = JsonSerializer.Serialize(settings);
            return Task.CompletedTask;
        });
        Assert.NotNull(saved);
        await service.SetShortcutPresenceAsync(Section(1, "new"), true);
        Assert.Equal(0, server.LegacyReads);

        var resumed = new Desktop { Settings = JsonSerializer.Deserialize<AppSettings>(saved!)! };
        service = server.Service(out _);
        await service.EnsureLoadedAsync();
        await resumed.Import(service);
        Assert.Equal([false, true], resumed.States);
        Assert.Equal(["new", "old"], server.Items.Select(item => item.SectionId));
    }

    [Fact]
    public async Task FailedLegacyReadRemainsEligibleAfterAddingANewPin()
    {
        using var server = new Server { Legacy = OnePin, FailLegacyRead = true };
        var local = new Desktop();
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        await Assert.ThrowsAsync<ApiException>(() => local.Import(service));
        Assert.Equal([false], local.States);
        await service.SetShortcutPresenceAsync(Section(1, "new"), true);
        server.FailLegacyRead = false;
        await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(["new", "old"], server.Items.Select(item => item.SectionId));
    }

    [Fact]
    public async Task FailedMarkerWriteDoesNotLeaveUnprotectedImportedPins()
    {
        using var server = new Server { Legacy = OnePin, FailMarker = true };
        var local = new Desktop();
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        await Assert.ThrowsAsync<ApiException>(() => local.Import(service));
        Assert.Empty(server.Writes);
        Assert.Equal([false], local.States);
        server.FailMarker = false;
        await local.Import(service);
        Assert.Single(server.Writes);
        server.Items.Clear();
        var fresh = server.Service(out _);
        await fresh.EnsureLoadedAsync();
        var other = new Desktop();
        await other.Import(fresh);
        Assert.Equal([false, true], other.States);
        Assert.Empty(server.Items);
        Assert.Single(server.Writes);
        Assert.Equal("old", Assert.Single(SidebarShortcutPins.FromLegacy(server.Legacy)).SectionId);
    }

    [Fact]
    public async Task ChangedLegacySnapshotIsNotOverwrittenByTheClaim()
    {
        using var server = new Server { Legacy = OnePin };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var held = server.NextLegacyRead = new Pause();
        var local = new Desktop();
        var import = local.Import(service);
        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        server.Legacy = """{"1":[{"type":"section","id":"edited","label":"Edited"}]}""";
        held.Release.SetResult();
        await import;
        Assert.Equal([false], local.States);
        Assert.Equal(0, server.LegacyWrites);
        Assert.Empty(server.Writes);
        await local.Import(service);
        Assert.Equal("edited", Assert.Single(server.Items).SectionId);
    }

    [Fact]
    public async Task ExplicitChangesCancelAnOutstandingRetry()
    {
        using var server = new Server { Legacy = OnePin };
        server.Refuse["old"] = HttpStatusCode.Conflict;
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var local = new Desktop();
        await local.Import(service);
        server.Refuse.Clear();
        await service.SetShortcutPresenceAsync(Section(1, "old"), true);
        await service.SetShortcutPresenceAsync(Section(1, "old"), false);
        await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(3, server.Writes.Count);
        Assert.Empty(server.Items);
    }

    [Fact]
    public async Task TemporaryWriteFailuresLeaveTheImportPendingUntilRecovery()
    {
        using var server = new Server
        {
            Legacy = """{"1":[{"type":"section","id":"a","label":"A"},{"type":"section","id":"b","label":"B"}]}""",
        };
        server.Refuse["a"] = HttpStatusCode.ServiceUnavailable;
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var local = new Desktop();
        for (var attempt = 0; attempt < 4; attempt++) await local.Import(service);
        Assert.Equal([false], local.States);
        Assert.Empty(server.Items);
        var pending = Assert.Single(local.Settings.SidebarPinImportProgress.Values).Pending!;
        Assert.Equal(2, pending.Count);
        Assert.All(pending.Values, failures => Assert.Equal(0, failures));

        server.Refuse.Clear();
        await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(["a", "b"], server.Items.Select(item => item.SectionId));
    }

    [Fact]
    public async Task ARepeatedConflictDoesNotKeepTheImportOpen()
    {
        using var server = new Server { Legacy = OnePin };
        server.Refuse["old"] = HttpStatusCode.Conflict;
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var local = new Desktop();
        for (var attempt = 0; attempt < 5; attempt++) await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(3, server.Writes.Count);
        Assert.Empty(server.Items);
    }

    [Fact]
    public async Task ARefusedOptimisticPinCannotSuppressMigration()
    {
        using var server = new Server { Legacy = OnePin, HoldWrites = true };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var optimistic = service.SetShortcutPresenceAsync(Section(1, "old"), true);
        await server.WaitForWrite(1);
        var local = new Desktop();
        var import = local.Import(service);
        Assert.False(import.IsCompleted);
        server.HoldWrites = false;
        await server.Release(HttpStatusCode.Conflict);
        await Assert.ThrowsAsync<ApiException>(() => optimistic);
        await import;
        Assert.Equal([false, true], local.States);
        Assert.Equal("old", Assert.Single(server.Items).SectionId);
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
        var local = new Desktop();
        await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(["Recent", "Set"], SidebarShortcutPins.Rows(service.PinShortcuts).Select(item => item.Label));
        Assert.Equal(2, server.Writes.Count);
        Assert.Equal(3, server.LegacyReads); // snapshot, pre-write comparison, claim verification
        Assert.Equal(1, server.LegacyWrites);

        await local.Import(service);
        Assert.Equal(3, server.LegacyReads);
        Assert.Equal(1, server.LegacyWrites);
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
        var local = new Desktop();
        await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(3, server.LegacyReads);
        Assert.Equal(1, server.LegacyWrites);
        Assert.Empty(server.Writes);
        server.Items.Clear(); // the last shared entry is removed before a fresh install
        var fresh = server.Service(out _);
        await fresh.EnsureLoadedAsync();
        await new Desktop().Import(fresh);
        Assert.Equal(1, server.LegacyWrites);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnfinishedImportSendsOnlyWhatIsStillMissing(bool removeAccepted)
    {
        using var server = new Server
        {
            Legacy = """{"1":[{"type":"section","id":"a","label":"A"},{"type":"section","id":"bad","label":"Bad"},{"type":"section","id":"c","label":"C"}]}""",
        };
        server.Refuse["bad"] = HttpStatusCode.UnprocessableEntity;
        server.Refuse["c"] = HttpStatusCode.Conflict;
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var local = new Desktop();
        await local.Import(service);
        Assert.Equal([false], local.States);
        Assert.Equal(["A"], service.PinShortcuts.Select(item => item.Label));
        Assert.Equal(3, server.Writes.Count);
        if (removeAccepted) server.Items.Clear();
        server.Refuse.Remove("c");
        server.Writes.Clear();
        var resumed = new Desktop { Settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(local.Settings))! };
        service = server.Service(out _);
        await service.EnsureLoadedAsync();
        await resumed.Import(service);
        Assert.Equal([false, true], resumed.States);
        Assert.Contains("\"section_id\":\"c\"", Assert.Single(server.Writes).Body);
        if (removeAccepted) Assert.Equal("C", Assert.Single(service.PinShortcuts).Label);
        else Assert.Equal(["A", "C"], service.PinShortcuts.Select(item => item.Label));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task AProfileWithoutDesktopPinsIsMarkedDone(string? legacy)
    {
        using var server = new Server { Legacy = legacy };
        var service = server.Service(out _);
        await service.EnsureLoadedAsync();
        var local = new Desktop();
        await local.Import(service);
        Assert.Equal([false, true], local.States);
        Assert.Equal(0, server.LegacyWrites);
        Assert.Empty(server.Writes);
    }

    private sealed class Pause
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitAsync() { Started.SetResult(); return Release.Task; }
    }

    private sealed class Server : HttpMessageHandler
    {
        public bool Atomic = true, HoldWrites, FailValues, FailLegacyRead, FailMarker;
        public Pause? NextRead, NextReceipt, NextLegacyRead;
        public int Revision = 22, CapabilityStatus = 200, CapabilityReads, LegacyReads, LegacyWrites;
        /// <summary>The stored ui.sidebar_pins map; null answers 404, as a profile that never saved one.</summary>
        public string? Legacy = "";
        public List<PrimaryMenuItem> Items = [];
        public readonly Dictionary<string, HttpStatusCode> Refuse = [];
        public readonly List<(string Method, string Path, string Profile, string Body)> Writes = [];
        private readonly Queue<TaskCompletionSource<HttpStatusCode>> _held = new();
        private HttpClient? _http;

        public UICustomizationService Service(out SiloApiClient client)
        {
            _http ??= new HttpClient(this);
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
            {
                if (FailValues) return new(HttpStatusCode.ServiceUnavailable);
                var snapshot = Json(new { items = new[] { new { key = "nav.shortcuts", value = Document(), source = "profile" } } });
                if (Interlocked.Exchange(ref NextRead, null) is { } pause) await pause.WaitAsync();
                return snapshot;
            }
            if (path == "/api/v2/settings/values/ui.card_presentation") return Json(new { key = "ui.card_presentation" });
            if (path == "/api/v2/settings/values/ui.sidebar_pins")
            {
                if (request.Method == HttpMethod.Put)
                {
                    Assert.Equal("first", request.Headers.GetValues("X-Profile-Id").Single());
                    Assert.Contains("scope=profile", request.RequestUri.Query);
                    if (FailMarker) return new(HttpStatusCode.InternalServerError);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Legacy = body.RootElement.GetProperty("value").GetRawText();
                    LegacyWrites++;
                    return Json(new { key = "ui.sidebar_pins", value = body.RootElement.GetProperty("value") });
                }
                LegacyReads++;
                if (FailLegacyRead) return new(HttpStatusCode.InternalServerError);
                if (Legacy == null) return new(HttpStatusCode.NotFound);
                var snapshot = Json(new { key = "ui.sidebar_pins", value = Legacy.Length == 0 ? null : (object)JsonSerializer.Deserialize<JsonElement>(Legacy) });
                if (Interlocked.Exchange(ref NextLegacyRead, null) is { } pause) await pause.WaitAsync();
                return snapshot;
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
                var receipt = Json(new { key = "nav.shortcuts", value = Document(), scope = "profile", revision = Writes.Count });
                if (Interlocked.Exchange(ref NextReceipt, null) is { } pause) await pause.WaitAsync();
                return receipt;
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
