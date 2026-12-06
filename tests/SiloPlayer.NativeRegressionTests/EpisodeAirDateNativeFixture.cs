using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;
using Windows.Graphics;

internal static class EpisodeAirDateNativeFixture
{
    private const string Game = "Bulls vs Wizards";
    private const string Pilot = "A numbered pilot";
    private const string Date = "2026-11-20";
    private const string Joined = Date + " •\u00a0" + Game;

    internal static async Task RunAsync()
    {
        var settings = SiloPlayer.App.Services.GetRequiredService<SettingsService>();
        var prefs = settings.Load();
        prefs.UiDateFormat = "YYYY-MM-DD";
        var host = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var window = new Window { Content = host };
        try
        {
            window.AppWindow.Move(new PointInt32(-20000, -20000));
            window.AppWindow.Show(false);
            await Task.Delay(80);
            foreach (var width in new[] { 1440, 480 })
            {
                const int height = 900;
                var scale = host.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
                await Task.Delay(100);
                Require(Math.Abs(host.XamlRoot.Size.Width - width) < 2, "Fixture client did not reach the requested width.");
                await CheckCards(host, width);
                await CheckDetail(host, width, height, "air_date");
                await CheckDetail(host, width, height, null);
                await CheckEpisodeRange(host, width, height);
            }
        }
        finally
        {
            host.Children.Clear();
            await Task.Delay(75);
            window.Close();
        }
    }

    private static async Task CheckCards(Grid host, int width)
    {
        var games = Card("game", "NBA", Game, 2026, 296, "air_date");
        var numbered = Card("pilot", "Numbered series", Pilot, 1, 5, null);
        var landscape = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var posters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var panel = new StackPanel { Padding = new Thickness(16), Spacing = 20, Children = { landscape, posters } };
        host.Children.Add(panel);

        foreach (var item in new[] { games, numbered })
        {
            var tile = new LandscapeCard { MediaItem = item };
            tile.SetCardWidth(width == 1440 ? 315 : 210);
            landscape.Children.Add(tile);
            var poster = new PosterCard { MediaItem = item };
            poster.SetCatalogGridLayout(width == 1440 ? 168 : 135);
            posters.Children.Add(poster);
        }
        host.UpdateLayout();
        await Task.Delay(100);

        var continueText = landscape.Children.OfType<LandscapeCard>().Select(card => Named<TextBlock>(card, "SubtitleText").Text).ToArray();
        Require(continueText[0] == Joined && continueText[1].Contains(Pilot)
            && continueText[1].Contains("1") && continueText[1].Contains("5"), "Continue Watching rendered the wrong date or numbered label.");
        var posterText = posters.Children.OfType<PosterCard>().Select(card => Named<TextBlock>(card, "SubtitleText").Text).ToArray();
        Require(posterText.SequenceEqual(new[] { Date, "S01E05" }), "Browse/search poster cards did not replace only the sports episode code.");
        await MediaParityNativeFixture.CaptureAsync(host, $"episode-air-date-cards-{width}.png");

        var hero = new HeroCarousel();
        foreach (var item in new[] { games, numbered })
        {
            Call(hero, "UpdateLocalizedMetadata", item);
            var expected = item.EpisodeLabels is not null ? Date : AppStrings.Get("web.home.hero.episodeIdentity",
                new Dictionary<string, object?> { ["season"] = 1, ["episode"] = 5 });
            Require(Descendants(Named<Panel>(hero, "HeroMetaPillsRow")).OfType<TextBlock>().Any(text => text.Text == expected),
                "Hero metadata used the wrong episode identity.");
        }

        host.Children.Remove(panel);
        Program.Log($"PASS: browse and Continue Watching cards and hero episode labels at {width}px.");
    }

    private static async Task CheckDetail(Grid host, int width, int height, string? mode)
    {
        var page = new ItemDetailPage { Width = width, Height = height };
        host.Children.Add(page);
        await Task.Delay(70);
        var sport = mode is not null;
        var title = sport ? Game : Pilot;
        var season = sport ? 2026 : 1;
        page.ViewModel.IsSeries = true;
        page.ViewModel.Item = new MediaItemDetail { Type = "series", ContentId = "fixture-series",
            Title = sport ? "NBA" : "Numbered series", EpisodeLabels = mode, EpisodeCount = 2 };
        page.ViewModel.Seasons.Add(new Season { ContentId = "fixture-season", SeasonNumber = season, EpisodeCount = 2 });
        page.ViewModel.Episodes.Add(new Episode { ContentId = "fixture-first", Title = title,
            SeasonNumber = season, EpisodeNumber = sport ? 296 : 5, AirDate = Date, Runtime = 44 });
        page.ViewModel.Episodes.Add(new Episode { ContentId = "fixture-second", Title = sport ? "Lakers vs Liberty" : "A second episode",
            SeasonNumber = season, EpisodeNumber = sport ? 297 : 6, AirDate = "2026-11-21", Runtime = 51 });
        Call(page, "UpdateUI");
        Call(page, "BuildEpisodeRows");
        Named<FrameworkElement>(page, "SeasonsSection").Visibility = Visibility.Collapsed;
        Call(page, "UpdateResponsiveLayout", (double)width);
        page.UpdateLayout();
        await Task.Delay(100);

        var grid = Named<Grid>(page, "EpisodesPanel");
        var captions = Descendants(grid).OfType<EpisodeCardCaption>().ToArray();
        Require(captions.Length == 2 && captions[0].TitleText.Text == (sport ? Game : "S01E05 · " + Pilot),
            "Series detail episode title has the wrong prefix.");
        if (sport)
        {
            Require(captions[0].MetadataRow.Visibility == Visibility.Visible && captions[0].MetadataText.Text.StartsWith(Date)
                && AutomationProperties.GetName(captions[0].TitleText) == Game,
                "The sports date is missing from the visible detail caption or the title announces its synthetic number.");
        }

        var scroll = Named<ScrollViewer>(page, "EpisodesScroll");
        scroll.StartBringIntoView();
        page.UpdateLayout();
        await MediaParityNativeFixture.CaptureAsync(host, $"episode-air-date-detail-{(sport ? "dated" : "numbered")}-{width}.png");

        var episode = new MediaItemDetail { Type = "episode", ContentId = "fixture-first", SeriesId = "fixture-series",
            SeriesTitle = "Fixture series", Title = title, SeasonNumber = season, EpisodeNumber = 5, AirDate = Date, EpisodeLabels = mode };
        page.ViewModel.Item = episode;
        Call(page, "UpdateUI");
        var expected = sport ? Date : AppStrings.Get("web.detail.episodes.numbered", new Dictionary<string, object?> { ["episode"] = 5 });
        Require(Named<Panel>(page, "BreadcrumbPanel").Children.OfType<TextBlock>().Any(text => text.Text == expected),
            "Episode detail breadcrumb did not show the expected label.");
        host.Children.Remove(page);
        Program.Log($"PASS: {(sport ? "date-labelled" : "numbered")} series episode list and detail breadcrumb at {width}px.");
    }

    private static MediaItem Card(string id, string series, string title, int season, int episode, string? mode)
        => new() { ContentId = id, SeriesId = id + "-series", SeriesTitle = series, Title = title, Type = "episode",
            SeasonNumber = season, EpisodeNumber = episode, EpisodeLabels = mode, AirDate = Date, PositionSeconds = 300, DurationSeconds = 1200 };

    private static async Task CheckEpisodeRange(Grid host, int width, int height)
    {
        const string firstTitle = "The Observatory";
        const string laterTitle = "A Signal in the Dark";
        const string laterOverview = "An unexpected signal leads the team back to the observatory.";
        var page = new ItemDetailPage { Width = width, Height = height };
        host.Children.Add(page);
        try
        {
            var row = new Episode
            {
                ContentId = "fixture-range", SeasonNumber = 1, EpisodeNumber = 2, EpisodeNumberEnd = 3,
                Title = firstTitle, Runtime = 86, Overview = "A new team arrives at a remote observatory.",
                SpannedEpisodes = [new()
                {
                    ContentId = "fixture-folded", EpisodeNumber = 3, Title = laterTitle,
                    Overview = laterOverview, MachineTranslatedFields = ["overview"],
                }],
            };
            var next = new Episode { ContentId = "fixture-next", SeasonNumber = 1, EpisodeNumber = 4, Title = "Next episode" };
            page.ViewModel.Item = new MediaItemDetail
            {
                Type = "season", ContentId = "fixture-season", SeasonNumber = 1, Title = "Season 1",
                SeriesTitle = "Night Signals", EpisodeCount = 3,
            };
            page.ViewModel.Episodes.Add(row);
            page.ViewModel.Episodes.Add(next);
            Call(page, "UpdateUI");
            Call(page, "BuildEpisodeRows");
            Call(page, "UpdateResponsiveLayout", (double)width);
            page.UpdateLayout();
            var grid = Named<Grid>(page, "EpisodesPanel");
            var captions = Descendants(grid).OfType<EpisodeCardCaption>().ToArray();
            Require(captions.Length == 2 && captions[0].TitleText.Text == "S01E02–E03 · " + firstTitle &&
                AutomationProperties.GetName(captions[0].TitleText) == "Season 1, Episodes 2 to 3, " + firstTitle &&
                Descendants(captions[0]).OfType<TextBlock>().Any(text => text.Text == "2 episodes") &&
                !Descendants(captions[1]).OfType<Border>().Any(border => border.Name == "EpisodeRangeBadge"),
                "Season episode cards did not distinguish the range row from the single episode.");
            await MediaParityNativeFixture.CaptureAsync(grid, $"multi-episode-season-{width}.png");

            var rows = (List<Episode>)typeof(ItemDetailPage).GetField("_siblingEpisodes",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            rows.Add(row);
            page.ViewModel.Item = new MediaItemDetail
            {
                Type = "episode", ContentId = row.ContentId, SeriesId = "fixture-series", SeriesTitle = "Night Signals",
                SeasonNumber = 1, EpisodeNumber = 2, Title = firstTitle, Overview = row.Overview,
                UserData = new() { Played = true },
            };
            Call(page, "UpdateUI");
            Call(page, "UpdateEpisodeRangePresentation");
            var breadcrumb = Named<Panel>(page, "BreadcrumbPanel");
            Require(breadcrumb.Children.OfType<TextBlock>().Last().Text == "Episodes 2–3",
                "The range row lost its episode breadcrumb when it was the only season row.");
            var tabs = Named<StackPanel>(page, "EpisodePartsTabs");
            var buttons = tabs.Children.OfType<ToggleButton>().ToArray();
            Require(buttons.Length == 2 && buttons[0].IsTabStop && !buttons[1].IsTabStop,
                "A differing pair should have two buttons and one tab stop.");
            var expectedCode = width < 640 ? "E03" : $"E03 · {laterTitle}";
            Require(((TextBlock)buttons[1].Content).Text == expectedCode, "Responsive episode part label was wrong.");
            var last = (int)Call(page, "EpisodePartIndexForKey", Windows.System.VirtualKey.End, 0)!;
            Require(last == 1 && (int)Call(page, "EpisodePartIndexForKey", Windows.System.VirtualKey.Left, 0)! == 1,
                "Episode part keyboard navigation did not reach the last tab or wrap.");
            Call(page, "SelectEpisodePart", last);
            Require(buttons[1].IsTabStop && !buttons[0].IsTabStop &&
                Named<ExpandableDescription>(page, "OverviewText").Text == laterOverview &&
                Named<TextBlock>(page, "OverviewTranslationLabel").Visibility == Visibility.Visible,
                "The selected part did not display its overview and translation label.");
            page.UpdateLayout();
            await MediaParityNativeFixture.CaptureAsync(Named<FrameworkElement>(page, "HeroInfoPanel"),
                $"multi-episode-parts-{width}.png");

            page.ViewModel.Item = new MediaItemDetail
            {
                Type = "episode", ContentId = "fixture-folded", SeriesId = "fixture-series", SeriesTitle = "Night Signals",
                SeasonNumber = 1, EpisodeNumber = 3, Title = laterTitle, Overview = laterOverview,
            };
            Call(page, "UpdateUI");
            Call(page, "UpdateEpisodeRangePresentation");
            rows.Add(next);
            var currentIndex = (int)Call(page, "BuildSiblingEpisodeCards")!;
            var link = Named<HyperlinkButton>(page, "EpisodePartOfLink");
            Require(currentIndex == 0 && Equals(link.Tag, row.ContentId) &&
                Descendants(link).OfType<TextBlock>().Any(text => text.Text == "Part of S01E02–E03 · " + firstTitle) &&
                breadcrumb.Children.OfType<TextBlock>().Last().Text == "Episode 3" && tabs.Children.Count == 0,
                "The folded episode did not link to and highlight the containing episode row.");
            page.UpdateLayout();
            await MediaParityNativeFixture.CaptureAsync(Named<FrameworkElement>(page, "HeroInfoPanel"),
                $"multi-episode-folded-{width}.png");
            Program.Log($"PASS: season range card, detail part descriptions and folded-episode link and rail identity at {width}px.");
        }
        finally { host.Children.Remove(page); }
    }

    private static T Named<T>(FrameworkElement owner, string name) where T : class
        => (T)owner.FindName(name);

    private static object? Call(object owner, string name, params object[] arguments)
        => owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, arguments);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                yield return child;
                foreach (var node in Descendants(child)) yield return node;
            }
            yield break;
        }
        if (root is Border { Child: { } childElement })
        {
            yield return childElement;
            foreach (var node in Descendants(childElement)) yield return node;
            yield break;
        }
        if (root is ContentControl { Content: DependencyObject content })
        {
            yield return content;
            foreach (var node in Descendants(content)) yield return node;
            yield break;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var node in Descendants(child)) yield return node;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
