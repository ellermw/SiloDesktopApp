using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class LibraryCursorScopeTests
{
    [Fact]
    public async Task RetiredSizedCursorRecoversWithoutReplayingOrClearingSavedWidths()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "movie");
        var artwork = wire.Client.Artwork;
        artwork.Window = new(1440, 900, 1.5);
        artwork.SetCapabilities(wire.Client.BaseUrl, ArtworkWidthSelectorTests.Capabilities());
        var changes = 0;
        artwork.CapabilitiesChanged += (_, _) => changes++;
        await model.LoadInitialWindowAsync();
        wire.ScopeVersion++;
        await model.LoadWindowAsync(623, 60, force: true);

        Assert.Null(model.ErrorMessage);
        Assert.NotNull(model.GetWindowItem(623));
        Assert.Equal(1, wire.InvalidCursors);
        Assert.Equal(0, changes);
        Assert.False(artwork.IsRefused);
        Assert.DoesNotContain(wire.Requests, uri => uri.AbsolutePath == "/api/v2/images/capabilities");
        var windows = wire.Requests.Where(uri => uri.Query.Contains("skip_total=true")).ToArray();
        Assert.Equal(3, windows.Length);
        Assert.Contains("cursor=", windows[1].Query);
        Assert.DoesNotContain("cursor=", windows[2].Query);
        Assert.All(windows, uri => Assert.Contains("poster_width=172", uri.Query));
    }

    [Fact]
    public async Task EnlargingGridPostersRefreshesTheVisibleWindowAndSizesLaterPages()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "movie");
        wire.Client.Artwork.Window = new(1440, 900, 1.5);
        wire.Client.Artwork.SetCapabilities(wire.Client.BaseUrl, ArtworkWidthSelectorTests.Capabilities());
        await model.LoadInitialWindowAsync();
        var original = model.GetWindowItem(0);
        Assert.NotNull(original);
        Assert.EndsWith("/w300.r1.webp", original.PosterUrl);
        var artworkChanges = 0;
        original.ArtworkUrlsChanged += (_, _) => artworkChanges++;
        Assert.Contains(wire.Requests, uri => uri.Query.Contains("poster_width=172"));
        model.GridPosterWidth = 180;
        Assert.False(model.NeedsWiderGridPosters); // still covered by the 300px file
        model.GridPosterWidth = 300;
        Assert.True(model.NeedsWiderGridPosters);
        var start = wire.Requests.Count;
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
            await model.RefreshInPlaceAsync(0, 40, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
        Assert.Same(original, model.GetRenderableWindowItem(0));
        Assert.EndsWith("/w500.r1.webp", original.PosterUrl);
        Assert.Equal(1, artworkChanges);
        Assert.False(model.NeedsWiderGridPosters);
        model.GridPosterWidth = 150;
        Assert.False(model.NeedsWiderGridPosters);
        await model.EnsureRangeLoadedAsync(623, 682);
        Assert.NotNull(model.GetWindowItem(623));
        Assert.EndsWith("/w500.r1.webp", model.GetWindowItem(623)!.PosterUrl);
        Assert.Equal(0, wire.InvalidCursors);
        var reads = wire.Requests.Skip(start).Where(uri => uri.AbsolutePath == "/api/v2/catalog").ToArray();
        Assert.DoesNotContain("cursor=", reads[0].Query);
        Assert.Contains("cursor=", reads[^1].Query);
        Assert.All(reads, uri => Assert.Contains("poster_width=428", uri.Query));
    }

    [Fact]
    public async Task RejectedWindowCursorIsRetiredAndViewportReloadsUnderFreshScope()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "series");
        await model.LoadCommand.ExecuteAsync(null);
        wire.ScopeVersion++;
        await model.LoadWindowAsync(623, 60, force: true);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(1, wire.InvalidCursors);
        Assert.NotNull(model.GetWindowItem(623));
        Assert.NotNull(model.GetWindowItem(682));
        Assert.Null(model.GetWindowItem(0)); // Retire previously authorized cards too.
        await model.LoadWindowAsync(742, 60, force: true);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(1, wire.InvalidCursors);
    }

    [Fact]
    public async Task FreshRequestFailureIsNotRetriedInALoop()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "series");
        await model.LoadCommand.ExecuteAsync(null);
        wire.ScopeVersion++;
        wire.RejectFresh = true;
        var reads = wire.Reads;
        await model.LoadWindowAsync(623, 60, force: true);
        Assert.Contains("Failed to load catalog", model.ErrorMessage);
        Assert.InRange(wire.Reads - reads, 1, 2);
        Assert.Null(model.GetWindowItem(0));
    }

    [Theory]
    [InlineData("movie", 159)]
    [InlineData("series", 215)]
    [InlineData("audiobook", 119)]
    public async Task LibraryTabScrollRetainsTheServerCursorScope(string type, int visibleEnd)
    {
        using var wire = new SignedCatalog();
        var model = Create(wire, type);
        await model.LoadCommand.ExecuteAsync(null);
        await model.EnsureRangeLoadedAsync(24, visibleEnd);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(0, wire.InvalidCursors);
        Assert.All(Enumerable.Range(24, visibleEnd - 23), index => Assert.NotNull(model.GetWindowItem(index)));
        await model.PrefetchAroundAsync(24, visibleEnd, true);
        Assert.Equal(0, wire.InvalidCursors);
        Assert.Equal(1000, model.DisplayTotalCount); // The count request must share a valid scope too.
    }

    [Fact]
    public async Task EndOfLibraryAndDistantJumpUseTheSameScopeWithoutLosingItems()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null);
        await model.LoadWindowAsync(900, 60);
        await model.EnsureRangeLoadedAsync(980, 999);
        Assert.Null(model.ErrorMessage); Assert.Equal(0, wire.InvalidCursors);
        Assert.All(Enumerable.Range(980, 20), index => Assert.NotNull(model.GetWindowItem(index)));
    }

    [Fact]
    public async Task LegacyLoadMoreAlsoSharesTheCatalogWindowScope()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "series");
        await model.LoadCommand.ExecuteAsync(null);
        await model.LoadMoreCommand.ExecuteAsync(null);
        Assert.Null(model.ErrorMessage); Assert.Equal(0, wire.InvalidCursors);
        Assert.NotNull(model.Items[0]);
    }

    [Fact]
    public async Task SortFilterAndProfileChangesStartTheirOwnCursorScope()
    {
        using var wire = new SignedCatalog(); var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null);
        model.SelectedSort = "year"; model.SelectedGenre = "Drama";
        await model.ApplyFilterCommand.ExecuteAsync(null);
        await model.EnsureRangeLoadedAsync(120, 279);
        wire.Client.SetProfile("another-profile");
        await model.LoadWindowAsync(0, 159);
        Assert.Null(model.ErrorMessage); Assert.Equal(0, wire.InvalidCursors);
        Assert.NotNull(model.GetWindowItem(159));
    }

    [Fact]
    public async Task LargeStructuredFilterAndPartialPageKeepTheSignedPostLimit()
    {
        using var wire = new SignedCatalog { PartialFirst = true }; var model = Create(wire, "movie");
        model.UseAdvancedRules = true;
        var group = new EditableQueryGroup(); group.Rules.Add(new QueryRule { Field = "actor", Op = "is", Value = new string('a', 33000) });
        model.AdvancedGroups.Add(group);
        await model.LoadCommand.ExecuteAsync(null);
        await model.EnsureRangeLoadedAsync(24, 215);
        Assert.Null(model.ErrorMessage); Assert.Equal(0, wire.InvalidCursors);
        Assert.All(Enumerable.Range(24, 192), index => Assert.NotNull(model.GetWindowItem(index)));
    }

    private static LibraryViewModel Create(SignedCatalog wire, string type)
        => new(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = type } };

    [Fact]
    public async Task RejectedLetterCursorRevalidatesMovedPositionBeforeSemanticJump()
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;
        wire.ScopeVersion++; wire.LetterPosition = 900;
        await model.JumpToLetterCommand.ExecuteAsync("M");
        await model.EnsureLetterIndexAsync();
        Assert.Equal(new[] { 900 }, jumps);
        Assert.Equal("item-900-scope1", model.GetWindowItem(900)!.ContentId);
        Assert.Null(model.GetWindowItem(0));
        Assert.Equal(1, wire.InvalidCursors); Assert.Equal(2, wire.IndexRequests);
        Assert.Null(model.ErrorMessage); Assert.Null(model.LetterJumpError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LetterAfterUnobservedProfileChangeRevalidatesBeforeCapturingItsLoadOwner(bool fail)
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;
        wire.Client.SetProfile("other-synthetic-profile");
        wire.ScopeVersion++; wire.LetterPosition = 900; wire.RejectFresh = fail;

        await model.JumpToLetterCommand.ExecuteAsync("M");

        Assert.Equal(2, wire.IndexRequests);
        Assert.Equal(0, wire.InvalidCursors);
        Assert.Equal(1000, model.TotalCount);
        Assert.Null(model.GetWindowItem(0));
        Assert.Null(model.ErrorMessage); Assert.Null(model.PendingLetter);
        Assert.False(model.IsLetterJumpInProgress);
        if (fail)
        {
            Assert.Empty(jumps);
            Assert.Equal("Couldn't load M titles.", model.LetterJumpError);
            Assert.True(model.IsLetterJumpViewportBlocked);
            wire.RejectFresh = false;
            await model.RetryLetterJumpCommand.ExecuteAsync(null);
        }
        Assert.Equal(new[] { 900 }, jumps);
        Assert.Equal("item-900-scope1", model.GetWindowItem(900)!.ContentId);
        Assert.Null(model.LetterJumpError);
    }

    [Fact]
    public async Task RejectedLetterRecoveryFailureStaysScopedAndRetryRevalidatesAgain()
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;
        wire.ScopeVersion++; wire.LetterPosition = 900; wire.RejectFresh = true;
        await model.JumpToLetterCommand.ExecuteAsync("M");
        Assert.Empty(jumps); Assert.Null(model.ErrorMessage);
        Assert.NotNull(model.LetterJumpError); Assert.Null(model.GetWindowItem(0));
        wire.RejectFresh = false; wire.ScopeVersion++; wire.LetterPosition = 720;
        await model.RetryLetterJumpCommand.ExecuteAsync(null);
        Assert.Equal(new[] { 720 }, jumps);
        Assert.Equal("item-720-scope2", model.GetWindowItem(720)!.ContentId);
        Assert.Null(model.LetterJumpError);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MissingRevalidatedLetterTargetNeverRestoresRetiredSignedCards(bool profileChanged, bool missingEntry)
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        var retired = model.GetWindowItem(0);
        Assert.NotNull(retired);
        if (profileChanged) wire.Client.SetProfile("other-synthetic-profile");
        wire.ScopeVersion++; wire.LetterPosition = 900; wire.CatalogTotal = 800; wire.MissingLetter = missingEntry;
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;
        await model.JumpToLetterCommand.ExecuteAsync("M");
        Assert.Empty(jumps); Assert.Equal("Couldn't load M titles.", model.LetterJumpError); Assert.Null(model.ErrorMessage);
        var fresh = model.GetWindowItem(0);
        Assert.Equal("item-0-scope1", fresh!.ContentId);
        Assert.NotSame(retired, fresh);
        Assert.Null(model.GetWindowItem(600)); Assert.Null(model.GetWindowItem(900));
        Assert.False(model.IsLetterJumpViewportBlocked);
        Assert.Equal(profileChanged ? 0 : 1, wire.InvalidCursors);

        // The letter stays missing: Retry must keep fresh cards and the scoped
        // error, while automatic viewport reads can load other current rows.
        await model.RetryLetterJumpCommand.ExecuteAsync(null);
        Assert.Same(fresh, model.GetWindowItem(0));
        Assert.False(model.IsLetterJumpViewportBlocked);
        await model.EnsureRangeLoadedAsync(300, 359);
        Assert.Equal("item-300-scope1", model.GetWindowItem(300)!.ContentId);
        Assert.Equal("Couldn't load M titles.", model.LetterJumpError);
        Assert.Null(model.ErrorMessage); Assert.Null(model.PendingLetter);
        Assert.Empty(jumps);
    }

    [Fact]
    public async Task MissingLetterRetryBootstrapsFreshCardsAfterResetViewportReadFails()
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        wire.Client.SetProfile("other-synthetic-profile");
        wire.ScopeVersion++; wire.MissingLetter = true; wire.RejectFresh = true;
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;

        await model.JumpToLetterCommand.ExecuteAsync("M");

        Assert.Null(model.GetWindowItem(0));
        Assert.True(model.IsLetterJumpViewportBlocked);
        Assert.Equal("Couldn't load M titles.", model.LetterJumpError);
        Assert.Null(model.ErrorMessage);
        wire.RejectFresh = false;

        await model.RetryLetterJumpCommand.ExecuteAsync(null);

        Assert.Equal("item-0-scope1", model.GetWindowItem(0)!.ContentId);
        Assert.False(model.IsLetterJumpViewportBlocked);
        Assert.Equal("Couldn't load M titles.", model.LetterJumpError);
        Assert.Null(model.ErrorMessage); Assert.Null(model.PendingLetter);
        Assert.Empty(jumps);
        await model.EnsureRangeLoadedAsync(300, 359);
        Assert.Equal("item-300-scope1", model.GetWindowItem(300)!.ContentId);
    }

    [Fact]
    public async Task LateOldScopeRejectionCannotResetANewerScopeWindow()
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;
        wire.ScopeVersion++; wire.InvalidGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = model.JumpToLetterCommand.ExecuteAsync("M");
        try
        {
            await wire.InvalidStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            wire.ScopeVersion++; wire.LetterPosition = 900;
            await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
            await model.JumpToLetterCommand.ExecuteAsync("A");
            var current = model.GetWindowItem(0);
            Assert.Equal("item-0-scope2", current!.ContentId);
            wire.InvalidGate.TrySetResult(); await older;
            Assert.Same(current, model.GetWindowItem(0)); Assert.Equal(new[] { 0 }, jumps);
            Assert.Null(model.LetterJumpError); Assert.Null(model.ErrorMessage);
        }
        finally { wire.InvalidGate.TrySetResult(); await older; }
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("profile")]
    [InlineData("language")]
    [InlineData("filter")]
    [InlineData("departure")]
    public async Task RevalidatingLetterRecoveryCannotTransferRetiredIntent(string change)
    {
        using var wire = new SignedCatalog { LetterSupport = true }; var model = Create(wire, "movie");
        await model.LoadCommand.ExecuteAsync(null); await model.EnsureLetterIndexAsync();
        var jumps = new List<int>(); model.LetterJumpRequested += jumps.Add;
        wire.ScopeVersion++; wire.LetterPosition = 900; wire.IndexGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = model.JumpToLetterCommand.ExecuteAsync("M");
        Task? newer = null;
        try
        {
            await wire.IndexStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("M", model.PendingLetter);
            if (change == "newer") newer = model.JumpToLetterCommand.ExecuteAsync("A");
            else if (change == "profile") wire.Client.SetProfile("other-synthetic-profile");
            else if (change == "language") wire.Client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
            else if (change == "filter") model.SelectedGenre = "Comedy";
            else model.SuspendCatalogLoads();
        }
        finally { wire.IndexGate.TrySetResult(); await pending; if (newer is not null) await newer; }
        Assert.Equal(change == "newer" ? new[] { 0 } : [], jumps);
        Assert.Null(model.GetWindowItem(900)); Assert.Null(model.ErrorMessage);
        Assert.Null(model.LetterJumpError); Assert.Null(model.PendingLetter);
    }

    // Mirrors the official scope rule in catalog_items.go: limit is signed;
    // seek/cursor and include_total/skip_total are not. Cursors are opaque HMACs.
    private sealed class SignedCatalog : HttpMessageHandler
    {
        private static readonly byte[] Key = Encoding.UTF8.GetBytes("isolated-catalog-fixture-key");
        public SiloApiClient Client { get; }
        public List<Uri> Requests { get; } = [];
        public int InvalidCursors;
        public bool PartialFirst;
        public int ScopeVersion;
        public bool RejectFresh;
        public int Reads;
        public bool LetterSupport, MissingLetter;
        public int LetterPosition = 600, IndexRequests;
        public int CatalogTotal = 1000;
        public TaskCompletionSource? InvalidGate;
        public TaskCompletionSource InvalidStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? IndexGate;
        public TaskCompletionSource IndexStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SignedCatalog() { Client = new SiloApiClient(new HttpClient(this)); Client.SetBaseUrl("https://catalog-scope.invalid"); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Reads++;
            Requests.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/search/capabilities")) return await Reply(new { letter_index = LetterSupport });
            if (path.EndsWith("/catalog/letters"))
            {
                IndexRequests++;
                var position = LetterPosition;
                if (IndexGate is { } gate) { IndexStarted.TrySetResult(); await gate.Task; }
                return await Reply(new { total = 1000,
                    letters = new[] { new { letter = "A", count = MissingLetter ? 1000 : position, position = 0 }, new { letter = "M", count = 1000 - position, position } }
                        .Where(entry => !MissingLetter || entry.letter != "M"),
                    runs = new[] { new { letter = "A", position = 0 }, new { letter = "M", position } }
                        .Where(entry => !MissingLetter || entry.letter != "M") });
            }
            Dictionary<string, string> values;
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                values = body.RootElement.EnumerateObject().ToDictionary(property => property.Name,
                    property => property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText());
            }
            else values = request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]));
            var scope = (request.Headers.TryGetValues("X-Profile-ID", out var profiles) ? profiles.First() : "no-profile") + "|" +
                string.Join('&', values.Where(pair => pair.Key is not ("seek" or "cursor" or "skip_total"))
                .OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value));
            scope += "|server-policy=" + ScopeVersion;
            var offset = values.TryGetValue("seek", out var seek) ? int.Parse(seek) : 0;
            if (values.TryGetValue("cursor", out var cursor))
            {
                var parts = cursor.Split('.');
                if (parts.Length != 2 || parts[1] != Sign(scope, parts[0]))
                {
                    InvalidCursors++;
                    if (InvalidGate is { } gate) { InvalidStarted.TrySetResult(); await gate.Task; }
                    return await Reply(new { type = "https://fixture.invalid/docs/api/v2/problems/invalid_cursor", status = 400,
                        detail = "The cursor is malformed, tampered with, or belongs to a different query." }, HttpStatusCode.BadRequest);
                }
                if (!values.ContainsKey("seek")) offset = int.Parse(parts[0]);
            }
            else if (RejectFresh)
                return await Reply(new { type = "https://fixture.invalid/docs/api/v2/problems/invalid_cursor", status = 400,
                    detail = "Fresh cursor request rejected." }, HttpStatusCode.BadRequest);
            var count = Math.Max(0, Math.Min(int.Parse(values["limit"]), CatalogTotal - offset));
            if (PartialFirst && offset == 0) { PartialFirst = false; count = 50; }
            var posterSize = values.TryGetValue("poster_width", out var width)
                ? int.Parse(width) switch { <= 300 => "w300", <= 500 => "w500", <= 1000 => "w1000", _ => "original" }
                : null;
            return await Reply(new { items = Enumerable.Range(offset, count).Select(index => new { content_id = "item-" + index + (LetterSupport ? "-scope" + ScopeVersion : ""), title = "Title " + index, type = "movie",
                poster_url = posterSize is null ? null : $"https://catalog-scope.invalid/art/{index}/{posterSize}.r1.webp" }),
                total = CatalogTotal, total_exact = !values.ContainsKey("skip_total"), window_cursor = "0." + Sign(scope, "0"),
                page = new { has_more = offset + count < CatalogTotal, next_cursor = (offset + count) + "." + Sign(scope, (offset + count).ToString()) } });
        }
        private static string Sign(string scope, string position) => Convert.ToHexString(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(scope + "\0" + position)));
        private static Task<HttpResponseMessage> Reply(object body, HttpStatusCode status = HttpStatusCode.OK)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") });
    }
}
