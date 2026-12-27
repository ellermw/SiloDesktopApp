using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Services;
using SiloPlayer.Views;
using Windows.Foundation;

/// <summary>
/// Poster badges the server defines (official #6447): every card kind draws them after the built-in ones, a picture
/// never moves anything when it arrives, and the profile's settings change them live.
/// </summary>
internal static class CustomCardOverlaysNativeFixture
{
    // Three small drawn WebP images: a 150x50 wordmark, a 40x40 star and a 60x60 medal.
    internal static readonly byte[] Logo = Convert.FromBase64String("UklGRgQFAABXRUJQVlA4WAoAAAAAAAAAlQAAMQAAVlA4IOYEAABwGgCdASqWADIAPtFcqE0oJSQiJnn8uQAaCWoA1Ad6fIebRY2yFHv7atAHoG2xnmJ83H0k+gB/Wf8P6xHq5ehB5bPs1f3b/l5VVuSxYgR1mPuXE4OKfqAvnm1pVpqPl/h15kU78iakpkDJTMuLqSrST0qUvgRw4tn/CXy7qCX/UjSBR+iqyjmUtzPdxIRFsY2GTeoAgUIis2QGFJllSN45qNkO4NGoBPn7dTphBs5HBxNmLiT83Z5QzNmNqn1wQmRObIDYy0h3duIYslyUuJwwErY9avtnn7ee7N+AAP7u6d//6J9/on3+ifefh/4Mf36m+Pd89dNCmif7jprzs483e90lxlVwmNUcsfWVY2/aDZtyrVu4k2Nrh5YznzBsmmsmHZxgaWJpf1ZFG/j7uacy8W4fC/I0RrnGoqgvpHb8qX0hEQ7KSOD8N0sgBHbPVF8XsgGsp8AcUm4Yv/Og+j2/nBYzAy5J6Y7szn4IadQ88UBay+jvSaIR0pTQeoi5UiFJA5wihC9Dpl9VqOx64C3HqjgUP4t/4j5BgoaB9lOu9W/rXVGxNlWd9zKQRpj0mLIRTOvMjil3ZPemfv67ZC907d7icJ53xcz8dChzxvRvNsZsG/6OntDhkreRF93xbsjKaVgEqIupIKLs0CHqGZjXdXz/8nWKsY3hm7sNu7jVyeezliSebN906yAWz2zu8V/iuJK4hpbWedGECLdKKAj5/6eEFfE2Vo/+Th/RNtZ9iTI9K+jNHBC3WZyVH0gCNACa4OpfCp+Na+eXJ01A1FZSAc1KujLKhxVe9KYXpmHCmCf3MpB9yeRoH1Mjnonc1fLljQPgtyo+HaesCoUGbIS0RRDtdxZeyNjfWgoQSYJEis0jqhyqHOyNL9VRuJi527CLHdTD8i25EXE9VlWEkSE25brrOKZt/11PrE5OlmS9PE7YhY2nWoDz7Uo66Lb4w8zQJmuDHbn13+KNez98NLoQ/BePtHwINv1VsI4s/Xuae43GqGLcP2mbVcGuRkK5K60+5GUIhc3Nu0INiMK0zXQSV7n5BccIxLwnqWR7g7WKWOYDAv4y7AzCtCJzzeADirJKT55fVx2+nXoEzC+R0cCknl/j4BDfj/751xP8fLL78YwLHbtH3eVKkD2PBhCu4qGk4uGY4tXqJewvKGaIJK3Sg8FmGdleJDkB+6LkiQswlBZReynhWKxCPij9RS9BngJnMoXWUuwXjs4OIxIaxfChGPqGtSYfZmaXTSsPoyEAAmrxNm+cF7xvoX460Ehl56qlHtfedMiHha8NYMTbV9bzfKRXVRkLypMqhGTVdiHZ3EnWmWefPer80u5cebjDpZ28kXJW8gZ2OHDlcvQk1e+Yezm7X+Xrx39XJzIgD3a2LyWeEE1JKfgJZ9SF6JF5QF9DiOIvplJN60SZBF6yJiyV69h9Q+2FN2jhUUN0svv2hU2sRAnQzQ9Rp90X+JPSPsL9QQdNiTO6WNSXbTssrmwMQbUzQlaD1oes2zSxJS/ACxywYiKIN09w1aGijt+ituEwecVSXdSCdjebieNTRHZSLN/7XmEnUF5g1QxlH5BYqgkX4rehN9b84l5CtJOTvQXUO929bZvoygts4i/1jo+YyWSOSyLE3hFR41b6ZRm5HssidoPvTKbJ+vXvCWZTcuAAAAAAAAA=");
    internal static readonly byte[] Star = Convert.FromBase64String("UklGRqACAABXRUJQVlA4WAoAAAAQAAAAJwAAJwAAQUxQSGgBAAANkEPbtqk9+7fv++1KlY3Stu3/j23btu1UGV+VL5Vt23Z+2+/77nk3qCNiAvAn+/feEaQCe8XQL+463CtEKgwiVEJUABV7RbANB5LP1wtQCsCgeK8AdQBQIUAgBvu3PlGsQgZDtyqlXyhXfLhXoXTI20WoiKwYkxiTmIEGzGxvqG9oqG+o/61pZrHEzMAfnMckxiQmWTbXNxxYDGCh2zgoa2ax6g0GL7h4xFKR34XQeGrSYS8F7pRBy7dZk/LJjq2C1m0Vjiv1STrHfwPvuhPH7Qi+ZYHw/PA9QVyX60D6OWVTGMeVsaB2AafLByov8LpaPCKK50K8mihBFMNwvsgLHSRRkP86pHe7vYxRxGmSBLm9i4FJ0ysGIV5N974UAOrHvj7gSuZiDvRs3Az500NHjtCB19dvBCnAs2Jo2Tz1+n5PpKkI4ruWHYH2V6qLJyWr+fStfcHdMffk2S+9fOGgvDcC/G34XwVWUDggEgEAABAHAJ0BKigAKAA+0VCkTCg/o6Ix0z378BoJbADFEY3aHiFObyAbYDzAY476AHSR/uP6SoKuKnUKVyOpV4H9rSwEAP7o8D//5eTkuMT9xTr1qG3vsofLzawY8Y+pwKoiaTpek//8hj/+Rw//8eigBWOMjFZ/CeyZ3kLCGb63zAG6mm5+7FitI7WVCsvCAYn12PrZX3A3dd7aK1fz06jyAGbmTOEnaJXo9h2WqsH2Qq3PQcyIyiM/NHOXiWz3be1z5+jqWl0p3o3dv+dBXlnq7dilF3VSnzqZkEcP9Rv+GQVedN2JyxztQdPQ0mRxQvU8DlSWeYRcsC3/FT//5txM5FG6cmFIhOJsDwisCgXqd4UAAAA=");
    internal static readonly byte[] Medal = Convert.FromBase64String("UklGRooDAABXRUJQVlA4WAoAAAAQAAAAOwAAOwAAQUxQSPABAAANkETbtmlHO7aT7z9GWLZt27Zt27Zt27Zt9uLkxbbxcE6hGxETgD9xgyZ6tUqtQoQgRAQ/eErIrGGXTihWpVarDE28L55/mk3CeUE/SNd37lr28IpYxWwmjoTMrkNG79mSqoj50OlQ0GVmtzUHsuTTnoLCuoWlOsfIVWkflK+zdegneTrMBEXP46uvyGAytxpo2p54u1xa10qgarL0yxkpFaeC8KFNn8S5HwRlm9NDosRYnwJt45buWSImgXq9WuuKcxxDDjN3xRczBfSdB28sStWHASYeii9iDjg6j15ZyKIfC4zaVagpeDqVfgWgFRN0usStFLiWNPmFWmxQ6xU8+Xj6c9KEQ/N38vSHJyve4Ro24f9d/sCnSmw+AffLaJmE/wIyb3ZgchkALnVicqnQ/eqOLBLfFMrcN5rFDhS5YqwTg4i9RSXsmMVgJYrd2EdNzv9mcekrF5FbDJG7DW2J3YwQk9t3QSlSvxdCdMKAE7aE4vtD4u+1++jk9IHkk4EzySyFjLN+nrQlkdIbsl5ZfdyTgH9fyPxp6NY6ir0YD9ljOpdcpFMkdPEvKJh1cHXXWS6yxa4+B4VTt+4ePcRVlpidB0AwdsXhsl076yWEXLrwFUSzn56/6N3EoFKrVYgQIoSgu4Gg/fRBcIQgREBhVlA4IHQBAACwCQCdASo8ADwAPtFWok2oJCKiM/GpWQAaCWwAyXv8e3ccTtsQ45wG2T8wH6gfsB2IvQA6RT0AOkfBEQXSrxHsRoamg4f89njwk0J/BXw0HlWG0C4+IAD++l+gDNwGT9+Je7BpMX+2FZWAHQYWW1ToGH5Hy9/9zz8S6j72cFd+uTBg/b9V4tOL8pw3fgn//3pr8tRb2xmG/rBRiQLuZm40Xvtf+dwm1hAlwnd2/4jiuushvOW3unUjq761fa1PBAUCWMPpf8g1LvM622xbLRmiulGl7DWsjMWbCNQfd175cEgdaDZIZvjH0T/+KVTKEdDqGHkPQO0Y8Bta3/5Gt4T3/1pdgjwJkbZUB6F7Um+L36O4sFTL92g1XmTXiwP71Mp3KGjV4nXYXsrgyh/gAuHjU5L9F/eeYhfa6SkvT1x9NaSxZcc2+K0LensP1RQN+8Qp+e0N+1/4t5rWudXvoBev01vv9LUn10HEzCFpw7NKI2cAAAA=");
    internal static string Ref(byte[] image) => Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant() + ".webp";
    internal static readonly object[] Library =
    [
        new { @ref = Ref(Logo), name = "Award wordmark", width = 150, height = 50, url = "https://outside.invalid/not-used" },
        new { @ref = Ref(Star), name = "Star", width = 40, height = 40, url = "https://outside.invalid/not-used" },
        new { @ref = Ref(Medal), name = "First place medal", width = 60, height = 60, url = "https://outside.invalid/not-used" },
    ];

    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly FieldInfo Services = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly List<string> Failures = [];

    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        Failures.Clear();
        var previous = (IServiceProvider)Services.GetValue(null)!;
        var surface = new StackPanel { Width = 1000, Spacing = 16, Padding = new Thickness(12), Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 24, 28, 38)) };
        parent.Children.Insert(0, surface);
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://custom-overlays.invalid"); client.SetProfile("custom-overlays", "synthetic-profile-token");
        var service = new CardOverlayService(new SettingsApi(client));
        Services.SetValue(null, new FixtureServices(previous, service, client));
        try
        {
            await service.EnsureLoadedAsync();
            await PicturesHoldTheirPlaceAsync(surface, wire);
            foreach (var preset in new[] { "classic", "plate", "band", "minimal", "vibrant" }) await CardsAsync(surface, service, preset);
            await LimitAndSwitchesAsync(surface, service, wire);
            await GridCostAsync(surface, service, wire);
            await SettingsAsync(surface, service, wire, client);
            await OlderServerAsync(surface, service, wire);
            await FailedPictureAsync(surface, service, wire, client);
        }
        finally
        {
            surface.Children.Clear();
            parent.Children.Remove(surface);
            await Task.Delay(100);
            Services.SetValue(null, previous);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Custom card overlays: " + string.Join("; ", Failures));
    }

    private static MediaItem Item(string id = "one", bool ribbons = true) => new()
    {
        ContentId = "custom-overlays-" + id, Type = "movie", Title = "Custom badges", Year = 2026, RatingImdb = 8.7,
        OverlaySummary = new() { Resolution = "2160p" }, UserState = new(),
        CustomOverlays = !ribbons ? null :
        [
            new() { Id = "custom:festival", Value = "Palme d'Or" }, new() { Id = "custom:top-250", Rank = 14 }, new() { Id = "custom:award" },
            new() { Id = "custom:chart", Rank = 1 }, new() { Id = "custom:staff-pick" }, new() { Id = "custom:unknown", Value = "Never drawn" }, new() { Id = "custom:hidden" },
        ],
    };

    // Everything is measured while the pictures are still on their way, then again once they are there.
    private static async Task PicturesHoldTheirPlaceAsync(StackPanel surface, Wire wire)
    {
        surface.Children.Clear();
        wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20 };
        surface.Children.Add(row);
        var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item() }; poster.SetCatalogGridLayout(185);
        var wide = new LandscapeCard { MediaItem = Item() };
        var library = new LibraryGridCard(); library.Bind(Item(), null);
        row.Children.Add(poster); row.Children.Add(wide); row.Children.Add(library);
        var cards = new (string Name, FrameworkElement Card)[] { ("poster", poster), ("wide", wide), ("library", library) };
        await Until(() => wire.ImageReads > 0 && cards.All(card => Badges(card.Card).Count > 0));
        await Pause(surface);
        await MediaParityNativeFixture.CaptureAsync(surface, "custom-overlays-before-pictures.png");
        var before = cards.Select(card => Bounds(card.Card)).ToArray();
        foreach (var (name, card) in cards)
        {
            var award = Badge(card, "custom:award");
            Check(award is { Child: Image { Source: null } } && Math.Abs(award.ActualWidth - 3 * award.ActualHeight) < 1.5 && award.ActualHeight > 10, name + ": a picture badge has its picture's place before the picture");
            Check(!Texts(card).Contains("Academy Award") && !Texts(card).Contains("ACADEMY AWARD"), name + ": no text stands in for a picture that is on its way");
        }
        wire.Hold.TrySetResult(); wire.Hold = null;
        await Until(() => cards.All(card => Pictures(card.Card).All(picture => picture.Source is not null)));
        await Pause(surface);
        for (var i = 0; i < cards.Length; i++)
            Check(Same(before[i], Bounds(cards[i].Card), out var moved), cards[i].Name + ": nothing moves when the pictures arrive" + moved);
        Check(cards.All(card => Pictures(card.Card).Count == 3), "every card shows its three pictures");
        Check(wire.ImageReads == 3, $"three cards read each picture once ({wire.ImageReads} reads)");
        await MediaParityNativeFixture.CaptureAsync(surface, "custom-overlays-with-pictures.png");
    }

    private static async Task CardsAsync(StackPanel surface, CardOverlayService service, string preset)
    {
        surface.Children.Clear();
        Configure(service, preset, "resolution");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20 };
        surface.Children.Add(new TextBlock { Text = preset, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
        surface.Children.Add(row);
        foreach (var width in new[] { 128d, 185, 280 })
        {
            var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item() }; poster.SetCatalogGridLayout(width);
            row.Children.Add(poster);
        }
        row.Children.Add(new LandscapeCard { MediaItem = Item() });
        await Until(() => row.Children.All(card => Pictures(card).Count == 3 && Pictures(card).All(picture => picture.Source is not null)));
        await Pause(surface);
        foreach (var card in row.Children.OfType<FrameworkElement>())
        {
            var name = preset + " " + card.GetType().Name + " " + card.ActualWidth.ToString("0");
            Check(Badges(card).Select(badge => (string)badge.Tag).OrderBy(id => id).SequenceEqual(new[] { "custom:award", "custom:chart", "custom:festival", "custom:staff-pick", "custom:top-250" }),
                name + ": the title's own enabled badges show, and no other");
            var texts = Texts(Badge(card, "custom:top-250")!).Concat(Texts(Badge(card, "custom:festival")!)).Select(text => text.ToUpperInvariant()).ToArray();
            Check(texts.Contains("TOP 250 #14") && texts.Contains("PALME D'OR"), name + ": rank and value texts (" + string.Join(" | ", texts) + ")");
            Check(Badge(card, "custom:chart")?.Child is Image && Badge(card, "custom:award")?.Child is Image, name + ": a value's picture and a lone default picture replace the whole badge");
            Check(Badges(card).All(badge => !badge.IsHitTestVisible), name + ": badges never take a click");
            Check(AutomationProperties.GetName(Badge(card, "custom:award")!) == "Academy Award" && AutomationProperties.GetName(Badge(card, "custom:chart")!) == "#1", name + ": pictures keep their text for assistive technology");
            var artwork = Artwork(card);
            var place = Badges(card).Where(badge => badge.Opacity > 0).ToDictionary(badge => (string)badge.Tag, badge => Center(badge, artwork));
            // The band centres what it shows at the bottom.
            Check((preset == "band" || place["custom:award"].X < .5) && place["custom:award"].Y > .5 && place["custom:chart"] is { X: > .5 } chart && Math.Abs(chart.Y - .5) < .2 && place["custom:staff-pick"].X < .5,
                name + ": each badge sits in the corner or on the side the server set");
            var builtIn = Descendants(card).OfType<Border>().Single(border => border.Tag as string == "resolution");
            var own = Badge(card, "custom:top-250")!;
            Check(preset == "band" ? Left(own, artwork) > Left(builtIn, artwork) : Top(own, artwork) >= Top(builtIn, artwork) + builtIn.ActualHeight - .5, name + ": the server's badge follows the built-in one in its corner");
        }
        await MediaParityNativeFixture.CaptureAsync(surface, $"custom-overlays-cards-{preset}.png");
    }

    private static async Task LimitAndSwitchesAsync(StackPanel surface, CardOverlayService service, Wire wire)
    {
        surface.Children.Clear();
        Configure(service, "classic", "resolution", "year", "rating_imdb");
        var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item() }; poster.SetCatalogGridLayout(185);
        surface.Children.Add(poster);
        await Until(() => poster.IsLoaded && Badges(poster).Count > 0);
        await Pause(surface);
        Check(Badge(poster, "custom:top-250") is null && Badges(poster).Count == 4, "three built-in badges leave no place for a fourth in their corner");
        await MediaParityNativeFixture.CaptureAsync(surface, "custom-overlays-corner-limit.png");

        wire.BadgesOn = false; await service.RefreshPreferencesAsync();
        await Until(() => Badges(poster).Count == 0);
        Check(!Descendants(poster).OfType<Border>().Any(border => border.Tag as string == "resolution"), "the profile's badge switch hides the server's badges too");
        wire.BadgesOn = true; wire.ServerOn = false; await service.RefreshPreferencesAsync();
        await Pause(surface);
        Check(Badges(poster).Count == 0, "the server's switch hides them too");
        wire.ServerOn = true; await service.RefreshPreferencesAsync();
        await Until(() => Badges(poster).Count == 5);
        Check(true, "both switches bring them back in place");
    }

    // A grid's worth of cards that all carry the same badges: one decode per picture, and no work when a card is shown again.
    private static async Task GridCostAsync(StackPanel surface, CardOverlayService service, Wire wire)
    {
        const int Count = 48;
        Configure(service, "classic", "resolution");
        double Bind(bool ribbons, List<PosterCard> cards)
        {
            foreach (var _ in Enumerable.Range(0, Count)) cards.Add(new PosterCard { SuppressImageLoading = true });
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Count; i++) { cards[i].MediaItem = Item("grid-" + i, ribbons); cards[i].SetCatalogGridLayout(150); }
            return watch.Elapsed.TotalMilliseconds / Count;
        }
        async Task<Panel> Mount(List<PosterCard> cards)
        {
            surface.Children.Clear();
            var panel = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6 };
            foreach (var card in cards) panel.Children.Add(card);
            surface.Children.Add(panel);
            await Until(() => cards.All(card => card.IsLoaded));
            return panel;
        }
        List<PosterCard> plain = [], first = [], second = [];
        Bind(false, []); Bind(true, []); // Warm both paths.
        var without = Bind(false, plain); var with = Bind(true, first);
        Program.Log($"INFO: custom overlays bind {without:0.00} ms per card without them, {with:0.00} ms with five more badges");
        var decodes = Decodes();
        var reads = wire.ImageReads;
        var panel = await Mount(first);
        await Until(() => first.All(card => Pictures(card).Count == 3 && Pictures(card).All(picture => picture.Source is not null)));
        Check(Decodes() - decodes <= 3 && wire.ImageReads - reads <= 3, $"{Count} cards decode each picture once ({Decodes() - decodes} decodes, {wire.ImageReads - reads} reads)");
        var shared = first.Select(card => Pictures(card).First().Source).Distinct().Count();
        Check(shared == 1, "every card draws the same decoded picture");

        Bind(true, second);
        decodes = Decodes();
        surface.Children.Clear();
        var late = 0;
        foreach (var card in second)
            card.Loaded += (_, _) => card.DispatcherQueue.TryEnqueue(() => { if (Pictures(card).Count != 3 || Pictures(card).Any(picture => picture.Source is null)) late++; });
        panel = await Mount(second);
        await Pause(surface);
        Check(late == 0 && Decodes() == decodes, $"a card that scrolls in later has its pictures as it loads ({late} without)");
        var held = Badges(second[0]).ToArray();
        for (var i = 0; i < 20; i++) second[0].RefreshState();
        await Pause(surface);
        Check(held.SequenceEqual(Badges(second[0])), "showing the same card again builds no badge");
        await MediaParityNativeFixture.CaptureAsync(panel, "custom-overlays-grid.png");
    }

    private static async Task SettingsAsync(StackPanel surface, CardOverlayService service, Wire wire, SiloApiClient client)
    {
        surface.Children.Clear();
        await service.RefreshPreferencesAsync();
        var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item() }; poster.SetCatalogGridLayout(185);
        var wide = new LandscapeCard { MediaItem = Item() };
        var page = new SettingsPage();
        Set(page, "_cardOverlayDraftOwner", client.CaptureIdentityContext());
        Set(page, "_cardOverlayDraft", service.GetDocument());
        typeof(SettingsPage).GetMethod("BuildCardOverlayGeneralControls", Private)!.Invoke(page, null);
        var general = (Panel)page.FindName("CardOverlaysGeneralHost");
        var restore = ((StackPanel)((Border)general.Children.Single()).Child).Children.OfType<Button>().Single(button => Equals(button.Content, "Restore default server settings"));
        Check(restore.Visibility == Visibility.Collapsed, "a profile without badge overrides has nothing to restore");
        void Rebuild() { Set(page, "_customOverlayDraft", service.CustomPreferences); typeof(SettingsPage).GetMethod("BuildCardOverlayControls", Private)!.Invoke(page, null); }
        Rebuild();
        var container = (Panel)page.FindName("CardOverlayControlsContainer");
        Detach((DependencyObject)page.Content, container);
        container.Width = 640; container.HorizontalAlignment = HorizontalAlignment.Left;
        surface.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { poster, wide } });
        surface.Children.Add(container);
        await Until(() => container.IsLoaded && Badges(poster).Count == 5 && Badges(wide).Count == 5);
        await Pause(surface);

        Border Group() => (Border)container.Children[^1];
        string Count() => Descendants(Group()).OfType<TextBlock>().Single(text => AutomationProperties.GetAutomationId(text) == "CustomOverlayCount").Text;
        ToggleSwitch Switch(string name) => Descendants(Group()).OfType<ToggleSwitch>().Single(toggle => AutomationProperties.GetName(toggle) == name);
        Button Adjust(string id) => Descendants(Group()).OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "BadgeAdjust_" + id);
        string Stored() => JsonSerializer.Deserialize<JsonElement>(wire.Custom ?? "{}").TryGetProperty("items", out var items) ? items.GetRawText() : "";

        Check(container.Children.Count == 5 && Texts(Group()).First() == "Custom" && Count() == "5 of 6 on", "the Custom group follows the built-in ones and counts what is on (" + Count() + ")");
        Check(Descendants(Group()).OfType<ToggleSwitch>().Select(AutomationProperties.GetName).SequenceEqual(new[] { "IMDb Top 250", "Academy Award", "Festival prize", "Weekly chart", "Staff pick", "Hidden badge" }),
            "every badge the server defines has a row, in the server's order");
        Check(Texts(Group()).Contains("Titles on the IMDb Top 250 list, with their place on it."), "a row carries the server's description");
        // The group has no fill of its own; a capture without the page behind it would be light text on nothing.
        Group().Background = surface.Background;
        await MediaParityNativeFixture.CaptureAsync(Group(), "custom-overlays-settings-640.png");
        var reflow = typeof(SettingsPage).GetMethod("ReflowSettingsRows", Private)!;
        container.Width = 380; reflow.Invoke(page, [container, true]); await Pause(surface);
        await MediaParityNativeFixture.CaptureAsync(Group(), "custom-overlays-settings-380.png");
        reflow.Invoke(page, [container, false]); container.Width = 640; await Pause(surface);

        var writes = wire.CustomWrites;
        Switch("Academy Award").IsOn = false;
        await Until(() => wire.CustomWrites > writes && Badge(poster, "custom:award") is null && Badge(wide, "custom:award") is null);
        Check(restore.Visibility == Visibility.Visible && restore.IsEnabled, "the first custom save immediately offers Restore in General");
        Check(Stored() == "{\"custom:award\":{\"enabled\":false}}" && Count() == "4 of 6 on" && Badges(poster).Count == 4, "a switched-off badge is stored as only that, and leaves the cards at once (" + Stored() + ")");
        Check(Adjust("custom:award").Visibility == Visibility.Collapsed, "a badge that is off has nothing to adjust");
        Check(wire.BuiltInWrites == 0, "the built-in badges' own setting is not written");

        var adjust = Adjust("custom:festival");
        await AdvancedOverlayNativeFixture.CaptureBadgeFlyoutAsync(adjust, (Flyout)adjust.Flyout, surface, "default", shortWindow: false, captureName: "custom-overlays-adjust.png");
        adjust.Flyout.ShowAt(adjust); await Task.Delay(200);
        var popup = (ScrollViewer)((Flyout)adjust.Flyout).Content;
        Check(!Descendants(popup).OfType<ToggleSwitch>().Any() && Descendants(popup).OfType<StackPanel>().Any(panel => AutomationProperties.GetAutomationId(panel) == "BadgeAdjustImages"),
            "Adjust offers position, colour and images, and no icon switch");
        var diagram = Descendants(popup).OfType<Canvas>().Single(canvas => AutomationProperties.GetAutomationId(canvas) == "BadgeAdjustPosition");
        writes = wire.CustomWrites;
        diagram.Children.OfType<RadioButton>().Single(option => Equals(option.Tag, OverlayPosition.BottomLeft)).IsChecked = true;
        await Until(() => wire.CustomWrites > writes);
        Check(Stored().Contains("\"custom:festival\":{\"position\":\"bottom-left\"}"), "a new position is stored for that badge alone (" + Stored() + ")");
        writes = wire.CustomWrites;
        Descendants(popup).OfType<ComboBox>().First().SelectedIndex = 0;
        await Until(() => wire.CustomWrites > writes);
        Check(Stored().Contains("\"custom:festival\":{\"position\":\"bottom-left\",\"image\":null}"), "taking away the server's picture stores that it is hidden (" + Stored() + ")");
        await Until(() => Badge(poster, "custom:festival") is { } badge && Pictures(badge).Count == 0);
        Check(Center(Badge(poster, "custom:festival")!, Artwork(poster)).X < .5, "the card shows the change at once");
        var imageControls = Descendants(popup).OfType<StackPanel>().Single(panel => AutomationProperties.GetAutomationId(panel) == "BadgeAdjustImages");
        var keyBox = imageControls.Children.OfType<TextBox>().Single();
        var add = imageControls.Children.OfType<Button>().Single();
        imageControls.Children.OfType<ComboBox>().Last().SelectedIndex = 1;
        keyBox.Text = new string('a', 65);
        await Pause(surface);
        Check(!add.IsEnabled, "a custom value key cannot exceed 64 Unicode scalars");
        var key = " " + string.Concat(Enumerable.Repeat("🎬", 62)) + " ";
        keyBox.Text = key;
        await Until(() => add.IsEnabled);
        writes = wire.CustomWrites;
        var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(add);
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await Until(() => wire.CustomWrites > writes);
        Check(JsonSerializer.Deserialize<JsonElement>(Stored()).GetProperty("custom:festival").GetProperty("valueImages").TryGetProperty(key, out _),
            "the editor saves supplementary characters and surrounding spaces exactly");
        adjust.Flyout.Hide(); await Task.Delay(150);

        await service.RestoreServerDefaultsAsync();
        Rebuild();
        await Until(() => Badges(poster).Count == 5 && Badges(wide).Count == 5);
        Check(wire.Deletes.SequenceEqual(new[] { "ui.card_overlays", "ui.custom_card_overlays" }) && !service.HasCustomOverride && Count() == "5 of 6 on", "Restore default server settings clears both settings (" + string.Join(", ", wire.Deletes) + ")");

        wire.Custom = """{"version":1,"items":{"custom:award":{"enabled":false}}}""";
        wire.FailEffective = true;
        await service.RefreshPreferencesAsync();
        Rebuild();
        var preset = typeof(SettingsPage).GetMethod("SetCardOverlayPreset", Private)!;
        preset.Invoke(page, ["plate"]);
        await Until(() => service.Preset == "plate");
        Check(!Switch("Academy Award").IsEnabled && !Adjust("custom:festival").IsEnabled, "preset rebuilds keep unread choices disabled");
        wire.FailEffective = false;
        await (Task)typeof(SettingsPage).GetMethod("LoadCardOverlaySettingsAsync", Private)!.Invoke(page, null)!;
        await Pause(surface);
        Check(Switch("Academy Award").IsEnabled && !Switch("Academy Award").IsOn, "reopening retries the failed read and replaces the draft");

        writes = wire.CustomWrites;
        var builtInWrites = wire.BuiltInWrites;
        Switch("Academy Award").IsOn = true;
        preset.Invoke(page, ["band"]);
        wire.FailCustomDelete = true;
        await (Task)typeof(SettingsPage).GetMethod("RestoreCardOverlaysAsync", Private)!.Invoke(page, [client.CaptureIdentityContext()])!;
        await Task.Delay(350);
        var draft = (CardOverlayPrefs)typeof(SettingsPage).GetField("_cardOverlayDraft", Private)!.GetValue(page)!;
        Check(wire.CustomWrites == writes && wire.BuiltInWrites == builtInWrites, "restore retires both delayed edits");
        Check(draft.Preset == "classic" && !Switch("Academy Award").IsOn && !string.IsNullOrEmpty(page.ViewModel.ErrorMessage),
            "a failed custom reset reports the error and reloads the cleared built-in draft and remaining custom choices");
        wire.FailCustomDelete = false;
        wire.Custom = null;
        surface.Children.Clear();
    }

    private static async Task OlderServerAsync(StackPanel surface, CardOverlayService service, Wire wire)
    {
        surface.Children.Clear();
        wire.Revision = 37; wire.CustomReads = 0;
        await service.RefreshPreferencesAsync();
        var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item() }; poster.SetCatalogGridLayout(185);
        surface.Children.Add(poster);
        await Until(() => poster.IsLoaded); await Pause(surface);
        Check(Badges(poster).Count == 0 && Descendants(poster).OfType<Border>().Any(border => border.Tag as string == "resolution"), "a server below manifest 38 draws only the built-in badges");
        var page = new SettingsPage();
        Set(page, "_cardOverlayDraft", service.GetDocument());
        typeof(SettingsPage).GetMethod("BuildCardOverlayControls", Private)!.Invoke(page, null);
        Check(((Panel)page.FindName("CardOverlayControlsContainer")).Children.Count == 4 && wire.CustomReads == 0, "it offers no Custom group and is never asked for the setting");
        wire.Revision = 38; await service.RefreshPreferencesAsync();
    }

    private static async Task FailedPictureAsync(StackPanel surface, CardOverlayService service, Wire wire, SiloApiClient client)
    {
        // Another profile shares none of the pictures already read.
        surface.Children.Clear();
        client.SetProfile("custom-overlays-second", "synthetic-second-token");
        wire.Missing = true; await service.RefreshPreferencesAsync();
        var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item() }; poster.SetCatalogGridLayout(185);
        surface.Children.Add(poster);
        await Until(() => Texts(poster).Contains("ACADEMY AWARD"));
        await Pause(surface);
        Check(Pictures(poster).Count == 0 && Texts(poster).Contains("#1") && Texts(poster).Contains("PALME D'OR"), "a deleted picture leaves each badge its text");
        Check(Badge(poster, "custom:award") is { } award && award.CornerRadius.TopLeft > 0 && award.BorderThickness.Top > 0 && award.Padding.Left > 0, "and the text has the badge's pill around it");
        await MediaParityNativeFixture.CaptureAsync(surface, "custom-overlays-missing-pictures.png");
        wire.Missing = false; surface.Children.Clear();
    }

    private static int Decodes() => (int)typeof(PosterCard).Assembly.GetType("SiloPlayer.Controls.OverlayBadgePicture")!.GetField("Decodes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static void Configure(CardOverlayService service, string preset, params string[] topLeft)
    {
        var prefs = OverlayRegistry.DefaultPrefs;
        foreach (var id in prefs.Keys.ToArray()) prefs[id] = prefs[id] with { Enabled = false };
        foreach (var id in topLeft) prefs[id] = new(true, OverlayPosition.TopLeft);
        Set(service, "_document", new CardOverlayPrefs(2, preset, [], prefs));
    }

    private static List<Border> Badges(DependencyObject card) => Descendants(card).OfType<Border>().Where(border => border.Tag is string id && id.StartsWith("custom:", StringComparison.Ordinal)).ToList();
    private static Border? Badge(DependencyObject card, string id) => Badges(card).SingleOrDefault(badge => (string)badge.Tag == id);
    private static List<Image> Pictures(DependencyObject root)
        => (root is Border { Tag: string } own ? [own] : Badges(root)).SelectMany(badge => Descendants(badge).OfType<Image>()).ToList();
    private static FrameworkElement Artwork(FrameworkElement card)
    {
        FrameworkElement? node = Badges(card)[0];
        while (node is not null && !(node is Grid && node.ActualWidth > card.ActualWidth * .8)) node = VisualTreeHelper.GetParent(node) as FrameworkElement;
        return node ?? card;
    }
    private static double Left(FrameworkElement element, UIElement root) => element.TransformToVisual(root).TransformPoint(default).X;
    private static double Top(FrameworkElement element, UIElement root) => element.TransformToVisual(root).TransformPoint(default).Y;
    private static Point Center(FrameworkElement element, FrameworkElement root) => new((Left(element, root) + element.ActualWidth / 2) / root.ActualWidth, (Top(element, root) + element.ActualHeight / 2) / root.ActualHeight);
    private static Dictionary<string, Rect> Bounds(FrameworkElement card)
    {
        var bounds = Descendants(card).OfType<Border>().Where(border => border.Tag is string && border.ActualWidth > 0)
            .ToDictionary(border => (string)border.Tag, border => border.TransformToVisual(card).TransformBounds(new Rect(0, 0, border.ActualWidth, border.ActualHeight)));
        bounds["card"] = new(0, 0, card.ActualWidth, card.ActualHeight);
        return bounds;
    }
    private static bool Same(Dictionary<string, Rect> before, Dictionary<string, Rect> after, out string moved)
    {
        var changed = before.Keys.Union(after.Keys).Where(key => !before.TryGetValue(key, out var from) || !after.TryGetValue(key, out var to)
            || Math.Abs(from.X - to.X) + Math.Abs(from.Y - to.Y) + Math.Abs(from.Width - to.Width) + Math.Abs(from.Height - to.Height) > .1).ToArray();
        moved = changed.Length == 0 ? "" : " (moved: " + string.Join(", ", changed) + ")";
        return changed.Length == 0;
    }
    private static async Task Pause(FrameworkElement surface) { await Task.Delay(120); surface.UpdateLayout(); }
    private static async Task Until(Func<bool> ready, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ready))] string condition = "")
    {
        for (var attempt = 0; attempt < 200; attempt++) { if (ready()) return; await Task.Delay(25); }
        throw new TimeoutException("Not reached: " + condition);
    }
    private static bool Detach(DependencyObject root, FrameworkElement target)
    {
        if (root is Panel panel)
        {
            if (panel.Children.Remove(target)) return true;
            return panel.Children.OfType<DependencyObject>().Any(child => Detach(child, target));
        }
        var content = root switch { Border border => border.Child, ScrollViewer scroll => scroll.Content, ContentControl control => control.Content, _ => null };
        return content is DependencyObject child && Detach(child, target);
    }
    private static IEnumerable<FrameworkElement> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index); if (child is FrameworkElement element) yield return element;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
    private static IEnumerable<string> Texts(DependencyObject root) => Descendants(root).OfType<TextBlock>().Select(text => text.Text);
    private static void Set(object owner, string name, object? value) => owner.GetType().GetField(name, Private)!.SetValue(owner, value);
    private static void Check(bool passed, string message)
    {
        Program.Log((passed ? "PASS: " : "FAIL: ") + message);
        if (!passed) Failures.Add(message);
    }

    private sealed class FixtureServices(IServiceProvider fallback, CardOverlayService service, SiloApiClient client) : IServiceProvider
    {
        private readonly SettingsApi _settings = new(client);
        private readonly CatalogApi _catalog = new(client);
        public object? GetService(Type type) => type == typeof(CardOverlayService) ? service : type == typeof(SiloApiClient) ? client
            : type == typeof(SettingsApi) ? _settings : type == typeof(CatalogApi) ? _catalog : fallback.GetService(type);
    }

    /// <summary>A server with custom badges, for this fixture and the Home scroll measurement.</summary>
    internal static HttpResponseMessage? Answer(string path, int revision = 38, bool serverOn = true)
    {
        if (path.StartsWith("/api/v2/overlay-images/", StringComparison.Ordinal))
        {
            var image = new[] { Logo, Star, Medal }.Single(bytes => path.EndsWith(Ref(bytes), StringComparison.Ordinal));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) };
            response.Content.Headers.ContentType = new("image/webp");
            return response;
        }
        if (path.EndsWith("/contract/capabilities", StringComparison.Ordinal))
            return Json(new { api_version = 1, manifest_revision = revision, supports_batched_effective = true, supports_overlay_images = true, supports_custom_overlays = revision >= 38 });
        return path.EndsWith("/overlay-config", StringComparison.Ordinal) ? Json(new { enabled = serverOn, images = Library, custom_overlays = Definitions }) : null;
    }

    private static readonly object[] Definitions =
    [
        new { id = "custom:top-250", slug = "top-250", name = "IMDb Top 250", description = "Titles on the IMDb Top 250 list, with their place on it.", label = "Top 250", label_mode = "rank", source = "collection", default_enabled = true, default_position = "top-left", default_accent = "#f5c518", sort_order = 1 },
        new { id = "custom:award", slug = "award", name = "Academy Award", description = "Best Picture winners.", label_mode = "static", source = "items", default_enabled = true, default_position = "bottom-left", image = Ref(Logo), sort_order = 2 },
        new { id = "custom:festival", slug = "festival", name = "Festival prize", label_mode = "static", source = "items", default_enabled = true, default_position = "bottom-right", image = Ref(Star), sort_order = 3 },
        new { id = "custom:chart", slug = "chart", name = "Weekly chart", description = "This week's ten most played titles.", label_mode = "rank", source = "collection", default_enabled = true, default_position = "right-edge", value_images = new Dictionary<string, string> { ["1"] = Ref(Medal) }, sort_order = 4 },
        new { id = "custom:staff-pick", slug = "staff-pick", name = "Staff pick", description = "Chosen by the people who run this server.", label = "Staff pick", label_mode = "static", source = "items", default_enabled = true, default_position = "left-edge", default_accent = "#10b981", sort_order = 5 },
        new { id = "custom:hidden", slug = "hidden", name = "Hidden badge", description = "Off until a profile turns it on.", label = "Hidden", label_mode = "static", source = "items", default_enabled = false, default_position = "top-left", sort_order = 6 },
    ];

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed class Wire : HttpMessageHandler
    {
        internal int Revision = 38, ImageReads, CustomWrites, BuiltInWrites, CustomReads;
        internal bool BadgesOn = true, ServerOn = true, Missing, FailEffective, FailCustomDelete;
        internal string? Custom, Document;
        internal readonly List<string> Deletes = [];
        internal TaskCompletionSource? Hold;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var key = path[(path.LastIndexOf('/') + 1)..];
            if (request.Method == HttpMethod.Put)
            {
                var value = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)).GetProperty("value").GetRawText();
                if (key == CustomCardOverlays.SettingKey) { Custom = value; CustomWrites++; }
                else { Document = value; BuiltInWrites++; }
                return Json(new { });
            }
            if (request.Method == HttpMethod.Delete)
            {
                Deletes.Add(key);
                if (key == CustomCardOverlays.SettingKey && FailCustomDelete) return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                if (key == CustomCardOverlays.SettingKey) Custom = null;
                if (key == "ui.card_overlays") Document = null;
                return new(HttpStatusCode.NoContent);
            }
            if (path.StartsWith("/api/v2/overlay-images/", StringComparison.Ordinal))
            {
                ImageReads++;
                if (Hold is { } hold) await hold.Task.WaitAsync(ct);
                if (Missing) return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }
            if (Answer(path, Revision, ServerOn) is { } answer) return answer;
            if (path.EndsWith("/values/ui.card_overlays", StringComparison.Ordinal)) return Document is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                : Json(new { key = "ui.card_overlays", value = JsonSerializer.Deserialize<JsonElement>(Document) });
            if (!path.EndsWith("/effective", StringComparison.Ordinal)) return Json(new { });
            if (FailEffective) return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
            var items = new List<object> { new { key = "ui.card_overlays_enabled", value = BadgesOn, source = "profile", scope = "profile" } };
            if (request.RequestUri.Query.Contains(CustomCardOverlays.SettingKey, StringComparison.Ordinal))
            {
                CustomReads++;
                items.Add(new { key = CustomCardOverlays.SettingKey, value = JsonSerializer.Deserialize<JsonElement>(Custom ?? "null"), source = Custom is null ? "default" : "profile" });
            }
            return Json(new { items });
        }
    }
}
