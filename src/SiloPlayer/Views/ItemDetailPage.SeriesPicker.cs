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
            || XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox or RichEditBox
            || new[] { VirtualKey.Control, VirtualKey.Menu, VirtualKey.Shift, VirtualKey.LeftWindows, VirtualKey.RightWindows }
                .Any(key => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            || _seriesScreen is not { Cards.Count: > SeriesEpisodeNavigation.PageSize }) return;
        args.Handled = true;
        _ = ShowSeriesPickerAsync(true);
    }

    private async Task ShowSeriesPickerAsync(bool search)
    {
        if (_seriesPicker != null || _seriesScreen is not { } screen || XamlRoot is not { } root
            || _navigationCts is not { } owner || screen.Cards.Count <= SeriesEpisodeNavigation.PageSize) return;
        var token = owner.Token;
        var seasonId = screen.Selected?.ContentId;
        var rail = screen.Rail;
        var episodes = rail.Episodes;
        var labels = screen.Series?.EpisodeLabels ?? ViewModel.Item?.EpisodeLabels;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = AppStrings.Get("web.detail.episodes.heading"),
            CloseButtonText = AppStrings.Get("common.cancel"),
        };
        _seriesPicker = dialog;
        bool Current() => ReferenceEquals(_seriesPicker, dialog) && !token.IsCancellationRequested
            && ReferenceEquals(_seriesScreen, screen) && screen.Selected?.ContentId == seasonId;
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
        var target = SeriesRailPlayTarget(screen);
        var targetEpisode = rail.EpisodeById(target);
        var latest = episodes.Count > 0 ? episodes[^1] : null;
        const int rangesPerGroup = 16;
        var firstRange = screen.Page / rangesPerGroup * rangesPerGroup;
        var page = (int?)null;
        string? revealId = null;
        string? chosenId = null;
        IReadOnlyList<SeriesEpisodeMatch> matches = [];
        var limit = 20;
        CancellationTokenSource? searchRead = null;
        void Choose(string id)
        {
            chosenId = id;
            dialog.Hide();
        }
        Button LabeledButton(string label, Action action)
        {
            var button = SeriesButton("web.detail.episodes.heading", action);
            MediaItemCardActions.BindText(button, "Content", element => element.Content = label);
            return button;
        }

        if (target != null && targetEpisode != null)
        {
            shortcuts.Children.Add(LabeledButton($"{AppStrings.Get("web.home.rows.kinds.nextUp")} {SeriesEpisodeCode(targetEpisode, target)}",
                () =>
                {
                    if (ViewModel.Item is { Type: "episode" } episode && episode.ContentId != target)
                    {
                        Choose(target);
                        return;
                    }
                    revealId = target;
                    dialog.Hide();
                }));
        }
        if (latest != null)
            shortcuts.Children.Add(LabeledButton($"{AppStrings.Get("web.notifications.series.sortLatestEpisode")} {SeriesEpisodeCode(latest)}",
                () => Choose(latest.ContentId)));

        void RenderRanges()
        {
            results.Children.Clear();
            var width = root.Size.Width;
            var columns = EpisodeLabels.UsesAirDate(labels) ? width < 640 ? 1 : 2 : width < 380 ? 2 : width < 640 ? 3 : 4;
            var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
            for (var col = 0; col < columns; col++) grid.ColumnDefinitions.Add(new());
            var count = SeriesEpisodeNavigation.PageCount(rail.Cards.Count);
            var end = Math.Min(firstRange + rangesPerGroup, count);
            for (var index = firstRange; index < end; index++)
            {
                var cell = index - firstRange;
                if (cell % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var range = index;
                var text = SeriesRangeLabel(screen, index, rail.Cards) + (rail.IsRangeWatched(index) ? " ✓" : "");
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
                Grid.SetColumn(button, cell % columns);
                Grid.SetRow(button, cell / columns);
                grid.Children.Add(button);
            }
            if (firstRange > 0) results.Children.Add(SeriesButton("web.ui.pagination.previous", () =>
            {
                firstRange -= rangesPerGroup;
                RenderRanges();
            }));
            results.Children.Add(grid);
            if (end < count) results.Children.Add(SeriesButton("web.common.ui.loadMore.button", () =>
            {
                firstRange += rangesPerGroup;
                RenderRanges();
            }));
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
                var button = LabeledButton($"\u200E{SeriesEpisodeCode(match.Row, match.ContentId)}\u200E  {(EpisodeLabels.UsesAirDate(labels) ? EpisodeLabels.Name(match.Number, match.Title) : EpisodeLabels.OwnTitle(match.Number, match.Title))}",
                    () => Choose(match.ContentId));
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
                var rowsToSearch = screen.Rail.Episodes;
                var found = await Task.Run(() => SeriesEpisodeNavigation.Search(rowsToSearch, term,
                    air => DateTimeDisplay.EpisodeAirDate(labels, air), current), current);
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
            Choose(first.ContentId);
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
                if (chosenId != null && screen.Rail.EpisodeById(chosenId) is { } chosen)
                    OpenSeriesEpisode(chosen, chosenId);
                else if (revealId != null && screen.Rail.CardIndex(revealId) >= 0)
                {
                    screen.Browsed = false;
                    screen.Page = screen.Rail.PageFor(revealId);
                    _seriesRevealKey = revealId;
                    RenderSeriesNavigation();
                }
                else if (page is int range)
                {
                    var anchor = rail.Cards[range * SeriesEpisodeNavigation.PageSize].Key;
                    var destination = screen.Rail.CardIndex(anchor) >= 0 ? screen.Rail.PageFor(anchor) : range;
                    ChangeSeriesRange(destination - screen.Page);
                }
                (search ? _seriesSearch : _seriesRange)?.Focus(FocusState.Programmatic);
            }
        }
    }
}
