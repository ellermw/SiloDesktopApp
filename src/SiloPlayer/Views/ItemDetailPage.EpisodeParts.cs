using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.System;
using Windows.UI.Core;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage
{
    private Episode? _episodeRangeRow;
    private Border? _episodeHeroRangeBadge;
    private TextBlock? _episodeBreadcrumb;
    private SpannedEpisode? _selectedEpisodePart;
    private string? _episodePartsContentId;
    private bool _compactEpisodeParts;

    private string EpisodeBreadcrumbLabel(MediaItemDetail item, int number)
        => DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)
            ?? (_episodeRangeRow is { } row && EpisodeRange.End(row) is { } end
                ? AppStrings.Get("web.detail.episodes.numberedRange",
                    new Dictionary<string, object?> { ["start"] = number, ["end"] = end }, $"Episodes {number}–{end}")
                : AppStrings.Get("web.detail.episodes.numbered", new Dictionary<string, object?> { ["episode"] = number }));

    private void UpdateEpisodeRangePresentation()
    {
        var item = ViewModel.Item;
        Episode? row = null;
        if (item?.Type == "episode")
        {
            if (_seriesScreen is { } screen) row = screen.Rail.EpisodeById(item.ContentId);
            else if (EpisodeRange.IndexOfRow(_siblingEpisodes, item.ContentId) is var index && index >= 0)
                row = _siblingEpisodes[index];
        }
        _episodeRangeRow = row is not null && (_seriesScreen != null || row.ContentId == item?.ContentId) && EpisodeRange.Count(row) > 1
            ? row : null;
        if (item != null) UpdateSeriesEpisodeTitle(item);
        if (item?.EpisodeNumber is { } episode && _episodeBreadcrumb is { } breadcrumb)
            breadcrumb.Text = EpisodeBreadcrumbLabel(item, episode);

        if (_episodeHeroRangeBadge is not null) HeroMetadataRow.Children.Remove(_episodeHeroRangeBadge);
        _episodeHeroRangeBadge = _episodeRangeRow is { } range ? EpisodeRangeBadge.Create(EpisodeRange.Count(range)) : null;
        if (_episodeHeroRangeBadge is not null) HeroMetadataRow.Children.Insert(0, _episodeHeroRangeBadge);

        EpisodePartOfLink.Visibility = Visibility.Collapsed;
        EpisodePartOfLink.Tag = null;
        EpisodePartOfLink.Content = null;
        AutomationProperties.SetLabeledBy(EpisodePartOfLink, null);
        if (row is not null && row.ContentId != item?.ContentId)
        {
            var label = MediaItemCardActions.BindText(new TextBlock
            {
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                TextReadingOrder = TextReadingOrder.DetectFromContent,
                VerticalAlignment = VerticalAlignment.Center,
            }, "Text", element => element.Text = AppStrings.Get("web.detail.episodes.partOf",
                new Dictionary<string, object?> { ["code"] = EpisodeRange.Code(row), ["title"] = row.Title },
                $"Part of {EpisodeRange.Code(row)} · {row.Title}"));
            var content = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
            content.Children.Add(EpisodeRangeBadge.Create(EpisodeRange.Count(row)));
            content.Children.Add(label);
            EpisodePartOfLink.Content = content;
            EpisodePartOfLink.Tag = row.ContentId;
            AutomationProperties.SetLabeledBy(EpisodePartOfLink, label);
            EpisodePartOfLink.Visibility = Visibility.Visible;
        }

        var selectedId = _selectedEpisodePart?.ContentId;
        _selectedEpisodePart = null;
        if (_episodeRangeRow is not { SpannedEpisodes: { } spanned } first || !EpisodeRange.PartsDiffer(first))
        {
            EpisodePartsTabs.Children.Clear();
            EpisodePartsHeader.Visibility = Visibility.Collapsed;
            _episodePartsContentId = null;
            UpdateEpisodePartTitles();
            if (item?.Type == "episode") RenderOverview();
            SyncEpisodePartRecap();
            return;
        }

        SpannedEpisode[] parts =
        [
            new()
            {
                ContentId = first.ContentId,
                EpisodeNumber = first.EpisodeNumber,
                Title = first.Title,
                Overview = first.Overview,
                MachineTranslatedFields = first.MachineTranslatedFields,
            },
            .. spanned,
        ];
        var selectedIndex = Array.FindIndex(parts, part => part.ContentId == selectedId);
        if (selectedIndex < 0) selectedIndex = Array.FindIndex(parts, part => part.ContentId == item?.ContentId);
        // A refresh of the same parts keeps their tabs, and with them the viewer's focus and scroll position.
        var tabs = EpisodePartsTabs.Children.OfType<ToggleButton>().ToArray();
        if (_episodePartsContentId == first.ContentId && tabs.Length == parts.Length && tabs.Zip(parts).All(pair =>
            pair.First.Tag is SpannedEpisode shown && shown.ContentId == pair.Second.ContentId
            && shown.EpisodeNumber == pair.Second.EpisodeNumber && shown.Title == pair.Second.Title))
        {
            for (var index = 0; index < tabs.Length; index++) tabs[index].Tag = parts[index];
        }
        else
        {
            EpisodePartsTabs.Children.Clear();
            foreach (var part in parts) AddEpisodePartTab(first.SeasonNumber, part);
        }
        _episodePartsContentId = first.ContentId;
        EpisodePartsHeader.Visibility = Visibility.Visible;
        SelectEpisodePart(Math.Max(0, selectedIndex));
    }

    private void ClearEpisodeRangePresentation()
    {
        _episodeRangeRow = null;
        _selectedEpisodePart = null;
        _episodePartsContentId = null;
        if (_episodeHeroRangeBadge is not null) HeroMetadataRow.Children.Remove(_episodeHeroRangeBadge);
        _episodeHeroRangeBadge = null;
        EpisodePartOfLink.Visibility = Visibility.Collapsed;
        EpisodePartOfLink.Tag = null;
        EpisodePartOfLink.Content = null;
        AutomationProperties.SetLabeledBy(EpisodePartOfLink, null);
        EpisodePartsTabs.Children.Clear();
        EpisodePartsHeader.Visibility = Visibility.Collapsed;
        UpdateEpisodePartTitles();
        SyncEpisodePartRecap();
    }

    private void EpisodePartOfLink_Click(object sender, RoutedEventArgs e)
    {
        if (EpisodePartOfLink.Tag is string id)
        {
            if (_seriesScreen != null && _episodeRangeRow is { } row && row.ContentId == id)
            {
                OpenSeriesEpisode(row);
                return;
            }
            App.Services.GetRequiredService<NavigationService>()
                .Navigate<ItemDetailPage>(MediaNavigationContext.Detail(id, ViewModel.LibraryId));
        }
    }

    private static string EpisodePartName(SpannedEpisode part) => !string.IsNullOrWhiteSpace(part.Title)
        ? part.Title.Trim()
        : AppStrings.Get("web.detail.episodes.numbered",
            new Dictionary<string, object?> { ["episode"] = part.EpisodeNumber }, $"Episode {part.EpisodeNumber}");

    private void AddEpisodePartTab(int season, SpannedEpisode part)
    {
        var index = EpisodePartsTabs.Children.Count;
        var tab = new ToggleButton
        {
            Content = new TextBlock
            {
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextReadingOrder = TextReadingOrder.DetectFromContent,
            },
            Tag = part,
            MaxWidth = 256,
            MinWidth = 0,
            MinHeight = 26,
            Padding = new Thickness(12, 3, 12, 3),
            CornerRadius = new CornerRadius(16),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        var resources = Application.Current.Resources;
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var state in new[] { "Checked", "CheckedPointerOver", "CheckedPressed" })
        {
            tab.Resources[$"ToggleButtonBackground{state}"] = resources["PrimaryTextBrush"];
            tab.Resources[$"ToggleButtonForeground{state}"] = resources["AppBackgroundBrush"];
            tab.Resources[$"ToggleButtonBorderBrush{state}"] = transparent;
        }
        tab.Resources["ToggleButtonBackgroundPointerOver"] = resources["SurfaceBrush"];
        tab.Resources["ToggleButtonBackgroundPressed"] = resources["SurfaceRaisedBrush"];
        tab.Resources["ToggleButtonForegroundPointerOver"] = resources["PrimaryTextBrush"];
        MediaItemCardActions.BindText(tab, "Name", element => AutomationProperties.SetName(element,
            AppStrings.Get(season == 0 ? "web.detail.episodes.spokenSpecialTitled" : "web.detail.episodes.spokenTitled",
                new Dictionary<string, object?>
                {
                    ["season"] = season, ["episode"] = part.EpisodeNumber, ["title"] = EpisodePartName(part),
                })));
        tab.Click += (_, _) => SelectEpisodePart(index);
        tab.AddHandler(KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (new[] { VirtualKey.Menu, VirtualKey.Control, VirtualKey.LeftWindows, VirtualKey.RightWindows, VirtualKey.Shift }
                .Any(key => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down)))
                return;
            var next = EpisodePartIndexForKey(args.Key, index);
            if (next < 0) return;
            args.Handled = true;
            SelectEpisodePart(next);
            ((Control)EpisodePartsTabs.Children[next]).Focus(FocusState.Keyboard);
        }), handledEventsToo: true);
        EpisodePartsTabs.Children.Add(tab);
    }

    private int EpisodePartIndexForKey(VirtualKey key, int index)
    {
        var count = EpisodePartsTabs.Children.Count;
        var direction = EpisodePartsTabs.FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        return key switch
        {
            VirtualKey.Home => 0,
            VirtualKey.End => count - 1,
            VirtualKey.Left => (index - direction + count) % count,
            VirtualKey.Right => (index + direction + count) % count,
            _ => -1,
        };
    }

    private void SelectEpisodePart(int index)
    {
        var selected = (ToggleButton)EpisodePartsTabs.Children[index];
        var part = (SpannedEpisode)selected.Tag;
        _selectedEpisodePart = part.ContentId == ViewModel.Item?.ContentId ? null : part;
        var resources = Application.Current.Resources;
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var tab in EpisodePartsTabs.Children.OfType<ToggleButton>())
        {
            var active = ReferenceEquals(tab, selected);
            tab.IsChecked = active;
            tab.IsTabStop = active;
            tab.Background = active ? (Brush)resources["PrimaryTextBrush"] : transparent;
            tab.BorderBrush = active ? transparent : (Brush)resources["BorderBrush"];
            tab.Foreground = (Brush)resources[active ? "AppBackgroundBrush" : "SecondaryTextBrush"];
        }
        AutomationProperties.SetLabeledBy(OverviewText, selected);
        UpdateEpisodePartTitles();
        RenderOverview();
        SyncEpisodePartRecap();
    }

    private void UpdateEpisodePartTitles()
    {
        foreach (var tab in EpisodePartsTabs.Children.OfType<ToggleButton>())
        {
            if (tab.Tag is not SpannedEpisode part || tab.Content is not TextBlock title) continue;
            MediaItemCardActions.BindText(title, "Text", element =>
            {
                var episode = part.EpisodeNumber.ToString("D2", CultureInfo.InvariantCulture);
                var code = AppStrings.Get("web.detail.episodes.partCode",
                    new Dictionary<string, object?> { ["episode"] = episode }, $"E{episode}");
                element.Text = _compactEpisodeParts ? code : $"{code} · {EpisodePartName(part)}";
            });
        }
        var activeTab = EpisodePartsTabs.Children.OfType<ToggleButton>().FirstOrDefault(tab => tab.IsChecked == true);
        EpisodePartTitle.Visibility = _compactEpisodeParts && activeTab is not null ? Visibility.Visible : Visibility.Collapsed;
        if (activeTab?.Tag is SpannedEpisode activePart)
            MediaItemCardActions.BindText(EpisodePartTitle, "Text", element => element.Text = EpisodePartName(activePart));
        else
            AutomationProperties.SetLabeledBy(OverviewText, null);
    }
}
