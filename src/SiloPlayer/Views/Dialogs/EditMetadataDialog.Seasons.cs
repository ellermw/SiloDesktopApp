using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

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
            var result = await App.Services.GetRequiredService<CatalogApi>().GetSeasonsAsync(_item.ContentId, libraryId: null, ct: read.Token);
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
            var response = await catalog.GetEpisodesAsync(_item.ContentId, season.SeasonNumber, libraryId: null, ct: read.Token);
            if (!CurrentSeasonRead(read)) return;
            if (!_api.IsCurrentContext(context)) throw new OperationCanceledException();
            RenderSeasonRows(season, response.Episodes);
        }
        catch (OperationCanceledException) when (!CurrentSeasonRead(read)) { }
        catch (Exception)
        {
            if (CurrentSeasonRead(read)) ShowSeasonMessage("web.admin.metadata.loadFailed", "Could not load metadata", () => SelectSeasonAsync(season));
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
                Text = AppStrings.Get("web.admin.metadata.episodeCount",
                    new Dictionary<string, object?> { ["count"] = season.EpisodeCount.ToString("N0", AppStrings.FormatCulture) }, $"{season.EpisodeCount} episodes"),
                FontSize = 11, Foreground = Brush("SecondaryTextBrush"),
            };
            var card = new Button
            {
                Tag = season.ContentId, Padding = new Thickness(4), Width = 84, VerticalAlignment = VerticalAlignment.Top,
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                BorderBrush = Brush("AccentBrush"), BorderThickness = season == _selectedSeason ? new Thickness(1) : new Thickness(0),
                Content = new StackPanel { Width = 72, Spacing = 4, Children = { new Border { Child = poster, Background = Brush("MutedBrush"), CornerRadius = new CornerRadius(5) }, title, count } },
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
        AddRow(season.ContentId, season.Title, season.AirDate, null, "season", season.SeasonNumber);
        _seasonRows.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("web.admin.metadata.episodes", fallback: "Episodes"),
            FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("SecondaryTextBrush"),
        }.Keyed("web.admin.metadata.episodes"));
        foreach (var episode in episodes)
        {
            var prefix = AppStrings.Get("web.admin.metadata.episodeNumber",
                new Dictionary<string, object?> { ["number"] = episode.EpisodeNumber.ToString(AppStrings.FormatCulture) }, $"E{episode.EpisodeNumber}");
            AddRow(episode.ContentId, prefix + " · " + episode.Title, episode.AirDate, episode.StillUrl, "episode", season.SeasonNumber);
        }
        if (episodes.Count == 0) _seasonRows.Children.Add(new TextBlock { Text = AppStrings.Get("web.admin.metadata.noEpisodes", fallback: "No episodes") }.Keyed("web.admin.metadata.noEpisodes"));
    }

    private void AddRow(string id, string title, string? airDate, string? imageUrl, string type, int seasonNumber)
    {
        var row = new Grid { Tag = id, ColumnSpacing = 10, Padding = new Thickness(8), Background = Brush("SurfaceRaisedBrush"), CornerRadius = new CornerRadius(8) };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (type == "episode")
        {
            var still = new Image { Width = 64, Height = 36, Stretch = Stretch.UniformToFill };
            SetArtworkSource(still, imageUrl);
            row.Children.Add(new Border { Child = still, Background = Brush("MutedBrush"), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center });
        }
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Tag = "title", Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(airDate)) text.Children.Add(new TextBlock { Text = airDate, FontSize = 11, Foreground = Brush("SecondaryTextBrush") });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var editKey = type == "season" ? "web.admin.metadata.editSeason" : "web.admin.metadata.editEpisode";
        var edit = WorkspaceButton(editKey, type == "season" ? "Edit season" : "Edit episode", id);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(edit,
            AppStrings.Get(editKey, fallback: "Edit") + " · " + title);
        edit.Click += async (_, _) => await OpenSeasonEditorAsync(id, type, seasonNumber, edit);
        var actions = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(edit);
        if (type == "episode" && _resetCapability?.EpisodeStills == true && AuthorizationPolicy.IsActingAdmin(App.Services.GetRequiredService<AuthService>()))
        {
            var stillButton = WorkspaceButton("web.admin.metadata.changeStill", "Change still", id + "-still");
            stillButton.Click += async (_, _) => await OpenSeasonEditorAsync(id, type, seasonNumber, stillButton, "still");
            actions.Children.Add(stillButton);
        }
        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);
        _seasonRows!.Children.Add(row);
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
        var context = _api.CaptureContext();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        read.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var expectedTab = _workspaceTab;
            var detail = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, id, read.Token);
            if (!CurrentOwner || expectedTab != _workspaceTab
                || (expectedTab == "seasons" && _selectedSeason?.SeasonNumber != seasonNumber)) return;
            if (!_api.IsCurrentContext(context)) throw new OperationCanceledException();
            if (detail.ContentId != id || detail.Type != type || detail.SeriesId != _item.ContentId)
            {
                Toast().Error(AppStrings.Get("web.admin.metadata.loadFailed", fallback: "Could not load metadata"));
                return;
            }
            OpenSeasonEditor(detail, revision, slot);
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
        finally { if (trigger != null) trigger.IsEnabled = true; }
    }

    private void OpenSeasonEditor(MediaItemDetail detail, long? revision = null, string? slot = null)
    {
        if (!_seasonEditors.TryGetValue(detail.ContentId, out var editor))
        {
            editor = new EditMetadataDialog(detail, revision, embedded: true)
            {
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
        var item = editor._item;
        var row = _seasonRows?.Children.OfType<Grid>().FirstOrDefault(candidate => Equals(candidate.Tag, item.ContentId));
        var title = row?.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<TextBlock>())
            .FirstOrDefault(text => Equals(text.Tag, "title"));
        if (title != null)
        {
            var prefix = item.Type == "episode" && item.EpisodeNumber is int number
                ? AppStrings.Get("web.admin.metadata.episodeNumber",
                    new Dictionary<string, object?> { ["number"] = number.ToString(AppStrings.FormatCulture) }, $"E{number}") + " · "
                : "";
            title.Text = prefix + item.Title;
        }
    }

    private void CloseSeasonEditors()
    {
        CloseInlineSeasonPicker();
        foreach (var editor in _seasonEditors.Values) editor._stopEditor!();
        _seasonEditors.Clear();
    }

    private void ShowSeasonLoading()
    {
        _seasonRows!.Children.Clear();
        _seasonRows.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center });
    }

    private void ShowSeasonMessage(string key, string fallback, Func<Task>? retry = null)
    {
        _seasonRows!.Children.Clear();
        _seasonRows.Children.Add(new TextBlock { Text = AppStrings.Get(key, fallback: fallback), TextWrapping = TextWrapping.Wrap }.Keyed(key));
        if (retry == null) return;
        var button = WorkspaceButton("web.admin.metadata.retry", "Retry", "retry");
        button.Click += async (_, _) => await retry();
        _seasonRows.Children.Add(button);
    }
}
