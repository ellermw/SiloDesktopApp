using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class CollectionEditorPage
{
    private Grid? _savedWhoDecides;
    private Grid? _savedSyncStrip;
    private string? _savedSourceEditorId;
    private bool _savedSourceChanging;
    private RadioButton? _savedMdbListRank;
    private RadioButton? _savedMdbListCustom;
    private bool _updatingSavedMdbListOrder;

    private void BuildSavedSyncedContents(bool resetSource = true)
    {
        if (!ViewModel.IsImportedCollection || ViewModel.LoadedCollection is not { } collection) return;
        Detach(ImportedDefaultSortCombo); Detach(_syncedDirection); Detach(_titleLimit); Detach(_savedSchedule); Detach(SourceUrlTextBox); Detach(_syncedMatchButton);
        RemoveFrom(_syncedBody, _syncedMatchButton); RemoveFrom(_syncedBody, _titleLimit);
        var body = new StackPanel { Spacing = 20 };
        ImportedSourceSection.Child = body;
        body.Children.Add(new StackPanel { Spacing = 4, Children = {
            new TextBlock { Text = CollectionText.Get("web.collections.copy.syncedHeading", "The list it follows"), FontSize = 17, LineHeight = 25.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.SemiBold },
            SavedSyncedCopy(CollectionText.Get("web.collections.copy.syncedCaption", "Titles come from this list and update on its schedule."), 13.5)
        } });
        if (collection.LastSyncStatus == "failed") body.Children.Add(new Border { Padding = new(14), CornerRadius = new(12), BorderBrush = CurrentBrush("ErrorBrush"), BorderThickness = new(1), Child = SavedSyncedCopy(collection.LastSyncMessage ?? "The last sync failed. Your titles are still here.", 13) });
        _savedSyncStrip = new Grid();
        foreach (var _ in new[] { 0, 1, 2 }) _savedSyncStrip.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _savedSyncStrip.RowDefinitions.Add(new() { Height = GridLength.Auto }); _savedSyncStrip.RowDefinitions.Add(new() { Height = GridLength.Auto }); _savedSyncStrip.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var last = ViewModel.IsSyncing ? CollectionText.Get("web.collections.list.syncingNow", "Syncing now") : string.IsNullOrWhiteSpace(collection.LastSyncAt) ? CollectionText.Get("web.collections.copy.notSyncedYet", "Not synced yet") : RelativeSyncTime(collection.LastSyncAt);
        var lastLine = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        if (!string.IsNullOrWhiteSpace(collection.LastSyncAt)) lastLine.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Center, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(collection.LastSyncStatus switch { "success" => Windows.UI.Color.FromArgb(255, 52, 211, 153), "warning" => Windows.UI.Color.FromArgb(255, 251, 191, 36), "failed" => Windows.UI.Color.FromArgb(255, 248, 113, 113), _ => Windows.UI.Color.FromArgb(255, 156, 163, 175) }) });
        lastLine.Children.Add(new TextBlock { Text = last, FontSize = 14, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrWhiteSpace(collection.LastSyncAt)) lastLine.Children.Add(SavedSyncedCopy(CollectionText.Titles(collection.ItemCount), 12.5));
        var lastColumn = new StackPanel { Spacing = 4, Children = { SavedSyncedCopy(CollectionText.Get("web.collections.copy.lastSync", "Last sync"), 12.5), lastLine } };
        var nextColumn = new StackPanel { Spacing = 4, Children = { SavedSyncedCopy(CollectionText.Get("web.collections.copy.nextSync", "Next sync"), 12.5), new TextBlock { Text = SyncDate(collection.NextSyncAt), FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap } } };
        var skippedLine = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        skippedLine.Children.Add(new TextBlock { Text = ViewModel.SyncSkippedTitles is { } count
            ? CollectionText.Get("web.collections.copy.titlesSkipped", $"{count:N0} title{(count == 1 ? "" : "s")} skipped", ("count", count), ("count_text", CollectionText.Number(count)))
            : CollectionText.Get("web.collections.copy.notCountedYet", "Not counted yet"), FontSize = 14, FontWeight = FontWeights.SemiBold });
        var libraryNames = ViewModel.AvailableLibraries.Where(l => ViewModel.SelectedLibraryIds.Count == 0 || ViewModel.SelectedLibraryIds.Contains(l.Id)).Select(l => l.Name).ToArray();
        var where = libraryNames.Length == 0 ? CollectionText.Get("web.collections.copy.yourLibraries", "your libraries") : CollectionsPage.JoinNames(libraryNames);
        var explanation = new Border { Visibility = Visibility.Collapsed, Background = CurrentBrush("SurfaceBrush"), CornerRadius = new(12), Padding = new(12, 10, 12, 10), Child = SavedSyncedCopy(ViewModel.SyncSkippedTitles is { } skippedCount
            ? CollectionText.Get("web.collections.copy.skippedCounted", $"{skippedCount:N0} title{(skippedCount == 1 ? "" : "s")} on the list {(skippedCount == 1 ? "isn't" : "aren't")} in {where}, so they're skipped. Add them to one of those libraries and they join at the next sync.",
                ("count", skippedCount), ("count_text", CollectionText.Number(skippedCount)), ("where", where))
            : CollectionText.Get("web.collections.copy.skippedUncountedSync", $"Titles on the list that aren't in {where} are skipped." + " Sync now to count them.", ("where", where)), 13) };
        var why = new Button { Content = WebUiIcon.Create("info", 16), MinHeight = 0, MinWidth = 0, Height = 24, Width = 24, Padding = new(0), Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
        why.Click += (_, _) => explanation.Visibility = explanation.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(why, CollectionText.Get("web.collections.copy.whySkipped", "Why titles are skipped")); skippedLine.Children.Add(why);
        var skipped = new StackPanel { Spacing = 4, Children = { SavedSyncedCopy(CollectionText.Get("web.collections.copy.notInYourLibraries", "Not in your libraries"), 12.5), skippedLine } };
        foreach (var cell in new[] { lastColumn, nextColumn, skipped }) _savedSyncStrip.Children.Add(new Border { Child = cell, Padding = new(16, 12, 16, 12), BorderBrush = CurrentBrush("BorderBrush") });
        body.Children.Add(new Border { Child = _savedSyncStrip, CornerRadius = new(14), BorderBrush = CurrentBrush("BorderBrush"), BorderThickness = new(1) });
        body.Children.Add(explanation);
        if (resetSource || _savedSourceEditorId != collection.Id) { _savedSourceChanging = false; _savedSourceEditorId = collection.Id; }
        body.Children.Add(BuildSavedSourceLine());
        if (ViewModel.SourceKind == "mdblist")
        {
            body.Children.Add(BuildMdbListOrderField(
                "synced-saved-mdblist-order-" + GetHashCode(),
                ViewModel.MdbListOrder,
                order => { if (_updatingSavedMdbListOrder) return; ViewModel.MdbListOrder = order; },
                out _savedMdbListRank,
                out _savedMdbListCustom,
                "CollectionMdbListOrder"));
            SyncSavedMdbListOrderUi();
        }
        else
        {
            _savedMdbListRank = null;
            _savedMdbListCustom = null;
        }
        if (ViewModel.SourceKind != "tmdb_discover")
        {
            _savedWhoDecides = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
            _savedWhoDecides.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); _savedWhoDecides.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            _savedWhoDecides.RowDefinitions.Add(new() { Height = GridLength.Auto }); _savedWhoDecides.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _savedWhoDecides.Children.Add(SavedDecisionCard(CollectionText.Get("web.collections.copy.listDecides", "The list decides"), "lock", [CollectionText.Get("web.collections.copy.listDecidesTitles", "Which titles are in it"), CollectionText.Get("web.collections.copy.listDecidesOrder", "Their order, while the sort is “List order”")]));
            _savedWhoDecides.Children.Add(SavedDecisionCard(CollectionText.Get("web.collections.copy.youDecide", "You decide"), "pencil", [CollectionText.Get("web.collections.copy.youDecideLook", "Name, description and artwork"),
                ViewModel.Capabilities?.SyncScheduleEditable == true ? CollectionText.Get("web.collections.copy.youDecideOrderAndSchedule", "Order, max titles and the schedule") : CollectionText.Get("web.collections.copy.youDecideOrder", "Order and max titles"),
                CollectionText.Get("web.collections.copy.youDecideWhere", "Where it shows")]));
            body.Children.Add(_savedWhoDecides);
        }
        else _savedWhoDecides = null;
        _syncedSource = ViewModel.SourceKind;
        var media = collection.SourceConfig?.GetValueOrDefault("media_type")?.ToString();
        _syncedPick = new() { MediaKind = media == "all" ? "mixed" : media ?? "mixed" };
        if (_syncedMatchButton.Flyout is Flyout { Content: ScrollViewer previousChoices }) previousChoices.Content = null;
        _syncedMatchButton.Flyout = new Flyout { Content = new ScrollViewer { Content = _syncedLibraryChoices, MaxHeight = 320, MinWidth = 200, HorizontalScrollMode = ScrollMode.Disabled } };
        _syncedMatchButton.IsEnabled = !ViewModel.IsSaving && !ViewModel.IsReadOnly; RefreshSyncedLibraries();
        body.Children.Add(SyncedDivider(_syncedMatchButton));
        _titleLimit.Text = ViewModel.MaxItemsText ?? ""; _titleLimit.IsEnabled = !ViewModel.IsSaving && !ViewModel.IsReadOnly;
        // The same input is reused after Create becomes a saved list.
        if (!_newSynced) { _titleLimit.LostFocus -= SavedLimit_LostFocus; _titleLimit.LostFocus += SavedLimit_LostFocus; _titleLimit.KeyDown -= SavedLimit_KeyDown; _titleLimit.KeyDown += SavedLimit_KeyDown; }
        body.Children.Add(BuildSyncedOrder());
        if (ImportedDefaultSortCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, "")) is { } listOrder) listOrder.Content = CollectionText.Get("web.collections.fields.listOrder", "List order");
        _savedSchedule.MinHeight = 0; _savedSchedule.Height = 36; _savedSchedule.FontSize = 14;
        AutomationProperties.SetName(_savedSchedule, CollectionText.Get("web.collections.copy.fieldSchedule", "Sync schedule"));
        var schedule = new StackPanel { Spacing = 12, Children = { Field("web.collections.syncedList.syncHeading", "Sync", _savedSchedule) } };
        if (ViewModel.Capabilities?.SyncScheduleEditable != true) schedule.Children.Add(SavedSyncedCopy(CollectionText.Get("web.collections.copy.personalScheduleLocked", "This server doesn't let profiles change a list's schedule."), 13));
        body.Children.Add(SyncedDivider(schedule));
        UpdateSyncedResponsive();
    }

    private void SavedLimit_LostFocus(object sender, RoutedEventArgs args) => CommitSyncedLimit();
    private void SavedLimit_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args) { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; CommitSyncedLimit(); } }

    private FrameworkElement BuildSavedSourceLine()
    {
        if (ViewModel.SourceKind == "tmdb_discover") return BuildLockedSourceSummary();
        if (!ViewModel.HasEditableSourceUrl)
        {
            var source = new WrapPanel { HorizontalSpacing = 24, VerticalSpacing = 4 };
            source.Children.Add(SavedSyncedCopy(CollectionText.Get("web.collections.syncedList.follows", "Follows"), 13.5));
            source.Children.Add(new TextBlock { Text = ViewModel.SourceKind == "tmdb"
                    ? CollectionText.Get("web.collections.syncedList.fixedChart", "TMDB chart: " + SavedChartSummary(), ("source", CollectionText.Get("web.collections.types.sourceTmdbChart", "TMDB chart")), ("chart", SavedChartSummary()))
                    : ViewModel.SourceProviderLabel + ": " + ViewModel.SourcePresetSummary, FontSize = 13.5, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
            source.Children.Add(SavedSyncedCopy(CollectionText.Get("web.collections.copy.chartSetWhenMade", "Set when it was made"), 12.5)); return source;
        }
        if (_savedSourceChanging)
        {
            SourceUrlTextBox.MaxWidth = double.PositiveInfinity; SourceUrlTextBox.HorizontalAlignment = HorizontalAlignment.Stretch; SourceUrlTextBox.MinHeight = 0; SourceUrlTextBox.Height = 36; SourceUrlTextBox.IsEnabled = true;
            return new StackPanel { Spacing = 8, Children = { ViewModel.SourceKind == "mdblist" ? Field("web.collections.copy.mdblistLink", "MDBList link", SourceUrlTextBox) : Field("web.collections.copy.tmdbListLink", "Public TMDB list link", SourceUrlTextBox), SavedSyncedCopy("The new link is used at the next sync.", 12) } };
        }
        var labels = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = ViewModel.SourceProviderLabel, FontSize = 14, FontWeight = FontWeights.SemiBold },
            new TextBlock { Text = ViewModel.SourceKind == "mdblist" ? MDBListOrder.ShownLink(ViewModel.SourceUrl) : (ViewModel.SourceUrl ?? "").Replace("https://", "").Replace("http://", "").TrimEnd('/'), FontSize = 13, Foreground = CurrentBrush("SecondaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis } } };
        var row = new Grid { ColumnSpacing = 12 }; row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.Children.Add(labels);
        var change = new Button { Content = CollectionText.Get("web.collections.copy.changeLink", "Change link"), Height = 32, MinHeight = 0, Padding = new(12, 0, 12, 0), Style = (Style)Application.Current.Resources["OutlineButtonStyle"] };
        change.Click += (_, _) => { _savedSourceChanging = true; BuildSavedSyncedContents(false); SourceUrlTextBox.Focus(FocusState.Programmatic); };
        Grid.SetColumn(change, 1); row.Children.Add(change);
        return new Border { Child = row, Background = CurrentBrush("SurfaceBrush"), CornerRadius = new(12), Padding = new(16, 12, 16, 12) };
    }

    private void SyncSavedMdbListOrderUi()
    {
        if (_savedMdbListRank == null || _savedMdbListCustom == null) return;
        _updatingSavedMdbListOrder = true;
        try
        {
            _savedMdbListRank.IsChecked = ViewModel.MdbListOrder == MDBListFeedOrder.Rank;
            _savedMdbListCustom.IsChecked = ViewModel.MdbListOrder == MDBListFeedOrder.Custom;
            var enabled = !ViewModel.IsReadOnly && !ViewModel.IsSaving;
            _savedMdbListRank.IsEnabled = enabled;
            _savedMdbListCustom.IsEnabled = enabled;
        }
        finally { _updatingSavedMdbListOrder = false; }
    }

    private TextBlock SavedSyncedCopy(string text, double size) => new() { Text = text, FontSize = size, LineHeight = size * 1.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = CurrentBrush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap };
    private FrameworkElement BuildLockedSourceSummary()
    {
        var config = ViewModel.LoadedCollection?.SourceConfig;
        string Value(string key) => config?.GetValueOrDefault(key)?.ToString() ?? "";
        var mediaKey = Value("media_type") is "tv" or "movie" ? Value("media_type") : "other";
        var media = Value("media_type") == "tv" ? "TV shows" : Value("media_type") == "movie" ? "Movies" : "Titles";
        var finds = CollectionText.Get("web.collections.editor.discoverFinds", media, ("media", mediaKey));
        if (config?.GetValueOrDefault("discover") is { } raw)
        {
            var element = System.Text.Json.JsonSerializer.SerializeToElement(raw);
            var sort = element.ValueKind == System.Text.Json.JsonValueKind.Object && element.TryGetProperty("sort_by", out var order) ? order.GetString() : null;
            var description = sort switch { "popularity.desc" => "most popular first", "vote_average.desc" => "highest rated first", "vote_count.desc" => "most voted first", "revenue.desc" => "highest grossing first", "primary_release_date.desc" or "release_date.desc" or "first_air_date.desc" => "newest first", _ => null };
            var orderKey = sort switch { "popularity.desc" => "popular", "vote_average.desc" => "rated", "vote_count.desc" => "voted", "revenue.desc" => "grossing", _ => "other" };
            if (description != null) finds = CollectionText.Get("web.collections.editor.discoverFindsOrdered", media + ", " + description, ("media", mediaKey), ("order", orderKey));
        }
        var details = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
        details.ColumnDefinitions.Add(new() { Width = new(72) }); details.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (var n = 0; n < 2; n++)
        {
            details.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = SavedSyncedCopy(n == 0 ? CollectionText.Get("web.collections.editor.lockedSource", "Source") : CollectionText.Get("web.collections.editor.lockedFinds", "Finds"), 13.5); Grid.SetRow(label, n); details.Children.Add(label);
            var value = new TextBlock { Text = n == 0 ? CollectionText.Get("web.collections.types.sourceTmdbDiscover", "TMDB Discover") : finds, FontSize = 13.5, TextWrapping = TextWrapping.Wrap }; Grid.SetRow(value, n); Grid.SetColumn(value, 1); details.Children.Add(value);
        }
        return new Border { CornerRadius = new(12), Padding = new(16, 14, 16, 14), Background = CurrentBrush("SurfaceBrush"), Child = new StackPanel { Spacing = 12, Children = {
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { WebUiIcon.Create("lock", 16), new TextBlock { Text = CollectionText.Get("web.collections.copy.discoverLocked", "Made by a starter pack. Its rules can't be changed here."), FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap } } },
            details, SavedSyncedCopy(CollectionText.Get("web.collections.copy.discoverStillEditable", "You can still change its name, artwork, max titles, schedule and where it shows."), 13)
        } } };
    }
    private string SavedSourceLabel() => ViewModel.SourceKind switch
    {
        "tmdb" => CollectionText.Get("web.collections.types.sourceTmdbChart", "TMDB chart"),
        "tmdb_list" => CollectionText.Get("web.collections.types.sourceTmdbList", "TMDB list"),
        "tmdb_discover" => CollectionText.Get("web.collections.types.sourceTmdbDiscover", "TMDB Discover"),
        "mdblist" => CollectionText.Get("web.collections.types.sourceMdblist", "MDBList"),
        _ => ViewModel.SourceProviderLabel,
    };
    private string SavedChartSummary()
    {
        var config = ViewModel.LoadedCollection?.SourceConfig;
        var preset = config?.GetValueOrDefault("preset")?.ToString();
        if (string.IsNullOrWhiteSpace(preset)) preset = "trending";
        var title = preset switch { "top_rated" => "Top rated", "now_playing" => "Now playing", "airing_today" => "Airing today", "on_the_air" => "On the air", _ => char.ToUpperInvariant(preset[0]) + preset[1..] };
        var mediaValue = config?.GetValueOrDefault("media_type")?.ToString();
        var media = mediaValue switch { "movie" => "movies", "tv" => "TV shows", _ => "movies and TV shows" };
        var weekly = config?.GetValueOrDefault("time_window")?.ToString() == "week";
        var window = preset == "trending" ? weekly ? ", this week" : ", today" : "";
        // A preset this build doesn't know keeps its own (English) name; known charts use the catalog's chart names.
        var chart = ChartKeys.TryGetValue(preset, out var chartKey) ? CollectionText.Get("web.collections.tmdbSources.chart" + chartKey, title) : title;
        var mediaKey = mediaValue is "movie" or "tv" ? mediaValue : "other";
        return preset == "trending"
            ? CollectionText.Get("web.collections.tmdbSources.chartSummaryWindow", title + " " + media + window, ("chart", chart), ("media", mediaKey), ("window", weekly ? "week" : "day"))
            : CollectionText.Get("web.collections.tmdbSources.chartSummary", title + " " + media + window, ("chart", chart), ("media", mediaKey));
    }
    private Border SavedDecisionCard(string title, string icon, string[] lines)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { WebUiIcon.Create(icon, 14, CurrentBrush("SecondaryTextBrush")), new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold } } };
        var body = new StackPanel { Spacing = 2 }; body.Children.Add(heading); heading.Margin = new(0, 0, 0, 4);
        foreach (var line in lines) body.Children.Add(SavedSyncedCopy(line, 12.5));
        var color = (CurrentBrush("SecondaryBackgroundBrush") as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent;
        return new Border { Child = body, Padding = new(14, 12, 14, 12), CornerRadius = new(12), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(color) { Opacity = .55 } };
    }
    private static string SyncDate(string? date) => DateTimeOffset.TryParse(date, out var value) ? $"{SiloPlayer.Helpers.DateTimeDisplay.FormatDate(value, medium: true)}, {SiloPlayer.Helpers.DateTimeDisplay.FormatTime(value)}" : CollectionText.Get("web.collections.copy.notScheduled", "Not scheduled");
    private static string RelativeSyncTime(string date)
    {
        if (!DateTimeOffset.TryParse(date, out var time)) return CollectionText.Get("web.collections.copy.notSyncedYet", "Not synced yet");
        var elapsed = DateTimeOffset.UtcNow - time;
        if (elapsed.TotalMinutes < 1) return CollectionText.Get("web.collections.copy.agoJustNow", "Just now");
        var value = Math.Round(elapsed.TotalMinutes);
        string Ago(string key, string unit) => CollectionText.Get("web.collections.copy." + key, $"{value} {unit}{(value == 1 ? "" : "s")} ago", ("count", (long)value), ("count_text", CollectionText.Number((long)value)));
        foreach (var (size, unit, key) in new[] { (60, "minute", "agoMinutes"), (24, "hour", "agoHours"), (30, "day", "agoDays"), (12, "month", "agoMonths") })
        {
            if (value < size) return Ago(key, unit);
            value = Math.Round(value / size);
        }
        return Ago("agoYears", "year");
    }
}
