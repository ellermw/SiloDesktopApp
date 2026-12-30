using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private readonly Grid _previewHost = new();
    private readonly Grid _previewContent = new();
    private readonly StackPanel _previewFeedback = new() { Spacing = 10, Margin = new Thickness(0, 0, 0, 10) };
    private readonly StackPanel _previewDetails = new() { Spacing = 10 };
    private ScrollViewer? _previewDetailsScroll;
    private Grid? _previewPanes;
    private AdminCustomSeasons? _shownFits;
    private (AdminCustomSeasons Data, bool Absolute, string Structure, string Files, string Order,
        bool Narrow, string Language, long? Season, bool ShowFiles)? _previewKey;
    private long? _previewSeason;
    private bool _showUnmatched;

    private static string A(string key, params (string Name, object Value)[] args)
        => AppStrings.Get("web.item.arrangeSeasons." + key,
            args.ToDictionary(arg => arg.Name, arg => (object?)arg.Value));

    private void RenderPreview(EpisodeOrderEditorState state, bool? absolute = null, bool held = false)
    {
        MountPreview();

        var hasCurrentFit = _fitCache.TryGetValue(state.FitBasis, out var response);
        var data = response?.Body;
        var loading = !hasCurrentFit && !_fitsFailed;
        _previewFeedback.Children.Clear();
        _previewFeedback.Visibility = hasCurrentFit && !held ? Visibility.Collapsed : Visibility.Visible;
        if (!hasCurrentFit)
        {
            var status = Text(T(_fitsFailed ? "preview.failed" : "preview.loading"), 14, muted: true);
            status.TextAlignment = TextAlignment.Center;
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 12) };
            if (loading) line.Children.Add(new ProgressRing { Width = 16, Height = 16, IsActive = true });
            // The error needs the available width for wrapping at larger text sizes.
            _previewFeedback.Children.Add(loading ? line : status);
            if (loading) line.Children.Add(status);
        }
        else if (held)
        {
            _previewFeedback.Children.Add(new ProgressRing { Width = 16, Height = 16, IsActive = true,
                HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false });
        }

        _previewContent.Opacity = loading || held ? .5 : 1;
        _previewContent.IsHitTestVisible = hasCurrentFit && !_saving && !held;
        _previewContent.Visibility = (!hasCurrentFit && (_fitsFailed || _shownFits == null))
            ? Visibility.Collapsed : Visibility.Visible;
        foreach (var control in EditorDialogPresentation.Descendants<Control>(_previewContent))
            if (control is Button or RadioButton) control.IsEnabled = hasCurrentFit && !_saving && !held;
        if (!hasCurrentFit) return;

        var key = (data!, absolute ?? state.Draft.Layout == "absolute", state.Structure, state.Draft.Files,
            state.ChosenOrder, _narrow, AppStrings.Language, _previewSeason, _showUnmatched);
        if (_previewKey == key) return;
        _previewKey = key;
        _shownFits = data;
        _previewDetails.Children.Clear();
        if (_previewPanes != null) _previewContent.Children.Remove(_previewPanes);

        var preview = new EpisodeOrderPreview(data!, key.Item2, state.Structure, state.Draft.Files);
        if (!preview.HasProvider)
        {
            _previewDetails.Children.Add(PreviewNotice(T("preview.empty"), false));
            return;
        }
        var stats = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 8) };
        var linked = preview.RegularLinked;
        var count = preview.RegularCount;
        var files = Text(T("preview.withFile", ("linked", linked), ("count", count)), 12, muted: true);
        if (preview.Missing > 0 || linked < count) files.Foreground = Brush("WarningBrush");
        stats.Children.Add(Text(A("seasonCount", ("count", preview.Regular.Count)), 12, muted: true));
        stats.Children.Add(files);
        if (preview.Specials is { Episodes.Count: > 0 } specials) stats.Children.Add(Text(SeasonFiles(specials), 12, muted: true));
        stats.Children.Add(Text(T("readOnlyHint"), 12, muted: true));
        FrameworkElement statsContent = stats;
        if (!_narrow)
        {
            var statsGrid = new Grid { ColumnSpacing = 14, Margin = stats.Margin };
            stats.Margin = new Thickness(0);
            while (stats.Children.Count > 0)
            {
                var stat = (FrameworkElement)stats.Children[0];
                stats.Children.RemoveAt(0);
                var column = statsGrid.ColumnDefinitions.Count;
                statsGrid.ColumnDefinitions.Add(new() { Width = new GridLength(column == 0 ? .6 : 1, GridUnitType.Star) });
                Grid.SetColumn(stat, column);
                statsGrid.Children.Add(stat);
            }
            statsContent = statsGrid;
        }
        _previewDetails.Children.Add(new Border { BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1), Child = statsContent });

        if (preview.FellBack)
            _previewDetails.Children.Add(PreviewNotice(T("preview.fallback",
                ("provider", EpisodeOrderText.ProviderLabel(state.Structure)),
                ("other", EpisodeOrderText.ProviderLabel(preview.Provider))), false));
        if (preview.Mismatched > 0)
            _previewDetails.Children.Add(PreviewNotice(T("preview.titleMismatch", ("count", preview.Mismatched)), true,
                Text(T("preview.titleMismatchBody"), 12, muted: true), ReadFilesAs(preview.TitleSuggestion, state)));
        if (preview.Missing > 0)
            _previewDetails.Children.Add(PreviewNotice(T("preview.unmatchedTitle", ("count", preview.Missing)), true,
                UnmatchedFiles(preview, state), ReadFilesAs(preview.PlacementSuggestion, state)));

        if (preview.SelectSeason(_previewSeason) is not { } selected) return;
        var panes = new Grid { ColumnSpacing = 20, RowSpacing = 14, Margin = new Thickness(0, 10, 0, 0) };
        var sidebar = new StackPanel { Spacing = 5 };
        foreach (var season in preview.Seasons)
        {
            var name = ArrangeSeasons.SeasonLabel(season.Number, season.Title);
            var meta = A("episodeCount", ("count", season.Episodes.Count)) + " · " + SeasonFiles(season);
            var target = "episode-order-preview-season-" + season.Number;
            var contents = ArtworkLine(season.Number != 0 ? FrameArtwork(season.PosterUrl, 32, 48) : null, 10,
                Text(name, 14, bold: true), Text(meta, 12, muted: true));
            var choice = new RadioButton
            {
                GroupName = "episode-order-preview-seasons" + _radioScope, Content = contents, IsChecked = season.Number == selected.Number,
                MinWidth = 0, Padding = new Thickness(6, 4, 7, 4), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                IsEnabled = !_saving,
                BorderBrush = season.Number == selected.Number ? Tinted("AccentMarkBrush", .45) : Tinted("BorderBrush", 0),
                Background = season.Number == selected.Number ? Tinted("AccentBrush", .12) : Tinted("SurfaceBrush", 0),
            };
            AutomationProperties.SetAutomationId(choice, target);
            AutomationProperties.SetName(choice, name + " · " + meta);
            choice.Checked += (_, _) =>
            {
                _previewSeason = season.Number;
                RenderPreview(state);
                FocusPreview(target);
            };
            sidebar.Children.Add(choice);
        }
        var episodes = new StackPanel { Spacing = 10 };
        var provider = EpisodeOrderText.ProviderLabel(preview.Provider);
        var metadata = !preview.Absolute && selected.Number != 0;
        var seasonHeading = Text(ArrangeSeasons.SeasonLabel(selected.Number, selected.Title), 20, bold: true);
        AutomationProperties.SetHeadingLevel(seasonHeading, AutomationHeadingLevel.Level2);
        var header = new List<UIElement> { seasonHeading, Text(A("episodeCount", ("count", selected.Episodes.Count)), 14, muted: true) };
        if (metadata)
        {
            header.Add(Text(A("fromProvider", ("provider", provider), ("number", selected.Number)), 12, muted: true));
            if (selected.Overview.Length > 0)
            {
                var overview = Text(selected.Overview, 14, muted: true);
                overview.MaxLines = 3;
                overview.TextTrimming = TextTrimming.CharacterEllipsis;
                ToolTipService.SetToolTip(overview, selected.Overview);
                header.Add(overview);
            }
        }
        var poster = metadata && selected.PosterUrl is { Length: > 0 } ? FrameArtwork(selected.PosterUrl, 64, 96) : null;
        episodes.Children.Add(ArtworkLine(poster, 16, [.. header]));
        var repeater = EpisodeRows(selected.Episodes, index => EpisodeSummary(preview.Row(selected, index), provider));
        AutomationProperties.SetAutomationId(repeater, "episode-order-preview-episodes");
        episodes.Children.Add(repeater);
        PlaceEpisodePanes(panes, sidebar, episodes);
        Grid.SetRow(panes, 1);
        _previewPanes = panes;
        _previewContent.Children.Add(panes);
        LimitPreviewDetails();
    }

    private void MountPreview()
    {
        if (_previewDetailsScroll == null)
        {
            _previewHost.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _previewHost.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            _previewContent.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _previewContent.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(_previewContent, 1);
            _previewHost.Children.Add(_previewFeedback);
            _previewHost.Children.Add(_previewContent);
            _previewDetailsScroll = Scroll(_previewDetails);
            _previewDetailsScroll.Padding = new Thickness(0, 0, 16, 0);
            AutomationProperties.SetAutomationId(_previewDetailsScroll, "episode-order-preview-details-scroll");
            _previewDetailsScroll.Content = null;
            _previewContent.SizeChanged += (_, _) => LimitPreviewDetails();
        }

        if (_narrow && !_previewContent.Children.Contains(_previewDetails))
        {
            _previewContent.Children.Remove(_previewDetailsScroll);
            _previewDetailsScroll.Content = null;
            _previewContent.Children.Insert(0, _previewDetails);
        }
        else if (!_narrow && !_previewContent.Children.Contains(_previewDetailsScroll))
        {
            _previewContent.Children.Remove(_previewDetails);
            _previewDetailsScroll.Content = _previewDetails;
            _previewContent.Children.Insert(0, _previewDetailsScroll);
        }
    }

    private void LimitPreviewDetails()
    {
        if (_narrow || _previewDetailsScroll == null || _previewContent.ActualHeight <= 0) return;
        // In a short wide dialog the notices may scroll in their own region
        // instead of displacing the pickers or using up both list viewports.
        _previewDetailsScroll.MaxHeight = Math.Max(0, _previewContent.ActualHeight - (_previewPanes == null ? 0 : 104));
    }

    private (ScrollViewer? Seasons, ScrollViewer? Episodes) PlaceEpisodePanes(Grid panes, FrameworkElement sidebar,
        FrameworkElement episodes, TextBlock? seasonsHint = null)
    {
        var navigation = new Grid();
        navigation.RowDefinitions.Add(new() { Height = GridLength.Auto });
        navigation.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var heading = Text(A("seasons"), 14, bold: true);
        heading.Margin = new Thickness(0, 0, 0, 5);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        AutomationProperties.SetAutomationId(heading, "episode-order-seasons-heading");
        if (seasonsHint == null) navigation.Children.Add(heading);
        else
        {
            var labels = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 5) };
            labels.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            labels.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            heading.Margin = new Thickness(0);
            seasonsHint.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(seasonsHint, 1);
            labels.Children.Add(heading);
            labels.Children.Add(seasonsHint);
            navigation.Children.Add(labels);
        }
        panes.Children.Add(navigation);
        if (_narrow)
        {
            panes.RowDefinitions.Add(new() { Height = GridLength.Auto });
            panes.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(sidebar, 1);
            navigation.Children.Add(sidebar);
            Grid.SetRow(episodes, 1);
            panes.Children.Add(episodes);
            return (null, null);
        }

        panes.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 420 });
        panes.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
        var seasonsScroll = Scroll(sidebar);
        seasonsScroll.Padding = new Thickness(0, 0, 12, 0);
        AutomationProperties.SetAutomationId(seasonsScroll, "episode-order-season-scroll");
        Grid.SetRow(seasonsScroll, 1);
        navigation.Children.Add(seasonsScroll);
        var episodesScroll = Scroll(episodes);
        episodesScroll.IsTabStop = true;
        episodesScroll.Padding = new Thickness(0, 0, 12, 0);
        AutomationProperties.SetAutomationId(episodesScroll, "episode-order-episode-scroll");
        Grid.SetColumn(episodesScroll, 1);
        panes.Children.Add(episodesScroll);
        return (seasonsScroll, episodesScroll);
    }

    private TextBlock Heading(StackPanel panel, string label, double size)
    {
        var heading = Text(label, size, bold: true);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        panel.Children.Add(heading);
        return heading;
    }

    private static ItemsRepeater EpisodeRows(object source, Func<int, FrameworkElement> realize)
    {
        var list = new ItemsRepeater
        {
            Layout = new StackLayout(),
            VerticalCacheLength = 1,
            ItemTemplate = (DataTemplate)XamlReader.Load(
                "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><ContentControl IsTabStop=\"False\" HorizontalContentAlignment=\"Stretch\" /></DataTemplate>"),
            ItemsSource = source,
        };
        list.ElementPrepared += (_, args) => ((ContentControl)args.Element).Content = realize(args.Index);
        list.ElementClearing += (_, args) => ((ContentControl)args.Element).Content = null;
        return list;
    }

    private FrameworkElement EpisodeSummary(EpisodeOrderPreviewRow row, string provider, bool arranged = false)
    {
        var episode = row.Episode;
        var code = EpisodeLabels.Code(row.Season, row.Number);
        var original = EpisodeLabels.Code(episode.ProviderSeason, episode.ProviderEpisode);
        var identical = code == original;
        var label = Text("", 12, muted: true);
        label.Inlines.Add(new Run { Text = identical ? provider + " " + code : code, FontFamily = new FontFamily("Consolas"),
            Foreground = Brush(identical ? "SecondaryTextBrush" : "PrimaryTextBrush") });
        if (!identical && AppStrings.TryGetTagged("web.item.arrangeSeasons.fromCode",
                new Dictionary<string, object?> { ["provider"] = provider, ["episode"] = original }, out var from, out var spans)
            && from != null)
        {
            label.Inlines.Add(new Run { Text = "  " });
            var cursor = 0;
            foreach (var span in spans)
            {
                label.Inlines.Add(new Run { Text = from[cursor..span.Start] });
                cursor = span.Start + span.Length;
                label.Inlines.Add(new Run { Text = from[span.Start..cursor], FontFamily = new FontFamily("Consolas") });
            }
            label.Inlines.Add(new Run { Text = from[cursor..] });
        }
        if (episode.AirDate is { } date)
            label.Inlines.Add(new Run { Text = "  " + date.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture) });
        var title = Text(EpisodeLabels.Name(episode.ProviderEpisode, episode.Title), 14);
        title.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        title.MaxLines = 1;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var titleLine = new Grid { ColumnSpacing = 8 };
        titleLine.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        titleLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 150 * _textScale });
        titleLine.Children.Add(title);
        var detail = new StackPanel { Spacing = 1, Children = { titleLine } };
        if (episode.PlacedAutomatically)
        {
            var auto = Text(A("placedAutomatically"), 10, bold: true);
            auto.Foreground = Brush("AccentTextBrush");
            var placed = new Border { Child = ArtworkLine(WebUiIcon.Create("sparkles", 12, Brush("AccentTextBrush")), 4, auto),
                Padding = new Thickness(6, 2, 6, 2), CornerRadius = new CornerRadius(4), Background = Tinted("AccentBrush", .15) };
            Grid.SetColumn(placed, 1);
            titleLine.Children.Add(placed);
        }
        label.MaxLines = 1;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.Children.Add(label);
        var file = Text(episode.File ?? A("noFile"), 12, muted: true);
        var fileLine = new Grid { MinHeight = Math.Ceiling(18 * _textScale) };
        file.VerticalAlignment = VerticalAlignment.Center;
        if (string.IsNullOrEmpty(episode.File))
        {
            file.Text = A("noFile");
            file.FontStyle = Windows.UI.Text.FontStyle.Italic;
            fileLine.Children.Add(file);
        }
        else
        {
            file.FontSize = 11 * _textScale;
            file.FontFamily = new FontFamily("Consolas");
            file.MaxLines = 1;
            file.TextTrimming = TextTrimming.CharacterEllipsis;
            var location = IconText("film", file);
            location.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(location, episode.File);
            fileLine.Children.Add(location);
        }
        detail.Children.Add(fileLine);
        var summary = new Grid { ColumnSpacing = 10 };
        const double positionWidth = 32;
        summary.ColumnDefinitions.Add(new() { Width = new GridLength(positionWidth) });
        summary.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var position = Text(row.Number.ToString(AppStrings.FormatCulture), 14, muted: true, bold: true);
        position.Width = positionWidth;
        position.VerticalAlignment = VerticalAlignment.Center;
        position.TextAlignment = TextAlignment.Center;
        position.TextWrapping = TextWrapping.NoWrap;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(position, FontNumeralAlignment.Tabular);
        AutomationProperties.SetAutomationId(position, "episode-order-position");
        summary.Children.Add(position);
        var details = ArtworkLine(_narrow ? null : FrameArtwork(episode.StillUrl, 78, 44), 12, detail);
        Grid.SetColumn(details, 1);
        summary.Children.Add(details);
        if (arranged) return summary;
        return new Border { Child = summary, Padding = new Thickness(10, 8, 8, 8),
            BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Brush("BorderBrush") };
    }

    private Border FrameArtwork(string? url, double width, double height)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var frame = new Border { Child = image, Width = width, Height = height, CornerRadius = new CornerRadius(6),
            Background = Brush("SurfaceRaisedBrush"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(image, AccessibilityView.Raw);
        if (url is { Length: > 0 })
        {
            var artwork = new AdminPosterArtwork(frame, "episode-order:" + _seriesId, () => Open && Current,
                _lifetime.Token, (int)width * 2, source => image.Source = source);
            artwork.SetUrl(_client.ResolveServerUrl(url));
        }
        return frame;
    }

    private static Grid ArtworkLine(FrameworkElement? artwork, double spacing, params UIElement[] lines)
    {
        var grid = new Grid { ColumnSpacing = artwork == null ? 0 : spacing };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (artwork != null) grid.Children.Add(artwork);
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var line in lines) text.Children.Add(line);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private string SeasonFiles(EpisodeOrderPreviewSeason season) => T(season.Number == 0 ? "preview.specialsWithFile" : "preview.withFile",
        ("linked", season.Linked), ("count", season.Episodes.Count));

    private Button? ReadFilesAs(string? suggestion, EpisodeOrderEditorState state)
    {
        if (suggestion == null) return null;
        var action = Command(T("preview.readAs", ("order", EpisodeOrderText.FileOrderLabel(suggestion, state.ChosenOrder))),
            "episode-order-preview-read-as-" + suggestion, "AccentButtonStyle");
        action.IsEnabled = !_saving;
        action.HorizontalAlignment = HorizontalAlignment.Left;
        action.Click += (_, _) =>
        {
            Edit(s => s.ChooseFiles(suggestion));
            (_fileTrigger.Visibility == Visibility.Visible ? _fileTrigger : _compact).Focus(FocusState.Keyboard);
        };
        return action;
    }

    private FrameworkElement? UnmatchedFiles(EpisodeOrderPreview preview, EpisodeOrderEditorState state)
    {
        if (preview.Unmatched.Count == 0) return null;
        const string id = "episode-order-preview-files";
        var list = new StackPanel { Spacing = 3 };
        var toggle = Command(T(_showUnmatched ? "preview.hideFiles" : "preview.showFiles"), id);
        toggle.IsEnabled = !_saving;
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        toggle.Click += (_, _) =>
        {
            _showUnmatched = !_showUnmatched;
            RenderPreview(state);
            FocusPreview(id);
        };
        list.Children.Add(toggle);
        if (!_showUnmatched) return list;
        var names = new StackPanel { Spacing = 3 };
        foreach (var name in preview.Unmatched)
        {
            var file = Text(name, 11, muted: true);
            file.FontFamily = new FontFamily("Consolas");
            names.Children.Add(file);
        }
        if (preview.Missing > preview.Unmatched.Count)
            names.Children.Add(Text(T("preview.moreFiles", ("count", preview.Missing - preview.Unmatched.Count)), 11, muted: true));
        names.Margin = new Thickness(0, 0, 10, 0);
        var scroll = Scroll(names);
        scroll.MaxHeight = 160;
        AutomationProperties.SetAutomationId(scroll, "episode-order-preview-files-scroll");
        list.Children.Add(scroll);
        return list;
    }

    private Border PreviewNotice(string title, bool warning, FrameworkElement? body = null, Button? action = null)
    {
        var label = Text(title, 13, bold: true);
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        var row = IconText(warning ? "warning" : "info", label, warning ? "WarningBrush" : "SecondaryTextBrush");
        if (body != null)
        {
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(body, 1);
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
        }
        var layout = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(row);
        if (action != null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            if (_narrow)
            {
                layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
                layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
                Grid.SetRow(action, 1);
            }
            else
            {
                layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 290 });
                Grid.SetColumn(action, 1);
            }
            layout.Children.Add(action);
        }
        return new Border { Child = layout, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 10),
            BorderThickness = new Thickness(1), BorderBrush = warning ? Tinted("WarningBrush", .4) : Brush("BorderBrush"),
            Background = warning ? Tinted("WarningBrush", .12) : Brush("SurfaceBrush") };
    }

    private void FocusPreview(string id) => DispatcherQueue.TryEnqueue(() =>
    {
        var control = EditorDialogPresentation.Descendants<Control>(_previewContent)
            .FirstOrDefault(control => AutomationProperties.GetAutomationId(control) == id);
        control?.Focus(FocusState.Keyboard);
    });
}
