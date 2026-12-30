using System.Collections.Concurrent;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using SiloPlayer.Core.Services.Wrapped;
using Windows.UI;

/// <summary>An invented year with drawn posters and stills, and the server that answers with it.</summary>
internal static class WrappedFixtureData
{
    internal const string Host = "https://wrapped-native.invalid";
    private const double Hour = 3600;
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal enum Kind { Rich, NoArt, BrokenArt, LongTitles, Empty }

    private static readonly Dictionary<string, string> Long = new()
    {
        ["Glass Harbor"] = "The Extraordinary Travels of a Very Small Lighthouse Keeper", ["Ember Ridge"] = "Midnight on the Transcontinental Express",
        ["The Night Shift"] = "Everything We Forgot to Say Before the Last Train Left the Station", ["North Relay"] = "The Unabridged Chronicles of the Northern Relay Station",
        ["Quiet Orchard"] = "A Quiet Orchard at the Far End of an Even Quieter Road", ["Harbor Lights"] = "Harbor Lights and Other Reasons to Stay",
        ["Mira Vale"] = "Maximiliana Konstantinopolous-Featherstonehaugh",
    };

    private static WrappedTitle Title(Kind kind, string name, string type, int year, double hours, int? episodes = null, string? day = null, int? month = null, int? watches = null)
    {
        var art = Uri.EscapeDataString(name);
        return new()
        {
            Title = kind == Kind.LongTitles && Long.TryGetValue(name, out var longer) ? longer : name, Kind = type, Year = year, WatchSeconds = hours * Hour, Episodes = episodes, Day = day, Month = month, Watches = watches,
            PosterUrl = kind switch { Kind.NoArt => null, Kind.BrokenArt => "/art/missing/" + art, _ => "/art/poster/" + art },
            BackdropUrl = kind switch { Kind.NoArt => null, Kind.BrokenArt => "/art/missing/still-" + art, _ => "/art/still/" + art },
        };
    }

    internal static string Report(Kind kind, int year = 2026)
    {
        if (kind == Kind.Empty) return JsonSerializer.Serialize(new WrappedReport { Year = year, Tz = "UTC", Months = [.. new double[12]], Imports = [] }, Snake);
        WrappedTitle T(string name, string type, int released, double hours, int? episodes = null, string? day = null, int? month = null, int? watches = null) => Title(kind, name, type, released, hours, episodes, day, month, watches);
        double[] months = [31, 22.5, 40, 18, 9, 26, 0, 14, 33, 47.5, 38, 29];
        return JsonSerializer.Serialize(new WrappedReport
        {
            Year = year, Tz = "America/New_York", WatchSeconds = months.Sum() * Hour, Estimated = true, ActiveDays = 214, BusiestDay = year + "-10-18", BusiestDaySeconds = 9.4 * Hour,
            Months = [.. months.Select(hours => hours * Hour)], Movies = 38, Episodes = 246, FirstWatchedAt = "2024-03-09T18:20:00.000Z",
            Imports = [new() { Source = "plex", CompletedAt = "2024-03-02T17:00:00.000Z" }, new() { Source = "jellyfin", CompletedAt = "2024-06-21T09:00:00.000Z" }],
            OriginTitle = T("Harbor Lights", "series", 2019, 0),
            FirstTitle = T("Ember Ridge", "movie", 2023, 2.1, day: year + "-01-02"), LatestTitle = T("Quiet Orchard", "series", 2021, 24, 31, year + "-12-28"),
            TopSeries = [T("North Relay", "series", 2025, 61.4, 52), T("Quiet Orchard", "series", 2021, 24, 31), T("Harbor Lights", "series", 2019, 17.5, 22)],
            TopMovies = [T("Glass Harbor", "movie", 1996, 8.2), T("Ember Ridge", "movie", 2023, 4.3), T("The Night Shift", "movie", 2024, 2.2)],
            EpisodeRun = T("North Relay", "series", 2025, 7.9, 9, year + "-10-18"), Rewatch = T("Glass Harbor", "movie", 1996, 8.2, watches: 4),
            Actor = kind == Kind.LongTitles ? Long["Mira Vale"] : "Mira Vale", ActorTitles = 7,
            ActorPhotoUrl = kind switch { Kind.NoArt => null, Kind.BrokenArt => "/art/missing/actor", _ => "/art/portrait/Mira" },
            ActorWorks = [T("Glass Harbor", "movie", 1996, 8.2), T("North Relay", "series", 2025, 61.4), T("The Night Shift", "movie", 2024, 2.2), T("Quiet Orchard", "series", 2021, 24)],
            Genre = "Science Fiction", GenreTitle = T("North Relay", "series", 2025, 61.4), Decade = 2020, DecadeTitle = T("Ember Ridge", "movie", 2023, 4.3),
            LongestStreak = 19, StreakStart = year + "-10-04", StreakTitle = T("North Relay", "series", 2025, 30), UsualHour = 20,
            PremiereTitle = T("North Relay", "series", 2025, 61.4, 11), PremiereEpisodes = 14, SeasonTitle = T("Quiet Orchard", "series", 2021, 24, 10), SeasonNumber = 2, SeasonDays = 4,
            Series = 23, SeriesSampled = 6, Weekday = 7, WeekdaySeconds = 71.5 * Hour,
            MonthlyWinners =
            [
                T("Ember Ridge", "movie", 2023, 4.3, month: 1), T("Harbor Lights", "series", 2019, 12, 14, month: 2), T("North Relay", "series", 2025, 21, 18, month: 3), T("Glass Harbor", "movie", 1996, 6.1, month: 4),
                T("The Night Shift", "movie", 2024, 2.2, month: 5), T("Quiet Orchard", "series", 2021, 12, 16, month: 6), T("Harbor Lights", "series", 2019, 5.5, 8, month: 8), T("Quiet Orchard", "series", 2021, 11.9, 15, month: 9),
                T("North Relay", "series", 2025, 26.2, 22, month: 10), T("North Relay", "series", 2025, 14.2, 12, month: 11), T("Glass Harbor", "movie", 1996, 2.1, month: 12),
            ],
        }, Snake);
    }

    // ----- The server ----------------------------------------------------------------------------------------------------

    internal sealed class Wire : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Requests = new();
        internal Kind Tells = Kind.Rich;
        internal string? Capabilities = """{"revision":"1","state":"available","allowed":true,"invitations":true}""";
        internal string Invitation = "prompt";
        internal bool Introduced = true, FailReport;
        internal int? ReportYear;
        internal TaskCompletionSource? HoldReport, HoldClaim;
        internal int Count(string start) => Requests.Count(request => request.StartsWith(start, StringComparison.Ordinal));
        internal string[] Claims => [.. Requests.Where(request => request.StartsWith("POST /api/v2/history/wrapped/invitation", StringComparison.Ordinal))];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => await AnswerAsync(request) ?? new(HttpStatusCode.NotFound) { Content = new StringContent("{\"status\":404}", Encoding.UTF8, "application/json") };

        internal async Task<HttpResponseMessage?> AnswerAsync(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/art/", StringComparison.Ordinal))
            {
                await Task.Delay(60).ConfigureAwait(false);
                if (path.StartsWith("/art/missing", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(await Art(path).ConfigureAwait(false)) { Headers = { ContentType = new("image/png") } } };
            }
            if (!path.StartsWith("/api/v2/history/wrapped", StringComparison.Ordinal) && path != "/api/v2/onboarding/state") return null;
            var body = request.Content == null ? "" : " " + await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            Requests.Enqueue(request.Method + " " + request.RequestUri.PathAndQuery + body);
            if (path == "/api/v2/onboarding/state") return Json(Introduced ? """{"tour_id":"t","done":true}""" : """{"tour_id":"t","done":false}""");
            if (path.EndsWith("/capabilities", StringComparison.Ordinal)) return Capabilities == null ? null : Json(Capabilities);
            if (path.EndsWith("/invitation", StringComparison.Ordinal))
            {
                if (HoldClaim is { } claim) await claim.Task.ConfigureAwait(false);
                return Json("{\"state\":\"" + (body.Contains("claim", StringComparison.Ordinal) ? Invitation : "hidden") + "\"}");
            }
            if (HoldReport is { } hold) await hold.Task.ConfigureAwait(false);
            if (FailReport) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"status\":503}", Encoding.UTF8, "application/json") };
            var year = request.RequestUri.Query.TrimStart('?').Split('&').Single(part => part.StartsWith("year=", StringComparison.Ordinal));
            return Json(Report(Tells, ReportYear ?? int.Parse(year.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture)));
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    // ----- Pictures ------------------------------------------------------------------------------------------------------

    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> Pictures = new();
    private static Task<byte[]> Art(string path) => Pictures.GetOrAdd(path, key => new(() => DrawAsync(key))).Value;

    private static async Task<byte[]> DrawAsync(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var name = Uri.UnescapeDataString(parts[^1]);
        var (width, height) = parts[1] == "still" ? (1600f, 900f) : (400f, 600f);
        var device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, width, height, 96);
        using (var ds = target.CreateDrawingSession())
        {
            if (parts[1] == "portrait") Portrait(device, ds, width, height);
            else
            {
                Scene(device, ds, name, width, height);
                if (parts[1] == "poster") Lettering(device, ds, name, width, height);
            }
        }
        using var stream = new MemoryStream();
        await target.SaveAsync(stream.AsRandomAccessStream(), CanvasBitmapFileFormat.Png);
        return stream.ToArray();
    }

    private static Color C(uint rgb, byte alpha = 255) => Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static void Sky(CanvasDevice device, CanvasDrawingSession ds, float w, float h, params (float At, uint Color)[] stops)
    {
        using var brush = new CanvasLinearGradientBrush(device, [.. stops.Select(stop => new CanvasGradientStop(stop.At, C(stop.Color)))]) { StartPoint = default, EndPoint = new(0, h) };
        ds.FillRectangle(0, 0, w, h, brush);
    }

    private static void Shine(CanvasDevice device, CanvasDrawingSession ds, float x, float y, float radius, uint color, byte strength)
    {
        using var glow = new CanvasRadialGradientBrush(device, C(color, strength), C(color, 0)) { Center = new(x, y), RadiusX = radius, RadiusY = radius };
        ds.FillCircle(x, y, radius, glow);
    }

    private static void Ridge(CanvasDevice device, CanvasDrawingSession ds, Random random, float w, float h, float level, float rough, uint color)
    {
        using var path = new CanvasPathBuilder(device);
        path.BeginFigure(0, h);
        var (a, b, c) = (random.NextSingle() * 6, random.NextSingle() * 6, random.NextSingle() * 6);
        for (var x = 0f; x <= w; x += w / 160)
        {
            var t = x / w * 6;
            path.AddLine(x, level + rough * (MathF.Sin(t * 1.3f + a) * .6f + MathF.Sin(t * 3.7f + b) * .28f + MathF.Abs(MathF.Sin(t * 7.9f + c)) * -.18f));
        }
        path.AddLine(w, h);
        path.EndFigure(CanvasFigureLoop.Closed);
        using var shape = CanvasGeometry.CreatePath(path);
        ds.FillGeometry(shape, C(color));
    }

    private static void Scene(CanvasDevice device, CanvasDrawingSession ds, string name, float w, float h)
    {
        var random = new Random(name.Sum(letter => letter));
        switch (name)
        {
            case "Glass Harbor":
            case "Harbor Lights":
            {
                var night = name == "Harbor Lights";
                Sky(device, ds, w, h, night ? [(0, 0x0B1630), (.5f, 0x27406B), (1, 0x0A1222)] : [(0, 0x274B6D), (.38f, 0xE9A56B), (.52f, 0xF6D9A8), (.56f, 0x3E6E86), (1, 0x0C2433)]);
                var horizon = h * .55f;
                Shine(device, ds, w * .62f, horizon * .82f, w * .28f, night ? 0xDCE6FFu : 0xFFF0C8u, 210);
                ds.FillCircle(w * .62f, horizon * .82f, h * .045f, C(night ? 0xF4F6FFu : 0xFFF6DEu));
                Ridge(device, ds, random, w, horizon, horizon - h * .05f, h * .05f, night ? 0x122038u : 0x35566Cu);
                for (var line = 0; line < 60; line++)
                {
                    var y = horizon + (h - horizon) * line / 60;
                    var spread = w * (.03f + .22f * line / 60);
                    ds.FillRectangle(w * .62f - spread * random.NextSingle(), y, spread * (1 + random.NextSingle()), 2, C(night ? 0xBCD0FFu : 0xFFE1A8u, 90));
                }
                // A lighthouse on its rock.
                Ridge(device, ds, random, w * .42f, h, h * .72f, h * .06f, 0x0A141C);
                ds.FillRectangle(w * .17f, h * .34f, w * .035f, h * .38f, C(0xE8E3D8)); ds.FillRectangle(w * .17f, h * .44f, w * .035f, h * .05f, C(0xB5412F)); ds.FillRectangle(w * .17f, h * .56f, w * .035f, h * .05f, C(0xB5412F));
                ds.FillRectangle(w * .164f, h * .31f, w * .047f, h * .035f, C(0x222A30));
                Shine(device, ds, w * .187f, h * .33f, h * .12f, 0xFFE9A0, 230);
                break;
            }
            case "The Night Shift":
            {
                Sky(device, ds, w, h, (0, 0x0A0F24), (.55f, 0x3B2351), (.8f, 0xA2415A), (1, 0x1A1020));
                Shine(device, ds, w * .75f, h * .22f, w * .2f, 0xFFD9E8, 130);
                foreach (var (depth, tint) in new[] { (.42f, 0x2A2145u), (.55f, 0x18142Fu), (.68f, 0x0B0A1Au) })
                    for (var x = 0f; x < w;)
                    {
                        var (wide, top) = (w * (.03f + .05f * random.NextSingle()), h * (depth + .22f * random.NextSingle()));
                        ds.FillRectangle(x, top, wide, h - top, C(tint));
                        for (var wy = top + 10; wy < h; wy += h * .02f)
                            for (var wx = x + 5; wx < x + wide - 7; wx += h * .016f)
                                if (random.NextSingle() < .3f) ds.FillRectangle(wx, wy, h * .006f, h * .009f, C(random.NextSingle() < .7f ? 0xFFD27Au : 0x9FD6FFu, 200));
                        x += wide + 2;
                    }
                break;
            }
            case "North Relay":
            {
                Sky(device, ds, w, h, (0, 0x05060F), (.6f, 0x101E3F), (1, 0x1B2B52));
                for (var star = 0; star < 420; star++) ds.FillCircle(random.NextSingle() * w, random.NextSingle() * h * .8f, random.NextSingle() * 1.6f, C(0xFFFFFF, (byte)random.Next(70, 230)));
                for (var band = 0; band < 14; band++) Shine(device, ds, w * (.1f + band * .06f), h * (.24f + .05f * MathF.Sin(band)), h * .22f, band % 2 == 0 ? 0x39E6A5u : 0x3FA0FFu, 46);
                Shine(device, ds, w * .72f, h * .3f, h * .36f, 0x7BB7FF, 90);
                using (var planet = new CanvasRadialGradientBrush(device, C(0xF3C99A), C(0x5A2B3D)) { Center = new(w * .68f, h * .24f), RadiusX = h * .3f, RadiusY = h * .3f }) ds.FillCircle(w * .72f, h * .3f, h * .17f, planet);
                Ridge(device, ds, random, w, h, h * .8f, h * .08f, 0x0A1024); Ridge(device, ds, random, w, h, h * .9f, h * .05f, 0x04060E);
                ds.FillRectangle(w * .3f, h * .42f, h * .008f, h * .42f, C(0xC9D6EA)); ds.DrawEllipse(w * .3f, h * .42f, h * .1f, h * .035f, C(0xC9D6EA), h * .007f); Shine(device, ds, w * .3f, h * .42f, h * .05f, 0xFF5A5A, 255);
                break;
            }
            case "Quiet Orchard":
            {
                Sky(device, ds, w, h, (0, 0xA9BFB4), (.5f, 0xE6DFC1), (1, 0x51694B));
                Shine(device, ds, w * .3f, h * .3f, w * .3f, 0xFFF7D6, 220);
                foreach (var (level, tint, size) in new[] { (.56f, 0x8AA58Eu, .2f), (.68f, 0x5B7D60u, .28f), (.84f, 0x2B4632u, .4f) })
                {
                    for (var x = -.02f * w; x < w * 1.02f; x += h * size * .28f)
                    {
                        var (tall, foot) = (h * size * (.8f + .4f * random.NextSingle()), h * level + h * .04f);
                        for (var tier = 0; tier < 4; tier++)
                        {
                            var (top, half) = (foot - tall + tall * .2f * tier, tall * (.08f + .055f * tier));
                            using var branch = CanvasGeometry.CreatePolygon(device, [new Vector2(x, top), new(x + half, top + tall * .36f), new(x - half, top + tall * .36f)]);
                            ds.FillGeometry(branch, C(tint));
                        }
                    }
                    ds.FillRectangle(0, h * level + h * .02f, w, h, C(tint));
                }
                break;
            }
            default:
            {
                Sky(device, ds, w, h, (0, 0x2B1B45), (.42f, 0xC2455A), (.62f, 0xF7A04B), (1, 0x2A1622));
                Shine(device, ds, w * .56f, h * .5f, w * .42f, 0xFFE0A0, 200);
                ds.FillCircle(w * .56f, h * .5f, h * .07f, C(0xFFF2CF));
                foreach (var (level, tint) in new[] { (.56f, 0x8C3B55u), (.66f, 0x5D2747u), (.77f, 0x351936u), (.89f, 0x160C1Du) }) Ridge(device, ds, random, w, h, h * level, h * .09f, tint);
                break;
            }
        }
    }

    private static void Lettering(CanvasDevice device, CanvasDrawingSession ds, string name, float w, float h)
    {
        using (var fade = new CanvasLinearGradientBrush(device, C(0, 0), C(0, 210)) { StartPoint = new(0, h * .55f), EndPoint = new(0, h) }) ds.FillRectangle(0, h * .55f, w, h * .45f, fade);
        var face = name switch { "North Relay" => "Bahnschrift", "Glass Harbor" or "Quiet Orchard" => "Georgia", "The Night Shift" => "Impact", _ => "Segoe UI" };
        using var format = new CanvasTextFormat { FontFamily = face, FontSize = 50, FontWeight = new(face == "Segoe UI" ? (ushort)900 : (ushort)700), HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Bottom, LineSpacing = 50, LineSpacingMode = CanvasLineSpacingMode.Uniform, LineSpacingBaseline = 40 };
        ds.DrawText(name.ToUpperInvariant(), new Windows.Foundation.Rect(24, 0, w - 48, h - 74), C(0xFFF8EA), format);
        using var small = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 13, HorizontalAlignment = CanvasHorizontalAlignment.Center };
        ds.DrawText("A SILVER FERN PICTURES PRODUCTION", new Windows.Foundation.Rect(20, h - 54, w - 40, 20), C(0xFFFFFF, 170), small);
        ds.DrawText("ONLY IN THEATERS", new Windows.Foundation.Rect(20, h - 34, w - 40, 20), C(0xFFFFFF, 130), small);
    }

    private static void Portrait(CanvasDevice device, CanvasDrawingSession ds, float w, float h)
    {
        Sky(device, ds, w, h, (0, 0x6D7C88), (.7f, 0x323C46), (1, 0x1A2026));
        Shine(device, ds, w * .78f, h * .2f, w * .8f, 0xFFE3BE, 150);
        ds.FillEllipse(w * .5f, h * 1.02f, w * .47f, h * .32f, C(0x20262E));
        ds.FillRoundedRectangle(w * .42f, h * .52f, w * .16f, h * .24f, 26, 26, C(0xB98367));
        ds.FillEllipse(w * .5f, h * .38f, w * .29f, h * .235f, C(0x2A1A16));
        ds.FillRoundedRectangle(w * .22f, h * .36f, w * .16f, h * .32f, 40, 40, C(0x2A1A16)); ds.FillRoundedRectangle(w * .62f, h * .36f, w * .16f, h * .32f, 40, 40, C(0x2A1A16));
        ds.FillEllipse(w * .5f, h * .41f, w * .19f, h * .175f, C(0xD6A283));
        Shine(device, ds, w * .6f, h * .38f, w * .16f, 0xFFD9B8, 150);
        ds.FillEllipse(w * .43f, h * .4f, 11, 6, C(0xF7F1EC)); ds.FillEllipse(w * .57f, h * .4f, 11, 6, C(0xF7F1EC)); ds.FillCircle(w * .43f, h * .4f, 5.5f, C(0x2B1D18)); ds.FillCircle(w * .57f, h * .4f, 5.5f, C(0x2B1D18));
        ds.DrawLine(w * .39f, h * .376f, w * .465f, h * .372f, C(0x2A1A16), 5); ds.DrawLine(w * .535f, h * .372f, w * .61f, h * .376f, C(0x2A1A16), 5);
        ds.FillEllipse(w * .5f, h * .5f, 24, 7, C(0xA8483F)); ds.DrawLine(w * .5f, h * .41f, w * .515f, h * .455f, C(0xB98367), 4);
    }
}
