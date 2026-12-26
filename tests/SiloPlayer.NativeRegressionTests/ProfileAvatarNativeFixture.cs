using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;

internal static partial class ProfileAvatarNativeFixture
{
    internal static async Task RunAsync()
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://avatars.invalid");
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "avatar-images", Guid.NewGuid().ToString("N")));
        var replacements = new Dictionary<Type, object>
        {
            [typeof(AuthApi)] = new AuthApi(client), [typeof(SettingsApi)] = new SettingsApi(client),
            [typeof(HttpClient)] = http, [typeof(ImageService)] = images, [typeof(SiloApiClient)] = client,
            [typeof(CatalogApi)] = new CatalogApi(client), [typeof(SiloPlayer.Services.ToastService)] = new SiloPlayer.Services.ToastService(),
        };
        field.SetValue(null, new Services(previous, replacements));
        var owner = new StackPanel(); var window = new Window { Content = owner };
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1000, 900)); window.AppWindow.Show(false);
            var page = new SettingsPage { Width = 900, Height = 650 }; owner.Children.Add(page);
            await Task.Delay(100);
            var method = typeof(SettingsPage).GetMethod("LoadProfilesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)method.Invoke(page, null)!;
            var panel = (StackPanel)page.FindName("ProfileCardsPanel");
            var error = (TextBlock)page.FindName("NoProfilesText");
            Program.Log($"Actual Settings profiles: cards={panel.Children.Count}, message={error.Text}.");
            if (panel.Children.Count != 4 || error.Visibility != Visibility.Collapsed || error.Text.StartsWith("Failed to load", StringComparison.Ordinal))
                throw new InvalidOperationException("Relative or malformed avatar aborted actual Settings profile cards.");
            var converter = new UrlToImageSourceConverter();
            foreach (var url in new[] { "https://avatars.invalid/profile-avatars/preset.svg", "https://avatars.invalid/profile-avatars/first.svg", "https://avatars.invalid/profile-avatars/second.svg" })
            {
                var realAssets = Environment.GetEnvironmentVariable("SILO_NATIVE_AVATAR_REAL_ASSETS") != null;
                if (realAssets && url.EndsWith("second.svg", StringComparison.Ordinal)) continue;
                var source = converter.Convert(url, typeof(ImageSource), null!, "");
                if (source is not SvgImageSource) throw new InvalidOperationException("SVG avatar was passed to the bitmap decoder.");
                var outcome = UrlToImageSourceConverter.GetLoadOutcome((ImageSource)source);
                if (outcome == null || !await outcome.WaitAsync(TimeSpan.FromSeconds(3)))
                    throw new InvalidOperationException("SVG artwork did not publish a successful load outcome.");
                var image = new Image { Source = (ImageSource)source, Width = 72, Height = 72, Stretch = Stretch.Fill };
                owner.Children.Add(image); await Task.Delay(250); image.UpdateLayout();
                var raster = new RenderTargetBitmap(); await raster.RenderAsync(image);
                var pixels = (await raster.GetPixelsAsync()).ToArray(); var matching = 0;
                var blue = url.EndsWith("second.svg", StringComparison.Ordinal);
                for (var i = 0; i + 3 < pixels.Length; i += 4)
                    if (pixels[i + 3] > 200 && (realAssets || (blue
                        ? pixels[i] > 180 && pixels[i + 2] < 100 && pixels[i + 1] < 150
                        : pixels[i + 2] > 180 && pixels[i + 1] < 100 && pixels[i] < 130))) matching++;
                if (matching < 100) throw new InvalidOperationException("Native SVG avatar did not render its own variant's expected pixels.");
                Program.Log($"PASS: native preset/generated SVG avatar renders {matching} expected pixels; realAsset={realAssets}, variant={(blue ? "second" : "first")}.");
                owner.Children.Remove(image);
            }
            var photo = converter.Convert("https://avatars.invalid/photo.png", typeof(ImageSource), null!, "");
            if (photo is not BitmapImage || await UrlToImageSourceConverter.GetLoadOutcome((ImageSource)photo)! != true)
                throw new InvalidOperationException("Uploaded bitmap avatar decoding regressed.");
            var broken = (ImageSource)converter.Convert("https://avatars.invalid/broken.svg", typeof(ImageSource), null!, "");
            if (await UrlToImageSourceConverter.GetLoadOutcome(broken)!.WaitAsync(TimeSpan.FromSeconds(3)))
                throw new InvalidOperationException("Malformed SVG did not publish a failed load outcome for fallback artwork.");
            Program.Log("PASS: actual Settings retains all profiles, malformed avatars do not abort the list, SVG avatars render, and uploaded PNG still decodes.");
            await FarmPickerAsync(window, owner, wire);
        }
        finally { owner.Children.Clear(); await Task.Delay(100); window.Close(); await Task.Delay(50); field.SetValue(null, previous); }
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> values) : IServiceProvider
    { public object? GetService(Type type) => values.GetValueOrDefault(type) ?? fallback.GetService(type); }

    private sealed class Wire : HttpMessageHandler
    {
        /// <summary>Whether the profile list answers <c>farm_avatars_supported</c>.</summary>
        internal bool Farm { get; set; } = true;
        internal SiloPlayer.Core.Models.Auth.Profile? OpeningProfile { get; set; }
        internal string? Catalog { get; set; }
        internal Task? CatalogDelay { get; set; }
        internal List<string> CatalogReads { get; } = [];
        internal System.Collections.Concurrent.ConcurrentBag<string> SignedPictures { get; } = [];
        internal System.Collections.Concurrent.ConcurrentBag<string> ExpiredPictures { get; } = [];
        internal System.Collections.Concurrent.ConcurrentBag<string> PublicPictures { get; } = [];
        internal JsonObject? LastWrite { get; set; }
        internal byte[]? Upload { get; set; }
        internal int Deletes { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host is not ("avatars.invalid" or "signed.avatars.invalid")) throw new InvalidOperationException("External avatar fixture request refused.");
            if (uri.AbsolutePath == "/api/v2/profiles/avatar-catalog")
            {
                var catalog = Catalog;
                if (CatalogDelay is { } delay) await delay.WaitAsync(ct);
                CatalogReads.Add(uri.Query);
                return catalog == null ? new(HttpStatusCode.NotFound)
                    : new(HttpStatusCode.OK) { Content = new StringContent(catalog, Encoding.UTF8, "application/json") };
            }
            if (uri.AbsolutePath.StartsWith("/api/v2/profile-avatars/", StringComparison.Ordinal) && uri.Query.Contains("sig=fixture", StringComparison.Ordinal))
            {
                var preset = uri.AbsolutePath.Split('/')[^1].Split('.')[0];
                var expired = uri.Query.Contains("sig=fixture-expired", StringComparison.Ordinal);
                (expired ? ExpiredPictures : SignedPictures).Add(preset);
                if (!expired && preset != "farm-hen") return FarmAvatarArt.Response("/profile-avatars/" + preset + ".png");
                var rejected = new HttpResponseMessage(HttpStatusCode.NotFound);
                rejected.Headers.CacheControl = new() { NoStore = true };
                return rejected;
            }
            // One picture the server cannot deliver, for the tile that falls back to its name.
            if (uri.AbsolutePath.StartsWith("/profile-avatars/farm-", StringComparison.Ordinal))
            {
                PublicPictures.Add(uri.AbsolutePath);
                return uri.AbsolutePath == "/profile-avatars/farm-hen.png" ? new(HttpStatusCode.NotFound) : FarmAvatarArt.Response(uri.AbsolutePath);
            }
            byte[] bytes; string contentType;
            // The server removes an avatar with a plain 204.
            if (request.Method == HttpMethod.Delete && uri.AbsolutePath.EndsWith("/avatar", StringComparison.Ordinal)) { Deletes++; return new(HttpStatusCode.NoContent); }
            if (request.Method != HttpMethod.Get)
            {
                if (request.Method == HttpMethod.Put && uri.AbsolutePath.EndsWith("/avatar", StringComparison.Ordinal)) Upload = await request.Content!.ReadAsByteArrayAsync(ct);
                else LastWrite = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                bytes = Encoding.UTF8.GetBytes("{\"id\":\"p1\",\"name\":\"Avery\",\"avatar_source\":\"upload\"}"); contentType = "application/json";
            }
            else if (uri.AbsolutePath == "/api/v2/profiles" && OpeningProfile is { } profile)
            {
                OpeningProfile = null;
                bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    items = new[] { profile }, avatar_upload_enabled = true, max_profiles = 10, farm_avatars_supported = Farm,
                }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower });
                contentType = "application/json";
            }
            else if (uri.AbsolutePath.EndsWith(".svg", StringComparison.Ordinal))
            {
                var color = uri.AbsolutePath.EndsWith("second.svg", StringComparison.Ordinal) ? "#2244ee" : "#ed3344";
                bytes = Encoding.UTF8.GetBytes(uri.AbsolutePath == "/broken.svg" ? "not an SVG" : "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\"><rect width=\"64\" height=\"64\" fill=\"" + color + "\"/></svg>"); contentType = "image/svg+xml";
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_AVATAR_REAL_ASSETS") is { } assets && uri.AbsolutePath != "/broken.svg")
                    bytes = File.ReadAllBytes(Path.Combine(assets, "avatar-3.svg"));
            }
            else if (uri.AbsolutePath.EndsWith("photo.png", StringComparison.Ordinal))
            { bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a2ioAAAAASUVORK5CYII="); contentType = "image/png"; }
            else
            {
                var body = uri.AbsolutePath.EndsWith("/profiles", StringComparison.Ordinal)
                    ? "{\"items\":[{\"id\":\"primary-fixture\",\"name\":\"Preset\",\"avatar_url\":\"/profile-avatars/preset.svg\"},{\"id\":\"generated\",\"name\":\"Generated\",\"avatar_url\":\"/profile-avatars/first.svg\"},{\"id\":\"bad\",\"name\":\"Malformed\",\"avatar_url\":\"http://[\"},{\"id\":\"photo\",\"name\":\"Photo\",\"avatar_url\":\"/photo.png\"}],\"avatar_upload_enabled\":true,\"max_profiles\":10,\"farm_avatars_supported\":" + (Farm ? "true" : "false") + "}"
                    : "{\"items\":[]}";
                bytes = Encoding.UTF8.GetBytes(body); contentType = "application/json";
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new(contentType); return response;
        }
    }
}
