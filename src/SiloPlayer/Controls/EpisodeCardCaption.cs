using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>The shared caption below detail grid and sibling-carousel stills.</summary>
public sealed partial class EpisodeCardCaption : StackPanel
{
    public Grid WatchedIndicator { get; }
    public TextBlock TitleText { get; }
    public TextBlock MetadataText { get; }
    public TextBlock OverviewText { get; }
    public Grid MetadataRow { get; }
    public EpisodeCaptionPresentation Presentation { get; private set; }
    private readonly FrameworkElement _translationIndicator;
    private readonly bool _seriesRail;
    private readonly Episode? _playbackEpisode;

    public EpisodeCardCaption(Episode episode, string? formattedAirDate, bool hideOverview,
        bool compactTv, bool current, string? episodeLabels = null, bool seriesRail = false, Episode? playbackEpisode = null)
        : this(episode, formattedAirDate, hideOverview, compactTv, current, episode.UserData?.Played == true, episodeLabels, seriesRail, playbackEpisode) { }

    public EpisodeCardCaption(Episode episode, string? formattedAirDate, bool hideOverview,
        bool compactTv, bool current, bool watched, string? episodeLabels = null, bool seriesRail = false, Episode? playbackEpisode = null)
    {
        Name = "EpisodeCardCaption";
        _playbackEpisode = playbackEpisode;
        _seriesRail = seriesRail;
        Presentation = Present(episode, formattedAirDate, hideOverview, episodeLabels);
        Spacing = 4;
        Margin = new Thickness(0, 8, 0, 0);
        var muted = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        TitleText = new TextBlock
        {
            Text = Presentation.Title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources[current ? "AccentTextBrush" : "PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        };
        AutomationProperties.SetName(TitleText, Presentation.SpokenTitle);
        var titleRow = new Grid { ColumnSpacing = 8 };
        titleRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        titleRow.Children.Add(TitleText);
        WatchedIndicator = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
            Visibility = watched ? Visibility.Visible : Visibility.Collapsed };
        SiloPlayer.Services.Localized.SetName(WatchedIndicator, "web.item.card.watched");
        WatchedIndicator.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Stroke = muted, StrokeThickness = 1.5 });
        WatchedIndicator.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 8, Foreground = muted,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(WatchedIndicator, 1);
        if (!seriesRail) titleRow.Children.Add(WatchedIndicator);
        Children.Add(titleRow);

        MetadataRow = new Grid { ColumnSpacing = 8 };
        var metadataColumn = 0;
        if (Presentation.EpisodeCount > 1)
        {
            MetadataRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            MetadataRow.Children.Add(EpisodeRangeBadge.Create(Presentation.EpisodeCount));
            metadataColumn = 1;
        }
        MetadataRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        MetadataRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        MetadataRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        MetadataText = new TextBlock { Text = Presentation.Metadata, FontSize = 12, Foreground = muted,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        if (Presentation.EpisodeCount > 1) MetadataText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(MetadataText, metadataColumn);
        MetadataRow.Children.Add(MetadataText);
        if (Presentation.ShowUnreadable)
        {
            var notice = new TextBlock { Text = "⚠ Damaged file", FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["ErrorBrush"], VerticalAlignment = VerticalAlignment.Center };
            SiloPlayer.Services.Localized.SetToolTip(notice, "web.player.unreadableFile.title");
            SiloPlayer.Services.Localized.SetText(notice, "web.player.unreadableFile.label");
            Grid.SetColumn(notice, metadataColumn + 1); MetadataRow.Children.Add(notice);
        }
        _translationIndicator = WebUiIcon.Create("languages", 14, muted);
        _translationIndicator.Visibility = Presentation.ShowTranslation ? Visibility.Visible : Visibility.Collapsed;
        MediaItemCardActions.Localize(_translationIndicator, toolTip: "web.detail.translation.machineTranslated", name: "web.detail.translation.machineTranslated");
        Grid.SetColumn(_translationIndicator, metadataColumn + 2); MetadataRow.Children.Add(_translationIndicator);
        UpdateMetadataVisibility(compactTv, episodeLabels);
        Children.Add(MetadataRow);
        OverviewText = new TextBlock
        {
            Text = Presentation.Overview, FontSize = 12, Foreground = muted,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 3, LineHeight = 18, MinHeight = 54,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Visibility = !seriesRail && (compactTv || Presentation.Overview.Length == 0) ? Visibility.Collapsed : Visibility.Visible,
        };
        Children.Add(OverviewText);
        MediaItemCardActions.BindText(this, "Caption", _ => RefreshDisplay(episode, formattedAirDate, hideOverview, episodeLabels));
    }

    public void UpdateState(Episode episode, string? formattedAirDate, bool hideOverview, bool compactTv, bool watched,
        string? episodeLabels = null)
    {
        Presentation = Present(episode, formattedAirDate, hideOverview, episodeLabels);
        WatchedIndicator.Visibility = watched ? Visibility.Visible : Visibility.Collapsed;
        OverviewText.Text = Presentation.Overview;
        OverviewText.Visibility = !_seriesRail && (compactTv || Presentation.Overview.Length == 0) ? Visibility.Collapsed : Visibility.Visible;
        _translationIndicator.Visibility = Presentation.ShowTranslation ? Visibility.Visible : Visibility.Collapsed;
        MediaItemCardActions.BindText(this, "Caption", _ => RefreshDisplay(episode, formattedAirDate, hideOverview, episodeLabels));
        UpdateMetadataVisibility(compactTv, episodeLabels);
    }

    internal void UpdateMetadataVisibility(bool compactTv, string? episodeLabels)
        => MetadataRow.Visibility = Presentation.EpisodeCount == 1 &&
            (compactTv && !EpisodeLabels.UsesAirDate(episodeLabels) || Presentation.Metadata.Length == 0 &&
                !Presentation.ShowUnreadable && !Presentation.ShowTranslation) ? Visibility.Collapsed : Visibility.Visible;
}
