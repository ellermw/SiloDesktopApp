using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using Windows.System;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage
{
    private ContentDialog? _seriesPicker;

    private void SeriesNavigation_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        // VK_OEM_2 does not have a named VirtualKey member.
        if ((int)args.Key != 0xBF || args.OriginalSource is TextBox or RichEditBox
            || _seriesScreen is not { Cards.Count: > SeriesEpisodeNavigation.PageSize }) return;
        args.Handled = true;
        _ = ShowSeriesPickerAsync(true);
    }

    private async Task ShowSeriesPickerAsync(bool search)
    {
        if (_seriesPicker != null || _seriesScreen is not { } screen || XamlRoot is not { } root
            || _navigationCts is not { } owner || screen.Cards.Count <= SeriesEpisodeNavigation.PageSize) return;
        var token = owner.Token;
        var selectedSeason = screen.Selected;
        var episodes = screen.Episodes;
        var cards = screen.Cards;
        var labels = screen.Series?.EpisodeLabels ?? ViewModel.Item?.EpisodeLabels;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = AppStrings.Get("web.detail.episodes.heading"),
            CloseButtonText = AppStrings.Get("common.cancel"),
        };
        _seriesPicker = dialog;
        bool Current() => ReferenceEquals(_seriesPicker, dialog) && !token.IsCancellationRequested
            && ReferenceEquals(_seriesScreen, screen) && ReferenceEquals(screen.Selected, selectedSeason);
        var searchBox = new TextBox { PlaceholderText = AppStrings.Get("web.search.placeholder"), Name = "SeriesEpisodeSearch" };
        AutomationProperties.SetName(searchBox, AppStrings.Get("web.search.label"));
        var shortcuts = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        var results = new StackPanel { Spacing = 6 };
        var rows = new ScrollViewer
        {
            MaxHeight = 320, Content = results, VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var content = new StackPanel { Spacing = 12, Children = { searchBox, shortcuts, rows } };
        if (root.Size.Width > 440) content.MinWidth = 360;
        dialog.Content = content;
        var target = screen.Series?.PlayContentId ?? (ViewModel.Item?.Type == "series" ? _playableContentId : null);
        var targetIndex = EpisodeRange.IndexOfRow(episodes, target);
        var latest = episodes.LastOrDefault();
        var page = (int?)null;
        Episode? chosen = null;
        string? chosenId = null;
        IReadOnlyList<SeriesEpisodeMatch> matches = [];
        var limit = 20;
        CancellationTokenSource? searchRead = null;
        void Choose(Episode episode, string id)
        {
            chosen = episode;
            chosenId = id;
            dialog.Hide();
        }
        Button LabeledButton(string label, Action action)
        {
            var button = SeriesButton("web.detail.episodes.heading", action);
            MediaItemCardActions.BindText(button, "Content", element => element.Content = label);
            return button;
        }

        if (targetIndex >= 0)
        {
            var episode = episodes[targetIndex];
            shortcuts.Children.Add(LabeledButton($"{AppStrings.Get("web.home.rows.kinds.nextUp")} {SeriesEpisodeCode(episode, target)}",
                () =>
                {
                    page = SeriesEpisodeNavigation.PageFor(cards, target);
                    _seriesRevealKey = target;
                    dialog.Hide();
                }));
        }
        if (latest != null)
            shortcuts.Children.Add(LabeledButton($"{AppStrings.Get("web.notifications.series.sortLatestEpisode")} {SeriesEpisodeCode(latest)}",
                () => Choose(latest, latest.ContentId)));

        void RenderRanges()
        {
            results.Children.Clear();
            var width = root.Size.Width;
            var columns = EpisodeLabels.UsesAirDate(labels) ? width < 640 ? 1 : 2 : width < 380 ? 2 : width < 640 ? 3 : 4;
            var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
            for (var col = 0; col < columns; col++) grid.ColumnDefinitions.Add(new());
            var count = SeriesEpisodeNavigation.PageCount(cards.Count);
            for (var index = 0; index < count; index++)
            {
                if (index % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var range = index;
                var watched = cards.Skip(index * SeriesEpisodeNavigation.PageSize).Take(SeriesEpisodeNavigation.PageSize)
                    .All(card => card.Kind == SeriesEpisodeKind.Playable && card.Episode.UserData?.Played == true);
                var text = SeriesRangeLabel(screen, index) + (watched ? " ✓" : "");
                var button = LabeledButton(text, () => { page = range; dialog.Hide(); });
                button.MinHeight = 44;
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                if (index == screen.Page)
                {
                    button.Background = SeriesBrush("AccentBrush");
                    button.Foreground = SeriesBrush("AccentForegroundBrush");
                    AutomationProperties.SetItemStatus(button, AppStrings.Get("web.detail.episodes.nowViewing"));
                    if (!search) dialog.Opened += (_, _) => button.Focus(FocusState.Programmatic);
                }
                Grid.SetColumn(button, index % columns);
                Grid.SetRow(button, index / columns);
                grid.Children.Add(button);
            }
            results.Children.Add(grid);
        }

        void RenderMatches()
        {
            results.Children.Clear();
            if (matches.Count == 0)
            {
                results.Children.Add(new TextBlock { Text = AppStrings.Get("web.search.noMatches"), Padding = new Thickness(4) });
                return;
            }
            foreach (var match in matches.Take(limit))
            {
                var button = LabeledButton($"\u200E{SeriesEpisodeCode(match.Row, match.ContentId)}\u200E  {match.Title}",
                    () => Choose(match.Row, match.ContentId));
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Left;
                results.Children.Add(button);
            }
            if (matches.Count > limit)
                results.Children.Add(SeriesButton("web.common.ui.loadMore.button", () => { limit += 20; RenderMatches(); }));
        }

        RenderRanges();
        searchBox.TextChanged += async (_, _) =>
        {
            searchRead?.Cancel();
            searchRead?.Dispose();
            searchRead = CancellationTokenSource.CreateLinkedTokenSource(token);
            var current = searchRead.Token;
            var term = searchBox.Text;
            limit = 20;
            matches = [];
            if (string.IsNullOrWhiteSpace(term)) { RenderRanges(); return; }
            try
            {
                var found = await Task.Run(() => SeriesEpisodeNavigation.Search(episodes, term,
                    air => DateTimeDisplay.EpisodeAirDate(labels, air)), current);
                if (!Current() || current.IsCancellationRequested) return;
                matches = found;
                RenderMatches();
            }
            catch (OperationCanceledException) { }
        };
        searchBox.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || matches.FirstOrDefault() is not { } first) return;
            args.Handled = true;
            Choose(first.Row, first.ContentId);
        };
        if (search) dialog.Opened += (_, _) => searchBox.Focus(FocusState.Programmatic);
        try { await dialog.ShowAsync(); }
        catch (InvalidOperationException) { }
        finally
        {
            var current = Current();
            _seriesPicker = null;
            searchRead?.Cancel();
            searchRead?.Dispose();
            if (current)
            {
                if (chosen != null && chosenId != null) OpenSeriesEpisode(chosen, chosenId);
                else if (page.HasValue) ChangeSeriesRange(page.Value - screen.Page);
                (search ? _seriesSearch : _seriesRange)?.Focus(FocusState.Programmatic);
            }
        }
    }
}
