using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Controls;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog
{
    private Grid? _seasonsPane, _embeddedFrame;
    private StackPanel? _seasonRail, _seasonRows;
    private ScrollViewer? _seasonBrowse;
    private Border? _seasonEditorSlot;
    private TextBlock? _seasonEditorTitle;
    private readonly Dictionary<string, EditMetadataDialog> _seasonEditors = new(StringComparer.Ordinal);
    private IReadOnlyList<Season>? _workspaceSeasons;
    private Task<IReadOnlyList<Season>>? _seasonChoicesLoad;
    private EditMetadataDialog? _activeSeasonEditor;
    private Season? _selectedSeason;
    private CancellationTokenSource? _seasonRead;
    private bool _loadingSeasons;
    private Action? _refreshSeasonSummary;
    private readonly Dictionary<string, Action> _refreshEpisodeRows = new(StringComparer.Ordinal);

    private void BuildSeasonsPane()
    {
        _seasonsPane = new Grid { Visibility = Visibility.Collapsed, Background = Brush("AppBackgroundBrush") };
        Grid.SetRowSpan(_seasonsPane, 2);
        Grid.SetColumnSpan(_seasonsPane, 2);
        _root.Children.Add(_seasonsPane);
        _seasonRail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var rail = new ScrollViewer
        {
            Content = _seasonRail, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
        };
        _seasonRows = new StackPanel { Spacing = 8 };
        _seasonBrowse = new ScrollViewer
        {
            Content = new StackPanel { Spacing = 12, Children = { rail, _seasonRows } },
            Padding = new Thickness(16, 12, 16, 14), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _seasonsPane.Children.Add(_seasonBrowse);

        var editView = new Grid();
        editView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        editView.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var back = WorkspaceButton("common.back", "Back", "season-back");
        back.Click += (_, _) => LeaveSeasonEditor();
        _seasonEditorTitle = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var editHeader = new Grid { ColumnSpacing = 12, Padding = new Thickness(16, 8, 16, 4) };
        editHeader.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        editHeader.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        editHeader.Children.Add(back);
        Grid.SetColumn(_seasonEditorTitle, 1);
        editHeader.Children.Add(_seasonEditorTitle);
        editView.Children.Add(editHeader);
        _seasonEditorSlot = new Border();
        Grid.SetRow(_seasonEditorSlot, 1);
        editView.Children.Add(_seasonEditorSlot);
        editView.Visibility = Visibility.Collapsed;
        _seasonsPane.Children.Add(editView);
    }

    private async Task EnsureSeasonsAsync()
    {
        if (_workspaceSeasons != null || _loadingSeasons || !CurrentOwner) return;
        _loadingSeasons = true;
        ShowSeasonLoading();
        try
        {
            var seasons = await GetWorkspaceSeasonsAsync();
            if (!CurrentOwner) return;
            _workspaceSeasons = seasons;
            var initial = _initialSeasonItem;
            var selection = initial == null ? null : _workspaceSeasons.FirstOrDefault(season => season.SeasonNumber == initial.SeasonNumber);
            selection ??= _workspaceSeasons.FirstOrDefault(season => season.SeasonNumber > 0) ?? _workspaceSeasons.FirstOrDefault();
            if (selection == null)
                ShowSeasonMessage("web.admin.metadata.noSeasons", "This show has no seasons yet.");
            else
            {
                var selected = SelectSeasonAsync(selection);
                if (initial is { Type: "episode" } && initial.SeasonNumber == selection.SeasonNumber)
                    OpenSeasonEditor(initial, _initialSeasonWriteRevision);
                _initialSeasonItem = null;
                _initialSeasonWriteRevision = null;
                await selected;
            }
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex)
        {
            _workspaceSeasons = null;
            LocalLog.AppendException("state_trace.txt", ex, "metadata_workspace_seasons");
            if (CurrentOwner) ShowSeasonMessage("web.admin.metadata.loadFailed", "This title could not be loaded.", EnsureSeasonsAsync);
        }
        finally { _loadingSeasons = false; }
    }

    private Task<IReadOnlyList<Season>> GetWorkspaceSeasonsAsync()
    {
        if (_seasonChoicesLoad is not { IsFaulted: false, IsCanceled: false })
            _seasonChoicesLoad = ReadAsync();
        return _seasonChoicesLoad;

        async Task<IReadOnlyList<Season>> ReadAsync()
        {
            var context = _api.CaptureContext();
            using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            read.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await App.Services.GetRequiredService<CatalogApi>().GetSeasonsAsync(_item.ContentId, LibraryId, read.Token);
            if (!CurrentOwner || !_api.IsCurrentContext(context)) throw new OperationCanceledException();
            return result.Seasons;
        }
    }

    private async Task SelectSeasonAsync(Season season)
    {
        if (!CurrentOwner) return;
        _seasonRead?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        read.CancelAfter(TimeSpan.FromSeconds(30));
        _seasonRead = read;
        _selectedSeason = season;
        RenderSeasonRail();
        ShowSeasonLoading();
        try
        {
            var catalog = App.Services.GetRequiredService<CatalogApi>();
            var context = _api.CaptureContext();
            var seasonRead = ReadWorkspaceChildAsync(season.ContentId, "season", read.Token);
            var episodesRead = catalog.GetEpisodesAsync(_item.ContentId, season.SeasonNumber, LibraryId, read.Token);
            await Task.WhenAll(seasonRead, episodesRead);
            if (!CurrentSeasonRead(read)) return;
            if (!_api.IsCurrentContext(context)) throw new OperationCanceledException();
            _artworkChildren.TryAdd(season.ContentId, new());
            UpdateArtworkChild(await seasonRead);
            RenderSeasonRows(season, (await episodesRead).Episodes);
        }
        catch (OperationCanceledException) when (!CurrentSeasonRead(read)) { }
        catch (Exception)
        {
            if (CurrentSeasonRead(read)) ShowSeasonMessage("web.admin.metadata.loadFailed", "This title could not be loaded.", () => SelectSeasonAsync(season));
        }
        finally { if (ReferenceEquals(_seasonRead, read)) _seasonRead = null; }
    }

    private bool CurrentSeasonRead(CancellationTokenSource read) => CurrentOwner && ReferenceEquals(_seasonRead, read);

    private void RenderSeasonRail()
    {
        _seasonRail!.Children.Clear();
        foreach (var season in _workspaceSeasons!)
        {
            var poster = new Image { Width = 66, Height = 96, Stretch = Stretch.UniformToFill };
            SetArtworkSource(poster, season.PosterUrl);
            var title = new TextBlock { Text = season.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
            var count = new TextBlock
            {
                Text = CountText("web.admin.metadata.episodeCount", season.EpisodeCount, "Episodes: "),
                FontSize = 11, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap,
            };
            var card = new Button
            {
                Tag = season.ContentId, Padding = new Thickness(4), Width = 112, VerticalAlignment = VerticalAlignment.Top,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                BorderBrush = Brush("AccentMarkBrush"), BorderThickness = season == _selectedSeason ? new Thickness(1) : new Thickness(0),
                Content = new StackPanel { Width = 100, Spacing = 4, Children = { new Border { Child = poster, Background = Brush("MutedBrush"), CornerRadius = new CornerRadius(5) }, title, count } },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, season.Title);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(card, season == _selectedSeason ? AppStrings.Get("web.item.images.selected", fallback: "Selected") : "");
            card.Click += async (_, _) => await SelectSeasonAsync(season);
            _seasonRail.Children.Add(card);
        }
    }

    private void RenderSeasonRows(Season season, IReadOnlyList<Episode> episodes)
    {
        _seasonRows!.Children.Clear();
        _refreshEpisodeRows.Clear();
        var summary = SeasonCard(season.ContentId);
        var title = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var facts = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        var airDate = new TextBlock { FontSize = 12, Foreground = Brush("SecondaryTextBrush") };
        var episodeCount = new TextBlock { FontSize = 12, Foreground = Brush("SecondaryTextBrush"),
            Text = CountText("web.admin.metadata.episodeCount", episodes.Count, "Episodes: ") };
        var locks = new TextBlock { FontSize = 12, Foreground = Brush("WarningBrush") };
        var lockFact = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
            Children = { WebUiIcon.Create("lock-keyhole", 12, Brush("WarningBrush")), locks } };
        facts.Children.Add(airDate);
        facts.Children.Add(episodeCount);
        facts.Children.Add(lockFact);
        var overview = OverviewBlock();
        summary.Children.Add(new StackPanel { Spacing = 5, Children = { title, facts, overview } });
        var actions = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var edit = WorkspaceButton("web.admin.metadata.editSeason", "Edit season", season.ContentId);
        edit.Click += async (_, _) => await OpenSeasonEditorAsync(season.ContentId, "season", season.SeasonNumber, edit);
        actions.Children.Add(edit);
        if (AuthorizationPolicy.IsActingAdmin(App.Services.GetRequiredService<AuthService>()))
        {
            var artwork = WorkspaceButton("web.admin.metadata.changeArtwork", "Change artwork", season.ContentId + "-artwork");
            artwork.Click += async (_, _) => await OpenSeasonEditorAsync(season.ContentId, "season", season.SeasonNumber, artwork, "poster");
            actions.Children.Add(artwork);
        }
        summary.Children.Add(actions);
        LayoutSeasonCard(summary, actions, trailing: true);
        _refreshSeasonSummary = () =>
        {
            var detail = _artworkChildren[season.ContentId].Detail!;
            title.Text = detail.Title;
            airDate.Text = DateTime.TryParseExact(detail.AirDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date)
                ? DisplayDateFormatting.MonthNameDate(date, preference: null, AppStrings.FormatCulture, AppStrings.Current.LocalizedFormats)
                : detail.AirDate ?? "";
            airDate.Visibility = airDate.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            locks.Text = CountText("web.admin.metadata.lockedFields", detail.LockedFields.Count, "Locked fields: ");
            lockFact.Visibility = detail.LockedFields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            overview.Text = detail.Overview ?? "";
            overview.Visibility = overview.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        _refreshSeasonSummary();
        _seasonRows.Children.Add(summary);
        _seasonRows.Children.Add(new TextBlock
        {
            Text = AppStrings.Uppercase(AppStrings.Get("web.admin.metadata.episodes", fallback: "Episodes")),
            FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("SecondaryTextBrush"),
        }.Keyed("web.admin.metadata.episodes"));
        // The episode list has still URLs but only item detail has locked_fields.
        foreach (var episode in episodes)
        {
            var id = episode.ContentId;
            _artworkChildren.TryAdd(id, new());
            _seasonRows.Children.Add(BuildEpisodeRow(episode, season.SeasonNumber));
            _ = LoadArtworkChildAsync(id, "episode");
        }
    }

    private Grid SeasonCard(string id)
    {
        var card = new Grid { Tag = id, Padding = new Thickness(12), ColumnSpacing = 12, RowSpacing = 12, CornerRadius = new CornerRadius(10),
            Background = Brush("SurfaceRaisedBrush"), BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush") };
        card.ColumnDefinitions.Add(new());
        card.ColumnDefinitions.Add(new());
        card.RowDefinitions.Add(new() { Height = GridLength.Auto });
        card.RowDefinitions.Add(new() { Height = GridLength.Auto });
        return card;
    }

    private static void LayoutSeasonCard(Grid card, FrameworkElement second, bool trailing)
    {
        void Arrange()
        {
            var narrow = card.ActualWidth < 640;
            card.ColumnDefinitions[0].Width = narrow || trailing ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            card.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : trailing ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            card.ColumnSpacing = narrow ? 0 : 12;
            card.RowSpacing = narrow ? 12 : 0;
            Grid.SetColumn(second, narrow ? 0 : 1);
            Grid.SetRow(second, narrow ? 1 : 0);
        }
        card.SizeChanged += (_, _) => Arrange();
        Arrange();
    }

    private TextBlock OverviewBlock() => new()
    {
        FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 3,
        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("SecondaryTextBrush"),
    };

    private static string CountText(string key, int count, string prefix)
    {
        var localized = count.ToString("N0", AppStrings.FormatCulture);
        return AppStrings.Get(key, new Dictionary<string, object?> { ["count"] = localized }, prefix + localized);
    }

    private Grid BuildEpisodeRow(Episode episode, int seasonNumber)
    {
        var id = episode.ContentId;
        var card = SeasonCard(id);
        var still = new Image { Stretch = Stretch.UniformToFill };
        var backdrop = new Grid { Children = { still }, CornerRadius = new CornerRadius(4), Background = Brush("MutedBrush"),
            VerticalAlignment = VerticalAlignment.Top };
        card.Children.Add(backdrop);
        var stillField = ItemArtworkUpload.SlotLock("still");
        var toggle = NestedArtworkLock("lock-" + id + "-still", "", locked => SetChildArtworkLockAsync(id, "episode", stillField, locked), still: true);
        var stillLock = new Border
        {
            Child = toggle, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6), Background = new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = .75 }, CornerRadius = new CornerRadius(4),
        };
        backdrop.Children.Add(stillLock);
        var retry = WorkspaceButton("web.admin.metadata.retry", "Try again", "retry-" + id + "-still");
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        retry.VerticalAlignment = VerticalAlignment.Top;
        retry.Margin = new Thickness(6);
        retry.Click += async (_, _) => await LoadArtworkChildAsync(id, "episode");
        backdrop.Children.Add(retry);
        var title = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var overview = OverviewBlock();
        var actions = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 5 };
        var edit = WorkspaceButton("web.admin.metadata.editEpisode", "Edit episode", id);
        edit.Click += async (_, _) => await OpenSeasonEditorAsync(id, "episode", seasonNumber, edit);
        actions.Children.Add(edit);
        if (_resetCapability?.EpisodeStills == true && AuthorizationPolicy.IsActingAdmin(App.Services.GetRequiredService<AuthService>()))
        {
            var stillButton = WorkspaceButton("web.admin.metadata.changeStill", "Change still", id + "-still");
            stillButton.Click += async (_, _) => await OpenSeasonEditorAsync(id, "episode", seasonNumber, stillButton, "still");
            actions.Children.Add(stillButton);
        }
        var details = new StackPanel { Spacing = 6, Children = { title, overview, actions } };
        card.Children.Add(details);
        LayoutSeasonCard(card, details, trailing: false);
        card.SizeChanged += (_, _) =>
        {
            backdrop.Width = card.ActualWidth >= 640 ? 192 : Math.Max(1, card.ActualWidth - card.Padding.Left - card.Padding.Right - 2);
            backdrop.Height = Math.Floor(backdrop.Width * 9 / 16);
        };
        void RefreshEpisode()
        {
            var child = _artworkChildren.GetValueOrDefault(id);
            var detail = child?.Detail;
            stillLock.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
            retry.Visibility = child?.Failed == true ? Visibility.Visible : Visibility.Collapsed;
            retry.IsEnabled = child?.Loading != true;
            if (detail != null) RefreshNestedArtworkLock(toggle, child!, id, stillField, still: true);
            var number = episode.EpisodeNumber.ToString("N0", AppStrings.FormatCulture);
            var args = new Dictionary<string, object?> { ["number"] = number };
            var name = EpisodeLabels.OwnTitle(episode.EpisodeNumber, detail?.Title ?? episode.Title);
            if (name is null) name = AppStrings.Get("web.admin.metadata.episodeFallback", args, "Episode " + number);
            title.Text = AppStrings.Get("web.admin.metadata.episodeNumber", args, "E" + number) + " · " + name;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(edit, edit.Content + " · " + title.Text);
            var copy = detail?.Overview ?? episode.Overview;
            overview.Text = string.IsNullOrWhiteSpace(copy) ? AppStrings.Get("web.admin.metadata.noOverview", fallback: "No overview.") : copy;
            var source = detail?.PosterIsEpisodeStill == true ? detail.PosterUrl : detail?.BackdropIsEpisodeStill == true ? detail.BackdropUrl : episode.StillUrl;
            SetArtworkSource(still, source);
        }
        _refreshEpisodeRows[id] = RefreshEpisode;
        RefreshEpisode();
        return card;
    }

    private async Task OpenSeasonEditorAsync(string id, string type, int seasonNumber, Button? trigger, string? slot = null)
    {
        if (!CurrentOwner) return;
        var revision = _api.PendingWrites.Revision;
        if (_seasonEditors.TryGetValue(id, out var existing))
        {
            ActivateSeasonEditor(existing, slot);
            return;
        }
        if (trigger != null) trigger.IsEnabled = false;
        if (type == "episode") _artworkChildren.TryAdd(id, new());
        var context = _api.CaptureContext();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        read.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var expectedTab = _workspaceTab;
            var detail = await ReadWorkspaceChildAsync(id, type, read.Token);
            if (!CurrentOwner || expectedTab != _workspaceTab
                || (expectedTab == "seasons" && _selectedSeason?.SeasonNumber != seasonNumber)) return;
            if (!_api.IsCurrentContext(context)) throw new OperationCanceledException();
            OpenSeasonEditor(detail, revision, slot);
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex)
        {
            if (!CurrentOwner || !_api.IsCurrentContext(context)) return;
            if (type == "episode")
            {
                _artworkChildren[id].Failed = true;
                RefreshSeasonBrowse();
            }
            Toast().Error(ex);
        }
        finally { if (trigger != null) trigger.IsEnabled = true; }
    }

    private void OpenSeasonEditor(MediaItemDetail detail, long? revision = null, string? slot = null)
    {
        if (detail.Type == "episode") _artworkChildren.TryAdd(detail.ContentId, new());
        UpdateArtworkChild(detail);
        if (!_seasonEditors.TryGetValue(detail.ContentId, out var editor))
        {
            editor = new EditMetadataDialog(detail, revision, embedded: true)
            {
                LibraryId = LibraryId,
                _workspaceHost = this,
                _openingCapability = _resetCapability,
            };
            editor.EnableWorkspace();
            _seasonEditors.Add(detail.ContentId, editor);
            _ = editor._startEditor!();
        }
        ActivateSeasonEditor(editor, slot);
    }

    private void ActivateSeasonEditor(EditMetadataDialog editor, string? slot)
    {
        _activeSeasonEditor = editor;
        if (_workspaceTab != "seasons") ShowWorkspaceTab("seasons");
        _seasonBrowse!.Visibility = Visibility.Collapsed;
        ((Grid)_seasonEditorSlot!.Parent).Visibility = Visibility.Visible;
        _seasonEditorTitle!.Text = editor._item.Title;
        _seasonEditorSlot.Child = editor._embeddedFrame;
        if (slot != null)
        {
            editor._selectArtworkSlot?.Invoke(slot);
            editor.ShowWorkspaceTab("artwork");
        }
        editor.Reflow();
        UpdateWorkspaceFooter();
        Reflow();
    }

    private void LeaveSeasonEditor()
    {
        if (_activeSeasonEditor is not { } editor) return;
        _seasonEditorSlot!.Child = null;
        ((Grid)_seasonEditorSlot.Parent).Visibility = Visibility.Collapsed;
        _seasonBrowse!.Visibility = Visibility.Visible;
        _activeSeasonEditor = null;
        if (!editor.HasDraft && !editor.WritePending)
        {
            editor._stopEditor!();
            _seasonEditors.Remove(editor._item.ContentId);
        }
        UpdateWorkspaceFooter();
        Reflow();
    }

    private void RefreshSeasonEditorTitle(EditMetadataDialog editor)
    {
        if (editor == _activeSeasonEditor) _seasonEditorTitle!.Text = editor._item.Title;
    }

    private void RefreshSeasonBrowse()
    {
        _refreshSeasonSummary?.Invoke();
        foreach (var refresh in _refreshEpisodeRows.Values) refresh();
    }

    private void CloseSeasonEditors()
    {
        CloseInlineSeasonPicker();
        foreach (var editor in _seasonEditors.Values) editor._stopEditor!();
        _seasonEditors.Clear();
    }

    private void ShowSeasonLoading()
    {
        _refreshSeasonSummary = null;
        _refreshEpisodeRows.Clear();
        _seasonRows!.Children.Clear();
        _seasonRows.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center });
    }

    private void ShowSeasonMessage(string key, string fallback, Func<Task>? retry = null)
    {
        _seasonRows!.Children.Clear();
        _seasonRows.Children.Add(new TextBlock { Text = AppStrings.Get(key, fallback: fallback), TextWrapping = TextWrapping.Wrap }.Keyed(key));
        if (retry == null) return;
        var button = WorkspaceButton("web.admin.metadata.retry", "Try again", "retry");
        button.Click += async (_, _) => await retry();
        _seasonRows.Children.Add(button);
    }
}
