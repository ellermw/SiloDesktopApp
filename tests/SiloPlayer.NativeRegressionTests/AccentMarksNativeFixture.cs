using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Admin;
using Colors = Microsoft.UI.Colors;

/// <summary>
/// Official #5729: a dark server accent keeps its borders, rings and selected-state outlines visible, and its text readable, on Cinema
/// Dark. The accent is applied through the real ThemeService; the subtitle colour swatches of Settings and the current episode of an
/// episode carousel (its title and a link beside it) are captured with it, and the focus ring, mark and text brushes are measured.
/// Selector: accent-marks.
/// </summary>
internal static class AccentMarksNativeFixture
{
    private const string Page = "#141417";
    private const string Surface = "#28282e";

    internal static async Task RunAsync(StackPanel parent)
    {
        using var handler = new BrandingHandler();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://accent-marks-fixture.invalid");
        client.SetProfile("fixture-profile");
        var api = new SettingsApi(client);
        var settingsDirectory = Path.Combine(Program.ResultDirectory, "accent-marks-settings");
        var settings = new SettingsService(settingsDirectory);
        var theme = new ThemeService(settings, api);
        var accessibility = new AccessibilityService(settings, theme);
        theme.ApplySavedTheme();
        var vm = new SettingsViewModel(api, new CatalogApi(client), new AuthApi(client),
            new HistoryImportApi(client), new WatchProvidersApi(client), new AuthService(client, new AuthApi(client)),
            theme, settings, accessibility);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "accent-marks-cache"));
        using var services = new ServiceCollection()
            .AddSingleton(images).AddSingleton(http).AddSingleton(client).AddSingleton(api).AddSingleton(settings).AddSingleton(theme).AddSingleton(accessibility).AddSingleton(vm)
            .AddSingleton(new CatalogApi(client)).AddSingleton(new AuthApi(client)).AddSingleton(new RequestsApi(client))
            .AddTransient<CalendarViewModel>()
            .AddSingleton(new AuthService(client, new AuthApi(client))).AddSingleton(new CardOverlayService(api))
            .AddSingleton(new UICustomizationService(api)).AddSingleton(new ToastService())
            .BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        // The isolated services first; whatever else the controls ask for (menus, APIs) comes from the shared fixture host.
        field.SetValue(null, new Overlay(services, original));
        var failures = new List<string>();
        try
        {
            foreach (var accent in new[] { "#2A1A5E", "#4F46E5" })
            {
                try { await RunAccentAsync(parent, handler, theme, accessibility, vm, accent); }
                catch (Exception ex) { failures.Add($"{accent}: {ex.Message}"); Program.Log($"FAIL: {accent}: {ex}"); }
            }
            if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
            await BadgePaletteAsync(parent, handler, theme, vm);
            Program.Log("PASS: ACCENT_MARKS a dark accent keeps focus rings, selected swatches and the current episode visible on Cinema Dark.");
        }
        finally
        {
            handler.Accent = null;
            await theme.SyncFromServerAsync();
            theme.ResetSharedAppearance();
            field.SetValue(null, original);
        }
    }

    private static async Task RunAccentAsync(StackPanel parent, BrandingHandler handler, ThemeService theme, AccessibilityService accessibility, SettingsViewModel vm, string accent)
    {
        var label = accent[1..].ToLowerInvariant();
        handler.Accent = accent;
        await theme.SyncFromServerAsync();
        var marks = AccentMarks.Derive(accent)!;
        var raw = AccentMarks.Normalize(accent)!;

        // Filled surfaces keep the stored accent; marks use the lightened variant.
        Same("AccentBrush", raw); Same("SidebarPrimaryBrush", raw);
        Same("AccentMarkBrush", marks.Mark); Same("RingBrush", marks.Mark); Same("FocusVisualPrimaryBrush", marks.Mark);
        Require(AccentMarks.ContrastRatio(marks.Mark, Surface) >= 3 && AccentMarks.ContrastRatio(marks.Mark, Page) >= 3,
            $"{accent}: the mark {marks.Mark} must reach 3:1 on the page and on the lightest surface.");
        Program.Log($"MEASURE {accent}: raw accent {AccentMarks.ContrastRatio(raw, Page):F2}:1 on the page and {AccentMarks.ContrastRatio(raw, Surface):F2}:1 on the lightest surface; " +
            $"mark {marks.Mark} {AccentMarks.ContrastRatio(marks.Mark, Page):F2}:1 and {AccentMarks.ContrastRatio(marks.Mark, Surface):F2}:1");

        // Text and icons in the accent use the 4.5:1 reading; links are text.
        Same("AccentTextBrush", marks.Text); Same("HyperlinkButtonForeground", marks.Text);
        Require(AccentMarks.ContrastRatio(marks.Text, Surface) >= 4.5 && AccentMarks.ContrastRatio(marks.Text, Page) >= 4.5,
            $"{accent}: the text colour {marks.Text} must reach 4.5:1 on the page and on the lightest surface.");
        Program.Log($"MEASURE {accent}: text {marks.Text} {AccentMarks.ContrastRatio(marks.Text, Page):F2}:1 and {AccentMarks.ContrastRatio(marks.Text, Surface):F2}:1");

        // A real keyboard-focused control whose style names the ring draws its focus visual with the ring brush (the mark colour).
        var focus = new Button { Content = "Focus sample", Style = (Style)Application.Current.Resources["PosterHitTargetButtonStyle"] };
        parent.Children.Add(focus);
        try
        {
            focus.UpdateLayout(); await Task.Delay(60);
            Require(focus.Focus(FocusState.Keyboard), "A sample button must take keyboard focus.");
            await Task.Delay(120);
            Require(ReferenceEquals(focus.FocusVisualPrimaryBrush, Application.Current.Resources["RingBrush"]) && Hex(((SolidColorBrush)focus.FocusVisualPrimaryBrush).Color) == marks.Mark,
                $"The focus ring must be the ring brush in the mark colour {marks.Mark}.");
        }
        finally { parent.Children.Remove(focus); }

        // The mark follows high contrast: the lighter surface asks for a lighter mark, the focus ring the contrast boost.
        await vm.SetAccessibilityAsync(textScale: "default", textWeight: "default", highContrast: true);
        await theme.SyncFromServerAsync();
        Same("AccentMarkBrush", marks.MarkHighContrast);
        Same("AccentTextBrush", marks.TextHighContrast);
        Same("AccentBrush", raw);
        await vm.SetAccessibilityAsync(textScale: "default", textWeight: "default", highContrast: false);
        await theme.SyncFromServerAsync();
        Same("AccentMarkBrush", marks.Mark);
        Same("AccentTextBrush", marks.Text);

        foreach (var width in new[] { 900, 460 })
        {
            await SwatchesAsync(parent, vm, width, label);
            await CurrentEpisodeAsync(parent, width, label);
        }
        Program.Log($"PASS: accent {accent}");
    }

    /// <summary>The subtitle colour swatches: the selected one is ringed past a gap on the page in the mark colour.</summary>
    private static async Task SwatchesAsync(StackPanel parent, SettingsViewModel vm, int width, string label)
    {
        vm.SubFontColor = "#facc15"; vm.SubOutlineColor = "#000000"; vm.SubBackgroundColor = "#374151";
        var page = new SettingsPage { Width = width, Height = 740 };
        parent.Children.Add(page);
        try
        {
            page.UpdateLayout(); await Task.Delay(150);
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("SubtitlesTab"));
            Invoke(page, "UpdateSubtitleColorSelection");
            page.UpdateLayout(); await Task.Delay(150);
            var host = (StackPanel)page.FindName("SubtitleColorSwatches");
            host.StartBringIntoView(); await Task.Delay(150); page.UpdateLayout();
            var rings = host.Children.OfType<Button>().Select(button => (Button: button, Ring: (Border)button.Content)).ToList();
            Require(rings.Count == 9, $"Expected 9 font colour swatches, found {rings.Count}.");
            var selected = rings.Where(pair => ((SolidColorBrush)pair.Ring.BorderBrush).Color.A != 0).ToList();
            Require(selected.Count == 1 && (string)selected[0].Button.Tag == "#facc15", "Exactly the chosen swatch must carry the ring.");
            var mark = ((SolidColorBrush)Application.Current.Resources["AccentMarkBrush"]).Color;
            Require(((SolidColorBrush)selected[0].Ring.BorderBrush).Color == mark, "The selected swatch's ring must use the mark colour.");
            Require(selected[0].Ring.BorderThickness.Left == 2 && selected[0].Ring.Padding.Left == 2 && selected[0].Ring.Child is Border { Width: 28, Height: 28 },
                "The ring must be 2px with a 2px gap around the 28px swatch.");
            var pitch = rings[1].Button.TransformToVisual(rings[0].Button).TransformPoint(new(0, 0)).X;
            Require(Math.Abs(pitch - 40) < .5, $"The swatch row must keep its 32px swatches and 8px spacing: pitch {pitch}.");
            // Capture the settings card that holds the swatches.
            FrameworkElement card = host;
            for (var current = VisualTreeHelper.GetParent(host); current is not null; current = VisualTreeHelper.GetParent(current))
                if (current is Border { Background: not null, ActualHeight: > 100 } border) { card = border; break; }
            await MediaParityNativeFixture.CaptureAsync(card, $"accent-marks-swatches-{label}-{width}.png");
        }
        finally { parent.Children.Remove(page); await Task.Delay(100); /* deliver Unloaded before the services go */ }
    }

    /// <summary>The current episode of an episode carousel: a 2px ring in the mark colour.</summary>
    private static async Task CurrentEpisodeAsync(StackPanel parent, int width, string label)
    {
        var strip = new StackPanel { Width = width, Padding = new Thickness(24), Spacing = 16, Orientation = Orientation.Horizontal,
            Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        LandscapeCard Card(bool current) => new()
        {
            Width = width >= 700 ? 240 : 190,
            MediaItem = new()
            {
                ContentId = current ? "accent-current" : "accent-other", Type = "episode", Title = current ? "The Current Episode" : "Another Episode",
                SeasonNumber = 1, EpisodeNumber = current ? 2 : 3, Runtime = 44, ItemSource = "episode_carousel",
                Badges = current ? ["now_viewing"] : [],
            },
        };
        var current = Card(true);
        strip.Children.Add(current); strip.Children.Add(Card(false));
        strip.Children.Add(new HyperlinkButton { Content = "A link in the accent", VerticalAlignment = VerticalAlignment.Center });
        parent.Children.Add(strip);
        try
        {
            strip.UpdateLayout(); await Task.Delay(150); strip.UpdateLayout();
            var border = (Border)current.FindName("CurrentItemBorder");
            Require(border.Visibility == Visibility.Visible && border.BorderThickness.Left == 2, "The current episode must carry its 2px ring.");
            Require(ReferenceEquals(border.BorderBrush, Application.Current.Resources["AccentMarkBrush"]), "The current episode's ring must be the mark brush.");
            Require(ReferenceEquals(((TextBlock)current.FindName("SubtitleText")).Foreground, Application.Current.Resources["AccentTextBrush"]),
                "The current episode's title must be drawn in the accent text brush.");
            await MediaParityNativeFixture.CaptureAsync(strip, $"accent-marks-current-episode-{label}-{width}.png");
        }
        finally { parent.Children.Remove(strip); await Task.Delay(100); }
    }

    private static async Task BadgePaletteAsync(StackPanel parent, BrandingHandler handler, ThemeService theme, SettingsViewModel vm)
    {
        handler.Accent = "#ffffff";
        await theme.SyncFromServerAsync();
        var card = new LandscapeCard { Width = 315, MediaItem = new() { ContentId = "premiere", Type = "episode", Title = "Pilot",
            SeasonNumber = 1, EpisodeNumber = 1, ItemSource = "next_up", Badges = ["season_premiere"] } };
        var activity = new ServerActivityButton();
        var download = new DownloadRow();
        void ShowDownload(string status, bool saving) => download.Show("sample", status, saving,
            DownloadPresentation.Row(new Download { Status = status }, null, null, false, saving, date => date));
        ShowDownload("ready", saving: false);
        var samples = new StackPanel { Children = { card, activity, download } };
        parent.Children.Add(samples);
        try
        {
            samples.UpdateLayout(); await Task.Delay(80);
            var premiere = (Border)card.FindName("BadgePill");
            var trigger = ((Grid)activity.Content).Children.OfType<Button>().Single();
            var icons = ((Grid)trigger.Content).Children.OfType<Viewbox>().ToArray();
            var active = Stroke(icons[1]);
            Require(ColorOf(premiere.Background) == "#ffffff" && ColorOf(active) == "#ffffff", "Expected a bright starting palette.");
            var downloadCard = (Border)download.Content;
            var info = ((Grid)downloadCard.Child).Children.OfType<Grid>().Single(grid => Grid.GetColumn(grid) == 1);
            var meta = info.Children.OfType<Grid>().Single(grid => Grid.GetRow(grid) == 2);
            var badge = meta.Children.OfType<Border>().Single();
            void CheckDownload() => CheckBadge(badge, (TextBlock)badge.Child, ColorOf(downloadCard.Background), .15);
            CheckDownload();
            handler.Accent = "#242424";
            await theme.SyncFromServerAsync();
            Require(ColorOf(premiere.BorderBrush) == handler.Accent && ColorOf(active) == Resource("AccentTextBrush"), "Mounted controls retained the old accent.");
            CheckBadge(premiere, (TextBlock)premiere.Child, Page, .2);

            CheckDownload();
            ShowDownload("completed", saving: true);
            CheckDownload();

            var assembly = typeof(ThemeService).Assembly;
            var autoscan = assembly.GetType("SiloPlayer.Views.Admin.AutoscanUi", true)!;
            foreach (var highContrast in new[] { true, false })
            {
                await vm.SetAccessibilityAsync(textScale: "default", textWeight: "default", highContrast: highContrast);
                await theme.SyncFromServerAsync();
                var poll = (Border)Invoke(autoscan, "PollStatusBadge", "running");
                var row = (Panel)poll.Child;
                Require(ColorOf(poll.BorderBrush) == handler.Accent && ColorOf(Stroke((Viewbox)row.Children[0])) == Resource("AccentTextBrush"), "Running poll stroke roles changed.");
                foreach (var surface in new[] { "SurfaceBrush", "SurfaceHoverBrush" })
                    CheckBadge(poll, row.Children.OfType<TextBlock>().Single(), Resource(surface), .1);
            }

            handler.Accent = "#000000";
            await theme.SyncFromServerAsync();
            CheckDownload();
            var calendar = new CalendarPage();
            foreach (var kind in new[] { "series_premiere", "season_premiere" })
            {
                var pill = (Border)Invoke(calendar, "BuildBadgePill", kind);
                foreach (var poster in new[] { "#ffffff", "#bfbfbf", "#808080" })
                    CheckBadge(pill, (TextBlock)pill.Child, poster, 1);
            }
            foreach (var session in new[] { new AdminActivitySession { RoutingEgress = "api", RoutingNetworkProvider = "LAN" }, new AdminActivitySession { ReportingNode = "legacy" } })
            {
                var routes = (Panel)Invoke(typeof(AdminActivityPage), "RouteBadges", session, false);
                var node = (Border)routes.Children[1]; // network, then Server or Legacy
                CheckBadge(node, (TextBlock)node.Child, Resource("SurfaceBrush"), .05);
            }
            var dashboard = assembly.GetType("SiloPlayer.Controls.Admin.DashboardSessionBadges", true)!;
            var badges = (IEnumerable<FrameworkElement>)Invoke(dashboard, "For", new DashboardSession { RoutingNetworkProvider = "LAN" });
            var network = badges.OfType<Border>().Single(b => b.Child is Grid);
            samples.Children.Add(network);
            samples.UpdateLayout();
            var parts = ((Grid)network.Child).Children.OfType<TextBlock>().ToArray();
            Require(parts.Length == 3 && parts[0].Text.Length > 0 && parts[2].Text == "LAN", "Expected a network prefix, separator and value.");
            foreach (var part in parts) CheckBadge(network, part, Resource("SurfaceBrush"), .1);

            theme.ApplySystemPalette(Application.Current.Resources, new(Colors.Black, Colors.White, Colors.Cyan, Colors.Black, Colors.Gray));
            Require(ColorOf(active) == "#ffffff" && ColorOf(Stroke(icons[0])) == "#ffffff", "Activity icons must follow light WindowText.");
            theme.ApplySystemPalette(Application.Current.Resources, new(Colors.White, Colors.Black, Colors.Blue, Colors.White, Colors.Gray));
            Require(ColorOf(active) == "#000000" && ColorOf(Stroke(icons[0])) == "#000000", "Activity icons must follow dark WindowText.");
            theme.ApplyTheme(theme.CurrentTheme);
            Require(ColorOf(active) == Resource("AccentTextBrush") && ColorOf(Stroke(icons[0])) == Resource("SecondaryTextBrush"), "Activity icons must return to Cinema Dark.");
        }
        finally { parent.Children.Remove(samples); await Task.Delay(100); }
    }

    private static Brush Stroke(Viewbox icon) => ((Canvas)icon.Child).Children.OfType<Microsoft.UI.Xaml.Shapes.Path>().Single().Stroke;
    private static string ColorOf(Brush brush) => Hex(((SolidColorBrush)brush).Color);
    private static string Resource(string key) => ColorOf((Brush)Application.Current.Resources[key]);

    private static void CheckBadge(Border badge, TextBlock label, string surface, double opacity)
    {
        var fill = (SolidColorBrush)badge.Background;
        var alpha = fill.Opacity * fill.Color.A / 255;
        Require(Math.Abs(alpha - opacity) < .003 && (opacity == 1 || Hex(fill.Color) == Resource("AccentBrush")), $"Wrong tint for {label.Text}.");
        var background = AccentMarks.MixToward(surface, Hex(fill.Color), alpha);
        var ink = (SolidColorBrush)label.Foreground;
        var text = AccentMarks.MixToward(background, Hex(ink.Color), label.Opacity * ink.Opacity * ink.Color.A / 255);
        Require(text == Resource("AccentTextBrush") && AccentMarks.ContrastRatio(text, background) >= 4.5, $"{label.Text}: {text} on {background} must reach 4.5:1.");
    }

    private static object Invoke(object target, string method, params object[] arguments)
        => (target as Type ?? target.GetType()).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Public | (target is Type ? BindingFlags.Static : BindingFlags.Instance))!
            .Invoke(target is Type ? null : target, arguments)!;

    private static string Hex(Windows.UI.Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

    private static void Same(string brush, string expectedHex)
    {
        var actual = Hex(((SolidColorBrush)Application.Current.Resources[brush]).Color);
        Require(string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase), $"{brush}: expected {expectedHex}, got {actual}.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Overlay(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type type) => primary.GetService(type) ?? fallback.GetService(type);
    }

    private sealed class BrandingHandler : HttpMessageHandler
    {
        public string? Accent { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object reply = path == "/api/v2/theme/branding" ? new { accent_color = Accent }
                : path == "/api/v2/settings/contract/capabilities" ? new { api_version = 1, manifest_revision = 15 }
                : new { };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(reply)) });
        }
    }
}
