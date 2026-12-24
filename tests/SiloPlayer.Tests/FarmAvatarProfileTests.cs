using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Tests;

/// <summary>The farm icons that replaced the generated avatars (official #6220).</summary>
public sealed class FarmAvatarProfileTests
{
    [Fact]
    public void TheCatalogHasTheOfficialCategoriesAndIconsInOrder()
    {
        Assert.Equal(new[] { "animals", "farmers", "harvest", "buildings", "machines" }, FarmAvatars.Categories.Select(category => category.Id));
        Assert.Equal(new[] { "Animals", "Farmers", "Harvest", "Buildings", "Machines" }, FarmAvatars.Categories.Select(category => category.EnglishLabel));
        static string[] Ids(string icons) => icons.Split(' ').Select(icon => "farm-" + icon).ToArray();
        var expected = new[]
        {
            Ids("cow hen pig sheep horse sheepdog cat duck goat donkey rabbit alpaca"),
            Ids("bea otis june kit dev rosa max malik hana samir lou amina tala luis mei arun"),
            Ids("corn pumpkin apple carrot"),
            Ids("barn silo windmill farmhouse"),
            Ids("tractor harvester pickup loader"),
        };
        Assert.Equal(expected, FarmAvatars.Categories.Select(category => category.Avatars.Select(avatar => avatar.Id).ToArray()));
        var all = FarmAvatars.Categories.SelectMany(category => category.Avatars).ToArray();
        Assert.Equal(40, all.Select(avatar => avatar.Id).Distinct().Count());
        Assert.All(all, avatar => Assert.Equal("profiles." + avatar.Id.Replace("farm-", "farm."), avatar.LabelKey));
        Assert.Equal("Barn cat", FarmAvatars.Find("farm-cat")!.EnglishLabel);
        Assert.Equal("Skid-steer loader", FarmAvatars.Find("farm-loader")!.EnglishLabel);
        Assert.Equal("buildings", FarmAvatars.CategoryOf("farm-silo")!.Id);
    }

    [Theory]
    [InlineData("preset:farm-cow", "farm-cow")]
    [InlineData("farm-arun", "farm-arun")]
    [InlineData("preset:farm-unicorn", "farm-unicorn")]
    [InlineData("preset:farm-laughing-cow", "farm-laughing-cow")]
    [InlineData("preset:farm-cow/image", "")]
    [InlineData("preset:farm-cow--hen", "")]
    [InlineData("preset:farm-Cow", "")]
    [InlineData("preset:avatar-3", "")]
    [InlineData("preset:dicebear:identicon:pepper-pebble", "")]
    [InlineData("upload:profile-avatars/1/p/original.webp", "")]
    [InlineData("Preset:farm-cow", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void AWellFormedReferenceCanIdentifyAnIconOutsideTheLegacyCatalog(string? reference, string expected)
        => Assert.Equal(expected, FarmAvatars.ParseId(reference));

    private const string Catalog = """
        {"categories":[{"id":"animals","label":"Tiere","presets":[
          {"id":"farm-laughing-cow","label":"Lachende Kuh","url":"/profile-avatars/farm-laughing-cow.png"}]},
          {"id":"machines","label":"Maschinen","presets":[
          {"id":"farm-red-tractor","label":"Roter Traktor","url":"/profile-avatars/farm-red-tractor.png"}]}]}
        """;

    [Fact]
    public async Task BeforeProfileSelectionTheCatalogIsLocalizedAndCachedOnlyForThisViewerAndLanguage()
    {
        using var wire = new Wire(Catalog);
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://silo.invalid");
        client.SetAccessToken("fixture");
        var owner = client.CaptureIdentityContext();
        var catalog = await client.GetAvatarCatalogAsync(owner, "de-DE");
        Assert.Equal(["Tiere", "Maschinen"], catalog.Select(group => group.Label));
        Assert.Equal("Lachende Kuh", catalog[0].Avatars.Single().Label);
        Assert.Equal("preset:farm-red-tractor", catalog[1].Avatars.Single().Reference);
        Assert.Same(catalog, await client.GetAvatarCatalogAsync(owner, "de-DE"));
        await client.GetAvatarCatalogAsync(owner, "fr");
        client.SetProfile("another");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAvatarCatalogAsync(owner, "fr"));
        await client.GetAvatarCatalogAsync(client.CaptureIdentityContext(), "fr");
        Assert.Equal(["/api/v2/profiles/avatar-catalog?locale=de-DE", "/api/v2/profiles/avatar-catalog?locale=fr",
            "/api/v2/profiles/avatar-catalog?locale=fr"], wire.Paths);
    }

    [Theory]
    [InlineData("machines", "animals")]
    [InlineData("farm-red-tractor", "farm-laughing-cow")]
    [InlineData("Roter Traktor", " ")]
    [InlineData("farm-red-tractor", "farm-../foo")]
    [InlineData("/profile-avatars/", "https://outside.invalid/profile-avatars/")]
    [InlineData("farm-red-tractor.png", "farm-cow.png")]
    [InlineData("categories", "missing")]
    public void BadCatalogsLeaveTheWholeLegacyPickerIntact(string old, string replacement)
    {
        var response = JsonSerializer.Deserialize<JsonElement>(Catalog.Replace(old, replacement));
        Assert.Same(FarmAvatars.Categories, FarmAvatars.FromCatalog(response));
        Assert.Null(FarmAvatars.Find("farm-unicorn"));
    }

    [Theory]
    [InlineData("https://silo.invalid")]
    [InlineData("https://silo.invalid/")]
    public void ThePictureComesFromTheSignedInServer(string server)
    {
        var cow = FarmAvatars.Find("farm-cow")!;
        Assert.Equal("preset:farm-cow", cow.Reference);
        Assert.Equal("https://silo.invalid/profile-avatars/farm-cow.png", cow.Url(server));
    }

    private const string SignedLink = "/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png?exp=1767225600&sig=abc";

    private static FarmAvatar CatalogCow(string imageUrl) => FarmAvatars.FromCatalog(JsonSerializer.Deserialize<JsonElement>(
        """{"categories":[{"id":"animals","label":"Animals","presets":[{"id":"farm-cow","label":"Cow","url":"/profile-avatars/farm-cow.png" IMAGE}]}]}"""
            .Replace(" IMAGE", imageUrl)))[0].Avatars.Single();

    [Fact]
    public void ACatalogsSignedLinkIsThePicture()
        => Assert.Equal("https://silo.invalid" + SignedLink,
            CatalogCow($",\"image_url\":\"{SignedLink}\"").Url("https://silo.invalid"));

    [Theory]
    [InlineData("")] // a server before signed links
    [InlineData(",\"image_url\":\"\"")]
    [InlineData(",\"image_url\":\"https://outside.invalid/api/v2/profile-avatars/farm-cow.a.png\"")]
    [InlineData(",\"image_url\":\"//outside.invalid/farm-cow.png\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-hen.a.png?exp=1&sig=a\"")] // another preset's
    [InlineData(",\"image_url\":7")]
    // Not the one file the route serves: further segments, traversal, or a malformed revision or extension.
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow./../../../admin/x.png\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png/../../x\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png/extra\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow.%2e%2e/x.png\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76.png\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow.5D41402ABC4B2A76B9719D911017C592.png\"")]
    [InlineData(",\"image_url\":\"/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.jpg\"")]
    public void WithoutItsOwnSignedLinkAPresetKeepsThePublicPicture(string imageUrl)
        => Assert.Equal("https://silo.invalid/profile-avatars/farm-cow.png", CatalogCow(imageUrl).Url("https://silo.invalid"));

    [Fact]
    public void ARenewedSignedLinkIsTheSameCachedPicture()
    {
        const string picture = "https://silo.invalid/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png";
        Assert.Equal(ImageService.NormalizeImageUrlForCache(picture + "?exp=1767225600&sig=abc"),
            ImageService.NormalizeImageUrlForCache(picture + "?exp=1767312000&sig=def"));
        // Another revision is another picture.
        Assert.NotEqual(ImageService.NormalizeImageUrlForCache(picture + "?exp=1&sig=a"),
            ImageService.NormalizeImageUrlForCache(picture.Replace("5d41", "ffff") + "?exp=1&sig=a"));
    }

    [Theory]
    [InlineData("/api/v2/profile-avatars/nested/farm-cow.5d41402abc4b2a76b9719d911017c592.png")]
    [InlineData("/media/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png")]
    [InlineData("/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png/thumb")]
    [InlineData("/api/v2/profile-avatars/portrait.png")]
    public void OnlyThePresetRouteItselfIgnoresTheExpiry(string path)
        => Assert.NotEqual(ImageService.NormalizeImageUrlForCache("https://silo.invalid" + path + "?exp=1&sig=a"),
            ImageService.NormalizeImageUrlForCache("https://silo.invalid" + path + "?exp=2&sig=a"));

    [Fact]
    public void OtherQueryParametersStillTellPicturesApart()
    {
        const string picture = "https://silo.invalid/api/v2/profile-avatars/farm-cow.5d41402abc4b2a76b9719d911017c592.png";
        Assert.NotEqual(ImageService.NormalizeImageUrlForCache(picture + "?size=small&exp=1&sig=a"),
            ImageService.NormalizeImageUrlForCache(picture + "?size=large&exp=1&sig=a"));
        Assert.Equal(ImageService.NormalizeImageUrlForCache(picture + "?size=small&exp=1&sig=a"),
            ImageService.NormalizeImageUrlForCache(picture + "?size=small&exp=2&sig=b"));
    }

    [Theory]
    [InlineData("""{"items":[],"farm_avatars_supported":true}""", true)]
    [InlineData("""{"items":[],"farm_avatars_supported":false}""", false)]
    [InlineData("""{"items":[]}""", false)]
    public async Task TheProfileListSaysWhetherPresetsCanBeWritten(string list, bool supported)
    {
        using var wire = new Wire(list);
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://silo.invalid");
        client.SetAccessToken("access");

        Assert.Equal(supported, (await new AuthApi(client).GetProfilesAsync()).FarmAvatarsSupported);
    }

    [Fact]
    public async Task APresetIsWrittenOmittedOrClearedAsTheEditorAsks()
    {
        using var wire = new Wire("""{"id":"p1","name":"Alex","avatar":"preset:farm-cow","avatar_url":"/profile-avatars/farm-cow.png","avatar_source":"preset"}""");
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://silo.invalid");
        client.SetAccessToken("access");
        var api = new AuthApi(client);

        var saved = await api.CreateProfileAsync(new CreateProfileRequest { Name = "Alex", Avatar = "preset:farm-cow" });
        Assert.Equal("https://silo.invalid/profile-avatars/farm-cow.png", saved.AvatarUrl);
        await api.CreateProfileAsync(new CreateProfileRequest { Name = "Alex", Avatar = null });
        await api.UpdateProfileAsync("p1", new CreateProfileRequest { Name = "Alex", Avatar = "preset:farm-pig" });
        await api.UpdateProfileAsync("p1", new CreateProfileRequest { Name = "Alex", Avatar = null });
        await api.UpdateProfileAsync("p1", new CreateProfileRequest { Name = "Alex", Avatar = "" });

        Assert.Equal("preset:farm-cow", wire.Bodies[0].GetProperty("avatar").GetString());
        Assert.False(wire.Bodies[1].TryGetProperty("avatar", out _));
        Assert.Equal("preset:farm-pig", wire.Bodies[2].GetProperty("avatar").GetString());
        Assert.False(wire.Bodies[3].TryGetProperty("avatar", out _));
        Assert.Equal(JsonValueKind.Null, wire.Bodies[4].GetProperty("avatar").ValueKind);
    }

    [Fact]
    public void AnAdminEditLeavesAStoredAvatarAloneUntilAnIconIsChosen()
    {
        var support = new AdminProfileSupport(true, true, true, true);
        foreach (var stored in new[] { "preset:farm-cow", "preset:dicebear:identicon:x", "upload:profile-avatars/1/p/original.webp" })
        {
            var saved = JsonNode.Parse("{\"id\":\"p3\",\"name\":\"Second\",\"avatar\":\"" + stored + "\"}")!.AsObject();
            var draft = AdminProfileDraft.From(saved);
            Assert.False((draft with { Name = "Renamed" }).UpdateBody(saved, support, false).ContainsKey("avatar"));
            Assert.Equal("preset:farm-barn", (draft with { Avatar = "preset:farm-barn" }).UpdateBody(saved, support, false)["avatar"]!.GetValue<string>());
            var cleared = (draft with { Avatar = "" }).UpdateBody(saved, support, false);
            Assert.True(cleared.ContainsKey("avatar"));
            Assert.Null(cleared["avatar"]);
        }
        Assert.False((AdminProfileDraft.From(null) with { Name = "New" }).CreateBody(support, false).ContainsKey("avatar"));
    }

    [Fact]
    public void BothEditorsOfferTheOneFarmPickerAndNoGeneratedAvatarService()
    {
        var viewer = Read("src", "SiloPlayer", "Views", "Dialogs", "ProfileEditorDialog.cs");
        var admin = Read("src", "SiloPlayer", "Views", "Admin", "Users", "AdminUsersProfileForm.cs");
        var picker = Read("src", "SiloPlayer", "Controls", "FarmAvatarPicker.cs");

        Assert.Contains("new FarmAvatarPicker(", viewer);
        Assert.Contains("new FarmAvatarPicker(", admin);
        Assert.Contains("FarmAvatarsSupported", viewer);
        Assert.Contains("web.profiles.editor.presets", picker);
        foreach (var source in new[] { viewer, admin, picker })
            Assert.DoesNotContain("dicebear.com", source, StringComparison.OrdinalIgnoreCase);
    }

    private static string Read(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SiloPlayer.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine([root.FullName, .. parts]));
    }

    private sealed class Wire(string reply) : HttpMessageHandler
    {
        internal List<JsonElement> Bodies { get; } = [];
        internal List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            if (request.Content != null) Bodies.Add(JsonDocument.Parse(await request.Content.ReadAsStringAsync(token)).RootElement.Clone());
            return new(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }
}
