using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using static SiloPlayer.Core.Api.SubtitleSelectionSettings;

namespace SiloPlayer.Tests;

public sealed class SubtitleSelectionSettingsTests
{
    [Theory]
    [InlineData(1, 39, true)]
    [InlineData(1, 40, false)]
    [InlineData(2, 40, true)]
    public async Task UnknownFallbackNeverReadsOrWritesItsKey(int version, int revision, bool effective)
    {
        using var server = new SettingsServer();
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        var capabilities = new SettingsContractCapabilities
        {
            ApiVersion = version, Revision = revision, SupportsBatchedEffective = effective,
        };
        Assert.Null(await api.GetProfileSubtitleFallbackAsync(api.CaptureContext(), capabilities));
        Assert.Empty(await api.GetLibrarySubtitleFallbacksAsync(api.CaptureContext(), capabilities, [7]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            api.SaveLibrarySubtitleFallbackAsync(api.CaptureIdentityContext(), 7, "es", capabilities));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task FallbackReadIsSeparateAndLibraryResolutionPreservesExplicitNone()
    {
        using var server = new SettingsServer();
        server.Responses.Enqueue("""{"items":[{"key":"playback.subtitle_fallback_language","value":"fr","source":"profile"}]}""");
        server.Responses.Enqueue("""
            {"items":[
                {"context_id":"7","settings":[{"key":"playback.subtitle_fallback_language","value":null,"source":"profile_library"}]},
                {"context_id":"9","settings":[{"key":"playback.subtitle_fallback_language","value":"fr","source":"profile"}]},
                {"context_id":"11","settings":[{"key":"playback.subtitle_fallback_language","value":"es","source":"profile_library"}]}
            ]}
            """);
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        var capabilities = CurrentCapabilities();
        var context = api.CaptureContext();

        var profile = await api.GetProfileSubtitleFallbackAsync(context, capabilities);
        Assert.Equal("fr", profile!.Value.GetString());
        Assert.Equal($"GET /api/v2/settings/values/effective?keys={FallbackKey}", server.Requests[0].Route);
        var resolved = await api.GetLibrarySubtitleFallbacksAsync(context, capabilities, [7, 9, 11]);
        Assert.Equal("none", LibraryChoice(resolved[7]));
        Assert.Equal("", LibraryChoice(resolved[9]));
        Assert.Equal("es", LibraryChoice(resolved[11]));
        Assert.Equal("POST /api/v2/settings/values/effective", server.Requests[1].Route);
        var body = server.Requests[1].Body;
        Assert.Equal(FallbackKey, body.GetProperty("keys").EnumerateArray().Single().GetString());
        Assert.Equal(new[] { "7", "9", "11" }, body.GetProperty("contexts").EnumerateArray()
            .Select(item => item.GetProperty("library_id").GetString()));
    }

    [Fact]
    public async Task StoredUndeterminedFallbackRemainsAvailableButCannotBeSavedAgain()
    {
        using var server = new SettingsServer();
        server.Responses.Enqueue("""{"items":[{"key":"playback.subtitle_fallback_language","value":"und","source":"profile"}]}""");
        server.Responses.Enqueue("""
            {"items":[
                {"context_id":"7","settings":[{"key":"playback.subtitle_fallback_language","value":"und","source":"profile"}]},
                {"context_id":"9","settings":[{"key":"playback.subtitle_fallback_language","value":"und-Latn","source":"profile_library"}]}
            ]}
            """);
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        var caps = CurrentCapabilities();
        var context = api.CaptureContext();
        var profile = await api.GetProfileSubtitleFallbackAsync(context, caps);
        Assert.Equal("und", profile!.Value.GetString());
        var resolved = await api.GetLibrarySubtitleFallbacksAsync(context, caps, [7, 9]);
        Assert.Equal("", LibraryChoice(resolved[7]));
        Assert.Equal("und-Latn", LibraryChoice(resolved[9]));
        foreach (var tag in new[] { "und", "und-Latn" })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                api.SaveLibrarySubtitleFallbackAsync(api.CaptureIdentityContext(), 7, tag, caps));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task InvalidOptionalEntriesDoNotDiscardOtherContexts()
    {
        using var server = new SettingsServer();
        server.Responses.Enqueue("""{"items":null}""");
        server.Responses.Enqueue("""{"items":[null,{"key":"playback.subtitle_fallback_language","value":false}]}""");
        server.Responses.Enqueue("""{"items":null}""");
        server.Responses.Enqueue("""
            {"items":[null,{"context_id":null,"settings":[]},{"context_id":"7","settings":null},
                {"context_id":"8","settings":[{"key":"playback.subtitle_fallback_language"}]},
                {"context_id":"9","settings":[null,{"key":"playback.subtitle_fallback_language","value":"pt-BR","source":"profile_library"}]},
                {"context_id":"10","settings":[{"key":"playback.subtitle_fallback_language","value":null}]}]}
            """);
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        var context = api.CaptureContext();
        var caps = CurrentCapabilities();
        Assert.Null(await api.GetProfileSubtitleFallbackAsync(context, caps));
        Assert.Null(await api.GetProfileSubtitleFallbackAsync(context, caps));
        Assert.Empty(await api.GetLibrarySubtitleFallbacksAsync(context, caps, [7]));
        var resolved = await api.GetLibrarySubtitleFallbacksAsync(context, caps, [7, 8, 9]);
        Assert.Equal(9, Assert.Single(resolved).Key);
        Assert.Equal("pt-BR", LibraryChoice(resolved[9]));
    }

    [Fact]
    public void SuggestionsIgnoreNullsAndKeepDistinctLanguageLabels()
    {
        Assert.Empty(LanguageSuggestions(new() { SuggestedValues = null! }));
        Assert.Equal(new[] { "en-AU", "fr" }, LanguageSuggestions(new() { SuggestedValues = [null!, "", "en-AU", "und", "fr"] }));
        Assert.Equal("Portuguese (Brazil)", SubtitleLanguageLabel("PT-br"));
        Assert.Equal("Portuguese (Portugal)", SubtitleLanguageLabel("pt-PT"));
        Assert.Equal("English (en-AU)", SubtitleLanguageLabel("en-AU"));
    }

    [Theory]
    [InlineData("und")]
    [InlineData("UND")]
    [InlineData("unknown")]
    [InlineData("none")]
    [InlineData("x-silo-original")]
    public async Task AlwaysOnRequiresAConcreteLanguage(string language)
    {
        using var server = new SettingsServer();
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        Assert.True(NeedsLanguage("auto", language));
        Assert.True(FallbackUnused("always", language));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            api.SaveAlwaysOnSubtitlesAsync(api.CaptureSettingsContext(), CurrentCapabilities(), language, 7));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task LibraryNoneStoresNullAndInheritDeletesOneScopedValue()
    {
        using var server = new SettingsServer();
        using var http = new HttpClient(server);
        var (client, api) = Connect(http);
        var owner = api.CaptureIdentityContext();
        var capabilities = CurrentCapabilities();
        await api.SaveLibrarySubtitleFallbackAsync(owner, 7, "none", capabilities);
        await api.SaveLibrarySubtitleFallbackAsync(owner, 7, "", capabilities);
        var path = $"/api/v2/settings/values/{FallbackKey}?scope=profile_library&library_id=7";
        Assert.Equal("PUT " + path, server.Requests[0].Route);
        Assert.Equal(JsonValueKind.Null, server.Requests[0].Body.GetProperty("value").ValueKind);
        Assert.Equal("DELETE " + path, server.Requests[1].Route);
        client.SetProfile("2");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.SaveLibrarySubtitleFallbackAsync(owner, 7, "es", capabilities));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task ProfileNoneStoresNullBeforeClearingTheSelectedDevicesOverride()
    {
        using var server = new SettingsServer();
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        await api.SaveProfileDefaultAsync(api.CaptureContext(), FallbackKey, null, hasDeviceOverride: true);
        Assert.Collection(server.Requests,
            request =>
            {
                Assert.Equal($"PUT /api/v2/settings/values/{FallbackKey}?scope=profile&profile_id=1", request.Route);
                Assert.Equal(JsonValueKind.Null, request.Body.GetProperty("value").ValueKind);
            },
            request => Assert.Equal($"DELETE /api/v2/settings/values/{FallbackKey}?scope=profile_device&profile_id=1", request.Route));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public async Task AlwaysOnWritesModeAndLanguageAtomicallyAtTheOwningScope(int? libraryId)
    {
        using var server = new SettingsServer();
        using var http = new HttpClient(server);
        var (client, api) = Connect(http);
        var owner = api.CaptureSettingsContext();
        await api.SaveAlwaysOnSubtitlesAsync(owner, CurrentCapabilities(), "pt-BR", libraryId,
            clearDeviceLanguage: true, clearDeviceMode: true);

        var request = Assert.Single(server.Requests);
        Assert.Equal("PUT /api/v2/settings/values/batch", request.Route);
        var entries = request.Body.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(libraryId.HasValue ? 2 : 4, entries.Length);
        Assert.Equal(new[] { LanguageKey, ModeKey }, entries.Take(2).Select(item => item.GetProperty("key").GetString()));
        Assert.Equal("pt-BR", entries[0].GetProperty("value").GetString());
        Assert.Equal("always", entries[1].GetProperty("value").GetString());
        foreach (var entry in entries.Take(2))
        {
            Assert.Equal("1", entry.GetProperty("profile_id").GetString());
            Assert.Equal(libraryId.HasValue ? "profile_library" : "profile", entry.GetProperty("scope").GetString());
            if (libraryId.HasValue) Assert.Equal("7", entry.GetProperty("library_id").GetString());
        }
        foreach (var entry in entries.Skip(2))
        {
            Assert.Equal("profile_device", entry.GetProperty("scope").GetString());
            Assert.Equal("desktop-1", entry.GetProperty("device_id").GetString());
            Assert.True(entry.GetProperty("delete").GetBoolean());
        }
        client.SetDeviceMetadata("other-desktop", "Other desktop", "windows");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.SaveAlwaysOnSubtitlesAsync(owner, CurrentCapabilities(), "es", libraryId));
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(null, "PATCH /api/v2/profiles/1")]
    [InlineData(7, "PATCH /api/v2/library-playback-prefs/7")]
    public async Task OlderServersReceiveBothFieldsOnTheExistingEndpoint(int? libraryId, string route)
    {
        using var server = new SettingsServer();
        using var http = new HttpClient(server);
        var (_, api) = Connect(http);
        await api.SaveAlwaysOnSubtitlesAsync(api.CaptureSettingsContext(), null, "es", libraryId);
        var request = Assert.Single(server.Requests);
        Assert.Equal(route, request.Route);
        Assert.Equal("es", request.Body.GetProperty("subtitle_language").GetString());
        Assert.Equal("always", request.Body.GetProperty("subtitle_mode").GetString());
    }

    [Theory]
    [InlineData("auto", "", true, false, true)]
    [InlineData("always", "", true, false, true)]
    [InlineData("always", "en", false, false, false)]
    [InlineData("off", "en", false, true, true)]
    public void NoteAndDimmingFollowModeAndThePreferredLanguage(string mode, string language, bool note,
        bool languageDimmed, bool fallbackDimmed)
    {
        Assert.Equal(note, NeedsLanguage(mode, language));
        Assert.Equal(languageDimmed, LanguageUnused(mode));
        Assert.Equal(fallbackDimmed, FallbackUnused(mode, language));
    }

    private static SettingsContractCapabilities CurrentCapabilities() => new()
    {
        ApiVersion = 1, Revision = 40, SupportsBatchedEffective = true, SupportsBatchedWrites = true,
    };

    private static (SiloApiClient Client, SettingsApi Api) Connect(HttpClient http)
    {
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://silo.example.test");
        client.SetProfile("1");
        client.SetDeviceMetadata("desktop-1", "Desktop", "windows");
        return (client, new SettingsApi(client));
    }

    private sealed class SettingsServer : HttpMessageHandler
    {
        public List<(string Route, JsonElement Body)> Requests { get; } = [];
        public Queue<string> Responses { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? default :
                JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
            Requests.Add(($"{request.Method} {request.RequestUri!.PathAndQuery}", body));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(Responses.TryDequeue(out var response) ? response : "{}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
