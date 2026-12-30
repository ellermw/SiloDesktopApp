using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Controls;
using SiloPlayer.Helpers;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Messaging;
using CommunityToolkit.Mvvm.Messaging;
using System.Text.Json;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog : ContentDialog
{
    private MediaItemDetail _item;
    private readonly MetadataEditState _state;
    private readonly Grid _root = new();
    private readonly Dictionary<string, FrameworkElement> _fieldGroups = [];
    private readonly List<(Grid Grid, string[][] Rows)> _fieldLayouts = [];
    private readonly Button _reset;
    private readonly StackPanel _resetFooter = new() { Spacing = 4, MaxWidth = 448 };
    private readonly TextBlock _reorderedResetNote = new()
    {
        FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed,
    };
    private bool _seriesResetRefused;
    private readonly StackPanel _navigation = new();
    private readonly StackPanel _body = new() { Spacing = 24 };
    private readonly ScrollViewer _scroll;
    private readonly ScrollViewer _navigationScroll;
    private readonly Dictionary<string, StackPanel> _sections = [];
    private readonly Dictionary<string, TextBox> _textInputs = [];
    private readonly Dictionary<string, NumberBox> _numberInputs = [];
    private readonly Dictionary<string, ComboBox> _choiceInputs = [];
    private readonly Dictionary<string, MetadataTagsInput> _tagInputs = [];
    private readonly List<(string Field, ToggleButton Button)> _lockButtons = [];
    // Each field's visible label, which names its input and its lock toggle for assistive technology (official #5118, #5295).
    private readonly Dictionary<string, TextBlock> _labelBlocks = [];
    private readonly Grid _header = new() { ColumnSpacing = 10 };
    private readonly TextBlock _lockedCount = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly MediaMaintenanceApi _api;
    private ApiRequestContext _owner;
    private readonly ApiIdentityContext _identityOwner;
    private readonly long _openingAccess;
    private readonly SiloApiClient _client;
    private MetadataResetCapability? _resetCapability;
    private readonly TextBlock _resetExplanation = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CancellationTokenSource _lifetime = new();
    private bool _pending, _imagePending, _uploadPending;
    private Func<Task<ArtworkUploadFile?>> _artworkPicker = PickArtworkFileAsync;
    private Action? _resizeImages;
    private Action? _visitImages;
    private Action? _stopEditor;
    private Func<Task>? _startEditor;
    public bool HasSaved { get; private set; }
    /// <summary>The library the item was opened in, or null outside a library. Reads and refreshes stay in it (official #6268).</summary>
    public int? LibraryId { get; init; }
    private Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private Brush TranslucentBrush(string key, double opacity)
    {
        var brush = (SolidColorBrush)Brush(key);
        return new SolidColorBrush(brush.Color) { Opacity = opacity };
    }
    public EditMetadataDialog(MediaItemDetail item, long? openingWriteRevision = null)
        : this(item, openingWriteRevision, embedded: false)
    {
    }

    private EditMetadataDialog(MediaItemDetail item, long? openingWriteRevision, bool embedded)
    {
        _embedded = embedded;
        _item = item; _state = new(item); _api = App.Services.GetRequiredService<MediaMaintenanceApi>();
        _client = App.Services.GetRequiredService<SiloApiClient>();
        _identityOwner = _client.CaptureIdentityContext();
        _owner = _api.CaptureContext();
        _openingAccess = _owner.AccessGeneration;
        _header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _header.Padding = new Thickness(20, 16, 16, 16);
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        heading.Children.Add(new TextBlock { Text = "Edit Metadata", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }.Keyed("web.item.dialog.editMetadataTitle"));
        heading.Children.Add(new Border { Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(4), Background = Brush("SurfaceRaisedBrush"),
            Child = TypeBadge(item.Type) });
        _header.Children.Add(heading); _lockedCount.Foreground = Brush("SecondaryTextBrush");
        Grid.SetColumn(_lockedCount, 1); _header.Children.Add(_lockedCount);
        var cornerClose = EditorDialogPresentation.CornerClose(this); Grid.SetColumn(cornerClose, 2); _header.Children.Add(cornerClose);
        Title = _header; PrimaryButtonText = AppStrings.Get("web.item.editMetadata.saveChanges"); CloseButtonText = AppStrings.Get("common.cancel");
        this.KeyedDialog(close: "common.cancel");
        AppLocalization.Register(this, RefreshLocale);
        DefaultButton = ContentDialogButton.Primary; Background = Brush("AppBackgroundBrush");
        var maximumDialogWidth = ItemArtworkUpload.SlotsFor(item.Type).Count > 0 ? 1152 : 1024;
        EditorDialogPresentation.Configure(this, maximumDialogWidth, new Thickness(0));
        Resources["ContentDialogTitleMargin"] = new Thickness(0);
        _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new() { Width = new GridLength(160) });
        _root.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _navigationScroll = new() { Content = _navigation, Padding = new Thickness(0, 8, 0, 8), Background = new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = .1 }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _root.Children.Add(_navigationScroll); Grid.SetRow(_navigationScroll, 1);
        _scroll = new() { Content = _body, Padding = new Thickness(24, 20, 24, 20), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(_scroll, 1); Grid.SetRow(_scroll, 1); _root.Children.Add(_scroll);
        _writeNotice = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        _writeNotice.Children.Add(_writeStatus); _writeNotice.Children.Add(_retryWriteRefresh); _body.Children.Add(_writeNotice);
        _retryWriteRefresh.Click += async (_, _) => await FollowPendingWritesAsync(retry: true);
        var general = Section("general", "General");
        BuildFields(general, "general");
        var dates = Section("dates", "Dates & Ratings");
        BuildFields(dates, "dates");
        var tagFields = MetadataEditorFormPolicy.FieldsFor(item.Type, "tags");
        if (tagFields.Count > 0)
        {
            var tags = Section("tags", "Tags & Genres");
            foreach (var key in tagFields)
            {
                var placeholderKey = key switch
                {
                    "genres" => "web.item.editMetadata.addGenre",
                    "studios" => "web.item.editMetadata.addStudio",
                    "networks" => "web.item.editMetadata.addNetwork",
                    _ => "web.item.editMetadata.addCountry",
                };
                var input = new MetadataTagsInput((string[])_state.Fields[key]!, placeholderKey);
                _tagInputs[key] = input;
                input.Changed += (_, _) => { if (_updatingForm) return; _state.Set(key, input.Values); RefreshLocks(); };
                input.DraftChanged += (_, _) => UpdateWorkspaceFooter();
                var group = new StackPanel { Spacing = 6 };
                group.Children.Add(Label(key, char.ToUpper(key[0]) + key[1..])); group.Children.Add(input); tags.Children.Add(group);
                input.LabelBy(_labelBlocks[key]);
            }
            BuildCustomTags(tags);
        }
        if (MetadataEditorFormPolicy.FieldsFor(item.Type, "ids").Count > 0)
        {
            var ids = Section("ids", "External IDs");
            BuildFields(ids, "ids");
            BuildFieldLayout(ids, [["imdb_id"], ["tmdb_id"], ["tvdb_id"]]);
        }
        if (ItemArtworkUpload.SlotsFor(item.Type).Count > 0 && AuthorizationPolicy.CanCurateMetadata(App.Services.GetRequiredService<AuthService>()))
        {
            var canPickImages = MetadataEditorFormPolicy.CanEditImages(item.Type, AuthorizationPolicy.IsActingAdmin(App.Services.GetRequiredService<AuthService>()));
            var artwork = Section("images", "Images");
            _imageNavigation = (Button)_navigation.Children.Last();
            _imageNavigation.Visibility = canPickImages && item.Type != "episode" ? Visibility.Visible : Visibility.Collapsed;
            BuildImages(artwork, canPickImages);
        }
        var generalRows = new List<string[]> { new[] { "title" }, new[] { "sort_title", "original_title" }, new[] { "overview" }, new[] { "tagline" },
            item.Type switch
            {
                "movie" => new[] { "content_rating", "runtime" },
                "series" => new[] { "content_rating" },
                "season" or "episode" => new[] { "content_rating", "season_number" },
                _ => new[] { "content_rating" },
            } };
        if (item.Type == "episode") generalRows.Add(["episode_number", "runtime"]);
        BuildFieldLayout(general, generalRows.ToArray());
        BuildFieldLayout(dates, [["year", "release_date", "first_air_date"], ["last_air_date", "air_time", "air_timezone"], ["air_date"], ["rating_imdb", "rating_tmdb"], ["rating_rt_critic", "rating_rt_audience"]]);
        // An unselected section has not acquired a visual Parent yet. Its stored
        // layout still owns the rating row and is the authority for insertion.
        if (_fieldGroups.TryGetValue("rating_imdb", out var rating) && _fieldLayouts.Select(layout => layout.Grid).FirstOrDefault(grid => grid.Children.Contains(rating)) is Grid ratingRow)
            dates.Children.Insert(dates.Children.IndexOf(ratingRow), _ratingsHeading = new TextBlock { Text = AppStrings.Uppercase(AppStrings.Get("web.item.editMetadata.ratings")), FontSize = 11,
                FontWeight = FontWeights.SemiBold, CharacterSpacing = 100, Margin = new Thickness(0, 8, 0, 0), Foreground = Brush("SecondaryTextBrush") });
        _reset = new Button { Content = AppStrings.Get("web.item.editMetadata.resetToProvider"), FontSize = 13, Height = 32, MinHeight = 0,
            Padding = new Thickness(12, 4, 12, 4), Foreground = Brush("SecondaryTextBrush"),
            Style = (Style)Application.Current.Resources["GhostButtonStyle"], HorizontalAlignment = HorizontalAlignment.Left };
        // Not a keyed control: rewriting the flyout owner's content on load/open can stop its
        // confirmation flyout from opening. RefreshLocale updates it only on a real language change.
        _reset.Visibility = MetadataEditorFormPolicy.CanResetToProvider(item.Type) ? Visibility.Visible : Visibility.Collapsed;
        _resetFooter.Visibility = _reset.Visibility;
        _reorderedResetNote.Foreground = Brush("SecondaryTextBrush");
        _resetFooter.Children.Add(_reset);
        _resetFooter.Children.Add(_reorderedResetNote);
        _reset.IsEnabled = false;
        var reset = _reset;
        var confirmation = new StackPanel { Spacing = 12, MaxWidth = 340 };
        confirmation.Children.Add(new TextBlock { Text = AppStrings.Get("web.item.editMetadata.resetToProvider"), FontWeight = FontWeights.SemiBold }
            .Keyed("web.item.editMetadata.resetToProvider"));
        confirmation.Children.Add(_resetExplanation);
        var confirm = new Button { Content = AppStrings.Get("web.item.editMetadata.resetConfirm"),
            Style = (Style)Application.Current.Resources["DestructiveButtonStyle"] }.Keyed("web.item.editMetadata.resetConfirm");
        var flyout = new Flyout { Content = confirmation }; reset.Flyout = flyout; confirmation.Children.Add(confirm);
        confirm.Click += async (_, _) => { if (!CanSubmitReset || _resetCapability is not { } capability) return; _pending = true; confirm.IsEnabled = false; reset.IsEnabled = false; IsPrimaryButtonEnabled = false;
            try
            {
                var locksToKeep = _item.Type is "season" or "episode"
                    ? _state.EffectiveLocks(_item.LockedFields).Except(_state.FieldLockMap.Values).Order().ToArray()
                    : Array.Empty<int>();
                var completed = false;
                var refreshed = await RunOwnedWriteAsync(async ct =>
                {
                    completed = await _api.ResetToProviderAndWaitAsync(capability, _item.ContentId, locksToKeep, LibraryId, ct);
                    _customTagDraftHandled = true;
                });
                if (!CurrentOwner) return;
                HasSaved = true;
                Toast().Success(completed ? AppStrings.Get("web.item.toast.refreshed")
                    : "Metadata reset queued. Provider changes will appear when the job completes.");
                flyout.Hide();
                if (!UsesWorkspace) Hide();
                else
                {
                    _state.DiscardChanges();
                    RebaseItem(refreshed ?? _item);
                }
            }
            catch (OperationCanceledException) when (!CurrentOwner) { }
            catch (ApiException ex) when (ex.StatusCode == 422 && ex.FieldErrors.Any(error => error.Code == "reordered_series"))
            { if (CurrentOwner) Toast().Error(ex, AppStrings.Get("error.field.reordered_series")); }
            catch (ApiException ex) when (capability.AtomicReset && ex.StatusCode == 422)
            { if (CurrentOwner) Toast().Error(ex, "This server does not support atomic metadata reset. Nothing was changed."); }
            catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
            // Only _reset opens this flyout and the click re-checks CanSubmitReset, so the confirmation
            // must not stay disabled while a reconnect is still reloading the capability.
            finally { _pending = false; confirm.IsEnabled = true; RefreshWriteControls(); } };
        if (!embedded) Content = _root;
        ShowSection("general"); PrimaryButtonClick += Save;
        CloseButtonClick += DiscardActiveDraft;
        var auth = App.Services.GetRequiredService<AuthService>();
        var client = _client;
        void Retire()
        {
            if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(Retire); return; }
            if (CurrentOwner)
            {
                // A reconnect retires reads, not this profile's unsaved draft.
                var current = _api.CaptureContext();
                if (current == _owner) return;
                _owner = current;
                _resetCapability = null; _reset.IsEnabled = false; flyout.Hide();
                _ = LoadResetCapabilityAsync();
                _ = LoadSeriesOrderAsync();
                return;
            }
            _lifetime.Cancel(); _reset.IsEnabled = IsPrimaryButtonEnabled = false; flyout.Hide();
            RefreshWriteControls();
        }
        _startEditor = async () =>
        {
            auth.ProfileChanged += Retire; auth.UserChanged += Retire; auth.LoggedOut += Retire; client.ContextInvalidated += Retire;
            _api.PendingWrites.WriteStarted += MetadataWriteStarted;
            // A write can settle between the opening fetch and ShowAsync.
            _ = FollowPendingWritesAsync(retry: openingWriteRevision is { } revision && revision != _api.PendingWrites.Revision);
            RefreshWriteControls();
            Reflow();
            LoadCustomTagSuggestions();
            _ = LoadSeriesOrderAsync();
            await LoadResetCapabilityAsync();
                if (CurrentOwner) await BuildTranslation();
        };
        _stopEditor = () =>
        {
            _lifetime.Cancel(); _reset.IsEnabled = false;
            _api.PendingWrites.WriteStarted -= MetadataWriteStarted;
            auth.ProfileChanged -= Retire; auth.UserChanged -= Retire; auth.LoggedOut -= Retire; client.ContextInvalidated -= Retire;
        };
        if (!embedded)
        {
            Opened += async (_, _) => await _startEditor();
            SizeChanged += (_, _) => Reflow();
            Closing += GuardWorkspaceClose;
            Closed += (_, _) =>
            {
                CloseSeasonEditors();
                _stopEditor();
            };
        }
    }
    /// <summary>Official #5820: the curator's own labels, only when the detail carries them. No metadata refresh writes them, so there is no lock.</summary>
    private void BuildCustomTags(StackPanel tags)
    {
        const string key = "custom_tags";
        if (!_state.Fields.TryGetValue(key, out var saved)) return;
        var input = new MetadataTagsInput((string[])saved!, "web.item.editMetadata.addCustomTag", "Add tag...", CustomTags.Normalize);
        _tagInputs[key] = input;
        input.Changed += (_, _) => { if (_updatingForm) return; _customTagDraftHandled = false; _state.Set(key, input.Values); RefreshLocks(); };
        input.DraftChanged += (_, _) => { if (input.HasPending) _customTagDraftHandled = false; UpdateWorkspaceFooter(); };
        var group = _customTagsGroup = new StackPanel { Spacing = 6 };
        group.Children.Add(Label(key, "Custom tags")); group.Children.Add(input);
        group.Children.Add(new TextBlock { Text = "Your own labels. A metadata refresh never changes them, and a profile can hide the titles that carry them.",
            FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") }.Keyed("web.item.editMetadata.customTagsHint"));
        tags.Children.Add(group);
        input.LabelBy(_labelBlocks[key]);
    }
    private StackPanel? _customTagsGroup;
    private void LoadCustomTagSuggestions()
    {
        if (_tagInputs.TryGetValue("custom_tags", out var input) && App.Services.GetService<CatalogApi>() is { } catalog)
            _ = input.LoadSuggestionsAsync(ct => catalog.GetCustomTagsAsync(_owner, ct), _lifetime.Token);
    }
    private bool CurrentOwner => !_lifetime.IsCancellationRequested && _client.IsCurrentIdentityContext(_identityOwner)
        && _client.CaptureContext().AccessGeneration == _openingAccess
        && AuthorizationPolicy.CanCurateMetadata(App.Services.GetRequiredService<AuthService>());
    private bool CanSubmitReset => MetadataEditorFormPolicy.CanResetToProvider(_item.Type) && !_seriesResetRefused
        && CurrentOwner && !WritePending && _resetCapability is { } capability
        && _api.IsCurrentContext(capability.Owner);

    private string? ResetSeriesId => _item.Type is "season" or "episode" ? _item.SeriesId : null;

    private async Task LoadSeriesOrderAsync()
    {
        if (_reset.Visibility != Visibility.Visible || !CurrentOwner || ResetSeriesId is not { Length: > 0 } seriesId) return;
        var owner = _owner;
        ApiResponse<AdminEpisodeOrder>? order;
        try
        {
            order = await App.Services.GetRequiredService<EpisodeOrderApi>()
                .GetEpisodeOrderAsync(owner, seriesId, withOrders: false, _lifetime.Token);
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or InvalidDataException
            or IOException or InvalidOperationException or OperationCanceledException)
        {
            // A failed read leaves the last confirmed inheritance in place.
            // The server still checks the order if Reset can be submitted.
            return;
        }
        if (CurrentOwner && owner == _owner && ResetSeriesId == seriesId)
            SetSeriesResetRefused(order?.Body.Inherited == false);
    }

    private void SetSeriesResetRefused(bool refused)
    {
        if (_seriesResetRefused == refused) return;
        _seriesResetRefused = refused;
        _reorderedResetNote.Visibility = refused ? Visibility.Visible : Visibility.Collapsed;
        RefreshReorderedResetNote();
        _reset.IsEnabled = CanSubmitReset;
        if (refused) _reset.Flyout?.Hide();
        Reflow();
    }

    private async Task LoadResetCapabilityAsync()
    {
        if (_reset.Visibility != Visibility.Visible) return;
        var owner = _owner;
        try
        {
            var capability = _openingCapability is { } prepared && prepared.Owner == owner
                ? prepared : await GetEditorCapabilityAsync(owner, _lifetime.Token);
            if (!CurrentOwner || owner != _owner) return;
            _resetCapability = capability;
            if (capability.ImageSlotLocks == true && ItemArtworkUpload.SlotsFor(_item.Type).Count > 0) EnableWorkspace();
            _workspaceArtworkRefresh?.Invoke();
            _resetExplanation.Text = capability.AtomicReset
                ? AppStrings.Get(_item.Type switch
                {
                    "season" => "web.item.editMetadata.resetDescriptionSeason",
                    "episode" => "web.item.editMetadata.resetDescriptionEpisode",
                    "series" => "web.item.editMetadata.resetDescriptionSeries",
                    _ => "web.item.editMetadata.resetDescription",
                })
                : "This server supports only legacy unlock and quick refresh. " +
                  (_item.Type is "season" or "episode" ? "Editable metadata locks are removed before refreshing; other locks are preserved. " : "All locks on this item are removed before refreshing. ") +
                  "Provider-empty fields may retain old values, and locks stay removed if refresh fails. This is not an atomic reset. " +
                  (_item.Type == "series" ? "Locked seasons and episodes keep their edits. " : "") + "Changes appear after the server job completes.";
            _reset.IsEnabled = CanSubmitReset;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (CurrentOwner && owner == _owner) ToolTipService.SetToolTip(_reset, "Reset availability could not be checked. Reopen the editor to retry. " + ex.DisplayMessage()); }
    }
    private ToastService Toast() => App.Services.GetRequiredService<ToastService>();
    private void Changed(string? childId = null) => WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(
        MediaSurfaceChangeKind.ItemMetadataRefreshed, childId ?? _item.ContentId, childId == null ? _item.SeriesId : _item.ContentId));
    private void BuildFields(StackPanel panel, string section)
    {
        foreach (var key in MetadataEditorFormPolicy.FieldsFor(_item.Type, section))
        {
            // Every field in this policy has an existing web.* label in the shipped catalog.
            var label = AppStrings.Get(FieldKey(key)!);
            if (key is "runtime" or "year" or "season_number" or "episode_number" || key.StartsWith("rating_"))
            {
                var max = key is "rating_imdb" or "rating_tmdb" ? 10d
                    : key is "rating_rt_critic" or "rating_rt_audience" ? 100d : double.PositiveInfinity;
                Number(panel, key, label, 0, max, key == "season_number" && _item.Type == "episode");
            }
            else Text(panel, key, label);
        }
    }
    private StackPanel Section(string key, string title)
    {
        var panel = new StackPanel { Spacing = 16 }; _sections[key] = panel; _body.Children.Add(panel);
        var button = new Button { Content = title, Tag = key, FontSize = 13, FontWeight = FontWeights.Medium, Padding = new Thickness(16, 8, 16, 8), Height = 36, MinHeight = 36, CornerRadius = new CornerRadius(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
        if (SectionKey(key) is { } sectionKey) button.Keyed(sectionKey);
        button.Click += (_, _) => ShowSection(key); _navigation.Children.Add(button); return panel;
    }
    private void ShowSection(string key)
    {
        foreach (var section in _sections) section.Value.Visibility = section.Key == key ? Visibility.Visible : Visibility.Collapsed;
        if (key == "images" && CanBrowseArtwork && _artworkSeasonTarget == null) _visitImages?.Invoke();
        RefreshNavigation();
        if (EditorXamlRoot is not null) Reflow();
        // The new section starts at the top. Animating from the old section's
        // scroll offset can put a short artwork picker entirely offscreen.
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
    }
    private void RefreshNavigation()
    {
        var narrow = (EditorXamlRoot?.Size.Width ?? 1100) < 640;
        foreach (var button in _navigation.Children.OfType<Button>())
        {
            var selected = _sections[(string)button.Tag].Visibility == Visibility.Visible;
            button.Foreground = Brush(selected ? "PrimaryTextBrush" : "SecondaryTextBrush");
            button.Background = selected ? TranslucentBrush("AccentBrush", .08) : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.BorderBrush = Brush("AccentMarkBrush");
            button.BorderThickness = selected ? narrow ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 2, 0) : new Thickness(0);
        }
    }
    private void BuildFieldLayout(StackPanel section, string[][] rows)
    {
        var rowIndex = 0;
        foreach (var row in rows)
        {
            var keys = row.Where(_fieldGroups.ContainsKey).ToArray(); if (keys.Length == 0) continue;
            var grid = new Grid { RowSpacing = 16, ColumnSpacing = 16 };
            foreach (var key in keys) { var group = _fieldGroups[key]; section.Children.Remove(group); grid.Children.Add(group); }
            section.Children.Insert(rowIndex++, grid); _fieldLayouts.Add((grid, [keys]));
        }
    }

    private void Reflow()
    {
        var width = EditorXamlRoot?.Size.Width ?? 1100;
        var narrow = width < 640;
        var horizontalMargin = UsesWorkspace ? (narrow ? 18 : 42) : (narrow ? 2 : 34);
        var dialogWidth = Math.Max(260, Math.Min(UsesWorkspace ? 1150 : 1022, width - horizontalMargin));
        if (!_embedded)
        {
            _root.Width = dialogWidth;
            _header.Width = dialogWidth;
        }
        _scroll.Padding = narrow ? new Thickness(16) : new Thickness(24, 20, 24, 20);
        foreach (var (grid, rows) in _fieldLayouts)
        {
            grid.RowDefinitions.Clear(); grid.ColumnDefinitions.Clear();
            var columns = narrow ? 1 : rows.Max(row => row.Length);
            for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var rowIndex = 0;
            foreach (var keys in rows)
            {
                if (narrow)
                {
                    foreach (var key in keys) { grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); Grid.SetRow(_fieldGroups[key], rowIndex++); Grid.SetColumn(_fieldGroups[key], 0); Grid.SetColumnSpan(_fieldGroups[key], 1); }
                }
                else
                {
                    grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    for (var column = 0; column < keys.Length; column++) { var group = _fieldGroups[keys[column]]; Grid.SetRow(group, rowIndex); Grid.SetColumn(group, column); Grid.SetColumnSpan(group, keys.Length == 1 ? columns : 1); }
                    rowIndex++;
                }
            }
        }
        _resizeImages?.Invoke();
        if (!_embedded)
        {
            // The shell owns the viewport and the command bar. Embedded editors
            // are arranged by their host grid and have no dialog title to measure.
            var reset = ActiveResetFooter;
            if (_commandResetFooter != reset && _commandResetFooter?.Parent is Panel commandsPanel)
                commandsPanel.Children.Remove(_commandResetFooter);
            _commandResetFooter = reset;
            EditorDialogPresentation.ReflowCommands(this, narrow, narrow ? new Thickness(16, 12, 16, 12) : new Thickness(20, 14, 20, 14), reset);
            _header.Measure(new Windows.Foundation.Size(dialogWidth, double.PositiveInfinity));
            var commands = EditorDialogPresentation.Descendants<Grid>(this).FirstOrDefault(grid => grid.Name == "CommandSpace");
            commands?.Measure(new Windows.Foundation.Size(dialogWidth, double.PositiveInfinity));
            var viewport = EditorXamlRoot?.Size.Height ?? 900;
            var commandsHeight = commands?.DesiredSize.Height ?? (narrow ? 96 : 60);
            var bodyLimit = Math.Max(80, viewport - 64 - (UsesWorkspace ? 40 : 0) - _header.DesiredSize.Height - commandsHeight - 2);
            if (UsesWorkspace) _root.Height = bodyLimit;
            else
            {
                var contentWidth = dialogWidth - (narrow ? 0 : 160) - _scroll.Padding.Left - _scroll.Padding.Right;
                _body.Measure(new Windows.Foundation.Size(Math.Max(1, contentWidth), double.PositiveInfinity));
                var naturalHeight = _body.DesiredSize.Height + _scroll.Padding.Top + _scroll.Padding.Bottom + (narrow ? 44 : 0);
                _root.Height = Math.Min(bodyLimit, naturalHeight);
            }
        }
        foreach (var input in _numberInputs.Values)
            foreach (var text in EditorDialogPresentation.Descendants<TextBox>(input)) text.Style = (Style)Application.Current.Resources["DarkTextBoxStyle"];
        _navigation.Orientation = narrow ? Orientation.Horizontal : Orientation.Vertical;
        _root.ColumnDefinitions[0].Width = narrow ? new GridLength(0) : new GridLength(160);
        Grid.SetRow(_navigationScroll, narrow ? 0 : 1); Grid.SetColumnSpan(_navigationScroll, narrow ? 2 : 1);
        _navigationScroll.HorizontalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _navigationScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        Grid.SetColumn(_scroll, narrow ? 0 : 1); Grid.SetColumnSpan(_scroll, narrow ? 2 : 1);
        // Horizontal navigation scrolls on small windows instead of clipping.
        _navigation.Spacing = 0;
        ReflowArtwork();
        RefreshNavigation();
    }
    private Grid Label(string key, string text)
    {
        var row = new Grid();
        var labelBlock = new TextBlock { Text = text, FontSize = 12, LineHeight = 12, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("SecondaryTextBrush"), FontWeight = FontWeights.Medium }.Keyed(FieldKey(key) ?? "");
        _labelBlocks[key] = labelBlock; row.Children.Add(labelBlock);
        if (_state.FieldLockMap.TryGetValue(key, out var field))
        {
            // A toggle, so assistive technology reads whether the field is locked (the WebUI's aria-pressed); it looks as the ghost button did.
            // A 24px target whose padding keeps the focus ring off the icon (official #5609); the negative margins keep the label row's height
            // and put the icon flush with the field's end edge.
            var button = new ToggleButton { Padding = new Thickness(6, 0, 6, 0), Height = 24, MinHeight = 0, MinWidth = 24, Margin = new Thickness(0, -3, -6, -3), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Right, Style = (Style)Application.Current.Resources["GhostToggleButtonStyle"] };
            // The lock follows the toggle's state, so a click, a key and assistive technology's Toggle all change it alike; repainting the
            // state RefreshLocks computes finds nothing to change.
            void ApplyToggle()
            {
                var wanted = button.IsChecked == true;
                if (wanted == _state.EffectiveLocks(_item.LockedFields).Contains(field)) return;
                _state.SetLock(field, wanted); RefreshLocks();
            }
            button.Checked += (_, _) => ApplyToggle(); button.Unchecked += (_, _) => ApplyToggle();
            _lockButtons.Add((key, button)); row.Children.Add(button); RefreshLocks();
        }
        return row;
    }
    private void RefreshLocks()
    {
        var locks = _state.EffectiveLocks(_item.LockedFields);
        _lockedCount.Text = AppStrings.Get("web.item.editMetadata.lockedCount", new Dictionary<string, object?> { ["count"] = locks.Count.ToString("N0", AppStrings.FormatCulture) }, $"{locks.Count} locked");
        _lockedCount.Visibility = _state.FieldLockMap.Count > 0 && locks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (field, button) in _lockButtons)
        {
            var locked = locks.Contains(_state.FieldLockMap[field]);
            button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
                { WebUiIcon.Create(locked ? "lock-keyhole" : "lock-keyhole-open", 12, Brush(locked ? "WarningBrush" : "SecondaryTextBrush")),
                  new TextBlock { Text = locked ? AppStrings.Get("web.item.editMetadata.locked") : "", FontSize = 10, Foreground = Brush(locked ? "WarningBrush" : "SecondaryTextBrush") } } };
            button.IsChecked = locked;
            // Named after the field's visible label, whether or not it is locked: the toggle state says which.
            var fieldLabel = FieldKey(field) is { } labelKey ? AppStrings.Get(labelKey) : _labelBlocks.TryGetValue(field, out var block) ? block.Text : field;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, AppStrings.Get("web.item.editMetadata.lockField", new Dictionary<string, object?> { ["field"] = fieldLabel }, "Lock " + fieldLabel));
        }
        UpdateWorkspaceFooter();
    }
    private void Text(StackPanel panel, string key, string label)
    {
        var group = new StackPanel { Spacing = 6 }; _fieldGroups[key] = group; group.Children.Add(Label(key, label));
        var input = new TextBox { Text = _state.Fields[key]?.ToString() ?? "", FontSize = 14, Height = 36, MinHeight = 36, Style = (Style)Application.Current.Resources["DarkTextBoxStyle"], CornerRadius = new CornerRadius(10) };
        _textInputs[key] = input;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(input, _labelBlocks[key]);
        if (key == "overview") { input.AcceptsReturn = true; input.TextWrapping = TextWrapping.Wrap; input.Height = input.MinHeight = 100; input.Padding = new Thickness(12, 10, 12, 10); }
        if (key == "tagline") input.PlaceholderText = AppStrings.Get("web.item.editMetadata.noTagline");
        if (key.EndsWith("_date")) input.PlaceholderText = "YYYY-MM-DD";
        input.TextChanged += (_, _) => { if (_updatingForm) return; CaptureVisibleValue(key, input.Text); RefreshLocks(); };
        group.Children.Add(input); panel.Children.Add(group);
    }
    private void Number(StackPanel panel, string key, string label, double min, double max, bool disabled = false)
    {
        var group = new StackPanel { Spacing = 6 }; _fieldGroups[key] = group; group.Children.Add(Label(key, label));
        var input = new NumberBox { Value = _state.Fields[key] is double value ? value : double.NaN, Minimum = min, Maximum = max, IsEnabled = !disabled, Height = 36, MinHeight = 36, CornerRadius = new CornerRadius(10) };
        if (!disabled) _numberInputs[key] = input;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(input, _labelBlocks[key]);
        input.ValueChanged += (_, _) => { if (_updatingForm) return; CaptureVisibleValue(key, double.IsNaN(input.Value) ? null : input.Value); RefreshLocks(); };
        group.Children.Add(input); panel.Children.Add(group);
    }
    private async void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var editor = ActiveEditor;
        if (editor == null) return;
        if (editor.UsesWorkspace && editor._workspaceTab == "artwork")
        {
            if (editor._applyArtworkDraft != null) await editor._applyArtworkDraft();
        }
        else await editor.SaveFieldsAsync();
    }

    private async Task SaveFieldsAsync()
    {
        if (WritePending || !CurrentOwner) return;
        // WinUI change notifications can still be queued when Save is invoked.
        // Snapshot the visible form so the submitted draft is the user's latest input.
        foreach (var (key, input) in _textInputs) CaptureVisibleValue(key, input.Text);
        foreach (var (key, input) in _numberInputs) CaptureVisibleValue(key, double.IsNaN(input.Value) ? null : input.Value);
        foreach (var (key, input) in _choiceInputs) CaptureVisibleValue(key, input.SelectedItem as string ?? "");
        foreach (var (key, input) in _tagInputs) { input.CommitPending(); CaptureVisibleValue(key, input.Values); }
        RefreshLocks();
        var shown = _item;
        var changes = _state.ValueChanges();
        var locks = _state.LockChange(shown.LockedFields);
        foreach (var (key, value) in changes)
            if (key.EndsWith("_date") && value is string date && date.Length > 0 && !DateOnly.TryParseExact(date, "yyyy-MM-dd", out _)) { Toast().Error("Use YYYY-MM-DD for dates."); return; }
        if (changes.Count == 0 && locks.IsEmpty) { if (!UsesWorkspace) Hide(); return; }
        _pending = true; RefreshWriteControls();
        try
        {
            int[]? writtenLocks = null;
            var refreshed = await RunOwnedWriteAsync(async ct =>
            {
                if (UsesWorkspace && !locks.IsEmpty && changes.ContainsKey("custom_tags"))
                {
                    var current = await CurrentItemAsync(ct);
                    if (current.CustomTags == null)
                    {
                        RebaseItem(current, tagSaveRefused: true);
                        throw new InvalidOperationException(CustomTagsUnavailable);
                    }
                }
                var saved = await _api.UpdateMetadataAsync(shown.ContentId, changes, locks, async token => (await CurrentItemAsync(token)).LockedFields, ct);
                if (!locks.IsEmpty) writtenLocks = StoredLocks(saved, shown, locks);
                if (changes.ContainsKey("custom_tags")) _customTagDraftHandled = true;
            });
            // The list of tags in use changed with this title's.
            if (changes.ContainsKey("custom_tags")) App.Services.GetService<CatalogApi>()?.InvalidateCustomTags();
            if (!CurrentOwner) return;
            if (UsesWorkspace)
            {
                _state.AcceptChanges();
                ReconcileWrittenLocks(shown, refreshed, writtenLocks);
            }
            Toast().Success(AppStrings.Get("web.item.toast.metadataSaved"));
            if (!UsesWorkspace) Hide();
        }
        catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
        finally { _pending = false; RefreshWriteControls(); }
    }
    private void ReconcileWrittenLocks(MediaItemDetail shown, MediaItemDetail? refreshed, int[]? writtenLocks)
    {
        // The observer can adopt the shared GET (or its own recovery read) before the writer resumes.
        if (refreshed != null) RebaseItem(refreshed);
        else if (!ReferenceEquals(_item, shown)) RebaseItem(_item);
        else if (writtenLocks != null)
        {
            _item = shown.WithLockedFields(writtenLocks);
            _state.RebaseLocks(writtenLocks);
            RefreshLocks();
        }
    }

    /// <summary>The item as it is now, for what must not be decided on what was shown when the editor opened.</summary>
    private async Task<MediaItemDetail> CurrentItemAsync(CancellationToken ct)
    {
        var current = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, _item.ContentId, LibraryId, ct);
        return current.ContentId == _item.ContentId && current.Type == _item.Type ? current : throw new InvalidOperationException(ArtworkLoadFailed());
    }

    /// <summary>The locks the server answered with; without a whole item in the answer, the shown ones with this change.</summary>
    private static int[] StoredLocks(MediaItemDetail? saved, MediaItemDetail shown, MetadataLockChange locks) =>
        saved?.ContentId == shown.ContentId ? [.. saved!.LockedFields] : locks.ApplyTo(shown.LockedFields);

    private void CaptureVisibleValue(string key, object? value)
    {
        if (JsonSerializer.Serialize(_state.Fields[key]) != JsonSerializer.Serialize(value)) _state.Set(key, value);
    }
    private static string String(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private async Task BuildTranslation()
    {
        if (_item.Type is not ("movie" or "series" or "season" or "episode")) return;
        try
        {
            var capability = await _api.GetMetadataAiCapabilityAsync(_lifetime.Token);
            if (String(capability, "state") != "available") return;
            var panel = new StackPanel { Spacing = 12 };
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            heading.Children.Add(WebUiIcon.Create("languages", 16, Brush("SecondaryTextBrush")));
            heading.Children.Add(new TextBlock { Text = "Translate with AI", FontSize = 14, FontWeight = FontWeights.Medium }.Keyed("web.item.translate.heading"));
            panel.Children.Add(heading);
            var descriptionKey = _item.Type switch
            {
                "series" => "web.item.translate.bodySeries",
                "movie" => "web.item.translate.bodyMovie",
                _ => "web.item.translate.bodyOther",
            };
            panel.Children.Add(new TextBlock { Text = AppStrings.Get(descriptionKey), FontSize = 12,
                TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") }.Keyed(descriptionKey));
            var languages = new ComboBox { Header = AppStrings.Get("web.item.translate.language"), PlaceholderText = AppStrings.Get("web.item.translate.selectLanguage"), MinWidth = 150,
                FontSize = 14, Padding = new Thickness(8, 4, 8, 4), VerticalAlignment = VerticalAlignment.Bottom };
            foreach (var language in MediaLanguageCatalog.All) languages.Items.Add(new ComboBoxItem { Content = language.Label, Tag = language.Code });
            var force = new ToggleSwitch { MinHeight = 36, Height = 36, VerticalAlignment = VerticalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(force, AppStrings.Get("web.item.translate.force"));
            var forceGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 36, VerticalAlignment = VerticalAlignment.Bottom };
            forceGroup.Children.Add(force);
            var forceLabel = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            forceGroup.Children.Add(forceLabel);
            var button = new Button { Content = AppStrings.Get("web.item.translate.translate"), Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"], VerticalAlignment = VerticalAlignment.Bottom };
            void RefreshTranslationControls()
            {
                languages.Header = AppStrings.Get("web.item.translate.language");
                languages.PlaceholderText = AppStrings.Get("web.item.translate.selectLanguage");
                forceLabel.Text = AppStrings.Get("web.item.translate.force");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(force, forceLabel.Text);
                button.Content = AppStrings.Get(button.IsEnabled ? "web.item.translate.translate" : "web.item.translate.translating");
            }
            RefreshTranslationControls(); _translationLocaleRefreshers.Add(RefreshTranslationControls);
            var controls = new WrapPanel { HorizontalSpacing = 12, VerticalSpacing = 12 };
            controls.Children.Add(languages); controls.Children.Add(forceGroup); controls.Children.Add(button);
            var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Foreground = Brush("SecondaryTextBrush") };
            panel.Children.Add(controls); panel.Children.Add(status);
            var general = _sections["general"];
            // Opened can finish its capability read before WinUI assigns visual parents.
            // Use the layout's child collection; seasons and episodes have no rating row.
            var ratingRow = _fieldGroups.TryGetValue("content_rating", out var rating)
                ? general.Children.OfType<Grid>().FirstOrDefault(grid => grid.Children.Contains(rating)) : null;
            general.Children.Insert(ratingRow == null ? general.Children.Count : general.Children.IndexOf(ratingRow),
                new Border { Child = panel, Padding = new Thickness(12), BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"), CornerRadius = new CornerRadius(10), Background = TranslucentBrush("MutedBrush", .3) });
            Reflow();
            button.Click += async (_, _) =>
            {
                if (languages.SelectedItem is not ComboBoxItem selected) { Toast().Error(AppStrings.Get("web.item.translate.pickLanguage")); return; }
                button.IsEnabled = false; languages.IsEnabled = false; force.IsEnabled = false; button.Content = AppStrings.Get("web.item.translate.translating");
                try
                {
                    var started = await _api.TranslateMetadataAsync(_item.ContentId, (string)selected.Tag, _item.Type == "series", force.IsOn, _lifetime.Token);
                    var jobId = String(started, "id");
                    while (!_lifetime.IsCancellationRequested)
                    {
                        var response = await _api.GetTranslationJobsAsync(_item.ContentId, _lifetime.Token);
                        var jobs = response.GetProperty("jobs").EnumerateArray().ToArray();
                        var job = jobId.Length > 0 ? jobs.FirstOrDefault(value => String(value, "id") == jobId) : jobs.FirstOrDefault();
                        var state = String(job, "status");
                        var progress = String(job, "progress_message");
                        var statusArgs = new Dictionary<string, object?>
                        {
                            ["status"] = progress.Length > 0 ? progress : AppStrings.Get("web.item.translate.working"),
                        };
                        var statusKey = "web.item.translate.status";
                        if (job.ValueKind == JsonValueKind.Object && job.TryGetProperty("fields_total", out var total) && total.GetInt32() > 0)
                        {
                            statusKey = "web.item.translate.statusWithFields";
                            statusArgs["done"] = job.GetProperty("fields_done").GetInt32();
                            statusArgs["total"] = total.GetInt32();
                        }
                        status.Text = AppStrings.Get(statusKey, statusArgs);
                        status.Visibility = Visibility.Visible;
                        if (state == "completed")
                        {
                            var fieldsTotal = job.TryGetProperty("fields_total", out var completedTotal) ? completedTotal.GetInt32() : 0;
                            var fieldsDone = job.TryGetProperty("fields_done", out var completedDone) ? completedDone.GetInt32() : 0;
                            HasSaved = true; Changed(); status.Text = ""; status.Visibility = Visibility.Collapsed;
                            Toast().Success(fieldsTotal == 0 ? AppStrings.Get("web.item.translate.nothingToTranslate")
                                : AppStrings.Get("web.item.translate.translated", new Dictionary<string, object?> { ["count"] = fieldsDone, ["field_count"] = fieldsDone.ToString("N0", AppStrings.FormatCulture) },
                                    $"Translated {fieldsDone} description{(fieldsDone == 1 ? "" : "s")}."));
                            break;
                        }
                        if (state == "failed") throw new InvalidOperationException(String(job, "error_message") is { Length: > 0 } message
                            ? message : AppStrings.Get("web.item.translate.failed"));
                        await Task.Delay(1500, _lifetime.Token);
                    }
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
                catch (Exception ex) { Toast().Error(ex); }
                finally { button.IsEnabled = true; languages.IsEnabled = true; force.IsEnabled = true; button.Content = AppStrings.Get("web.item.translate.translate"); }
            };
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Toast().Error(ex); }
    }
    private void BuildImages(StackPanel section, bool canPickImages)
    {
        var panel = BuildArtworkLayout(section, canPickImages);
        if (!canPickImages) return;
        panel.Spacing = 12;
        var notice = new TextBlock { Text = AppStrings.Get("web.item.images.immediateNotice"), FontSize = 11, TextWrapping = TextWrapping.Wrap }.Keyed("web.item.images.immediateNotice");
        notice.Foreground = Brush("SecondaryTextBrush");
        var immediateNotice = new Border { Child = notice, Padding = new Thickness(12, 8, 12, 8), Background = TranslucentBrush("MutedBrush", .5), CornerRadius = new CornerRadius(12) };
        panel.Children.Add(immediateNotice);
        Border? legacySeasonNote = null;
        if (_item.Type == "season")
        {
            var hint = new Grid { ColumnSpacing = 8 };
            hint.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            hint.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hint.Children.Add(WebUiIcon.Create("circle-alert", 14, Brush("WarningBrush")));
            var copy = new TextBlock { Text = AppStrings.Get("web.item.images.seasonNotice"),
                FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brush("WarningBrush") }.Keyed("web.item.images.seasonNotice");
            Grid.SetColumn(copy, 1); hint.Children.Add(copy);
            legacySeasonNote = new Border { Child = hint, Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1), BorderBrush = TranslucentBrush("WarningBrush", .2), Background = TranslucentBrush("WarningBrush", .05) };
            panel.Children.Add(legacySeasonNote);
        }
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var textless = new ToggleButton { Content = AppStrings.Get("web.item.images.textless"), FontSize = 11, FontWeight = FontWeights.Medium, Height = 30, MinHeight = 0,
            Padding = new Thickness(10, 6, 10, 6), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = Brush("SecondaryTextBrush"), CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Right };
        CollectionText.KeyedContent(textless, "web.item.images.textless");
        textless.HorizontalAlignment = HorizontalAlignment.Left;
        // Upload your own image; it is listed with the local choices (official Upload control, one per tab).
        var uploadIcon = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        var uploadText = new TextBlock { FontSize = 11, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        var uploadContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 }; uploadContent.Children.Add(uploadIcon); uploadContent.Children.Add(uploadText);
        var upload = new Button { Content = uploadContent, Tag = "upload", Height = 30, MinHeight = 0, MinWidth = 104, Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(10),
            Foreground = Brush("SecondaryTextBrush"), Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(textless); actions.Children.Add(upload);
        var tabRow = new Grid { RowSpacing = 4 };
        tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); tabRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tabRow.Children.Add(tabs); Grid.SetColumn(actions, 1); tabRow.Children.Add(actions); panel.Children.Add(tabRow);
        var providers = new WrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4, Visibility = Visibility.Collapsed };
        providers.KeyedName("web.item.images.filterByProvider");
        tabRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumnSpan(providers, 2);
        Grid.SetRow(providers, 2);
        tabRow.Children.Add(providers);
        // The filter and upload controls wrap below the tabs when the row is too narrow for both.
        void LayoutTabRow()
        {
            if (tabRow.ActualWidth <= 0) return;
            tabs.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity)); actions.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var wrap = tabs.DesiredSize.Width + 8 + actions.DesiredSize.Width > tabRow.ActualWidth;
            Grid.SetRow(actions, wrap ? 1 : 0); Grid.SetColumn(actions, wrap ? 0 : 1); Grid.SetColumnSpan(actions, wrap ? 2 : 1);
        }
        tabRow.SizeChanged += (_, _) => LayoutTabRow();
        var warnings = new TextBlock { Foreground = Brush("WarningBrush"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed }; panel.Children.Add(warnings);
        var grid = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8, Margin = new Thickness(0, 0, 12, 4) }; panel.Children.Add(grid);
        var apply = new Button { Content = "Apply Poster", IsEnabled = false, Visibility = Visibility.Collapsed, Height = 32, MinHeight = 32,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch }; panel.Children.Add(apply);
        List<JsonElement>? images = null;
        JsonElement current = default, selection = default;
        var type = ItemArtworkUpload.SlotsFor(_item.Type)[0];
        string? providerFilter = null;
        var applied = new Dictionary<string, string>();
        var loadingImages = false;
        var cards = new List<(Button Button, Image Picture, Border Selection)>();
        void ResizeImages()
        {
            var narrow = (EditorXamlRoot?.Size.Width ?? 1100) < 640;
            var columns = type == "poster" ? narrow ? 3 : 4 : narrow ? 2 : 3;
            var actualWidth = UsesWorkspace ? _artworkPickerPanel!.ActualWidth : panel.ActualWidth;
            var available = actualWidth > 0 ? actualWidth - 12
                : (_embedded ? _workspaceHost?._root.Width ?? 600 : _root.Width) - (narrow ? 0 : 160) - _scroll.Padding.Left - _scroll.Padding.Right - 12;
            // WrapPanel receives rounded DesiredSize values. Round the card budget
            // down in physical pixels so the fourth card cannot exceed that row.
            var scale = EditorXamlRoot?.RasterizationScale ?? 1;
            var cardWidth = Math.Max(24, Math.Floor((available - (columns - 1) * 8) / columns * scale) / scale);
            foreach (var (card, picture, _) in cards)
            {
                card.Width = cardWidth;
                picture.Width = cardWidth - 2; picture.Height = picture.Width * (type == "poster" ? 1.5 : 9d / 16);
            }
        }
        _resizeImages = ResizeImages;
        panel.SizeChanged += (_, _) => ResizeImages();
        _artworkPickerPanel!.SizeChanged += (_, _) => ResizeImages();
        bool IsCurrentImage(string original) => applied.TryGetValue(type, out var latest)
            ? original == latest
            : original.StartsWith("upload://", StringComparison.Ordinal) || original == String(current, type + "_url");
        void SelectionPresentation()
        {
            foreach (var (card, _, badge) in cards)
            {
                var original = (string)card.Tag;
                var selected = selection.ValueKind == JsonValueKind.Object && String(selection, "original_url") == original
                    && String(selection, "provider_id") == String((JsonElement)card.DataContext, "provider_id");
                var isCurrent = IsCurrentImage(original);
                card.BorderBrush = selected ? Brush("AccentMarkBrush") : isCurrent ? TranslucentBrush("AccentMarkBrush", .5) : Brush("BorderBrush");
                badge.Visibility = selected && !isCurrent ? Visibility.Visible : Visibility.Collapsed;
            }
            _hasArtworkDraft = selection.ValueKind == JsonValueKind.Object && !IsCurrentImage(String(selection, "original_url"));
            apply.Visibility = !UsesWorkspace && selection.ValueKind == JsonValueKind.Object ? Visibility.Visible : Visibility.Collapsed;
            apply.IsEnabled = !WritePending && CurrentOwner && selection.ValueKind == JsonValueKind.Object;
            _artworkApplyText = type switch
            {
                "poster" => AppStrings.Get("web.item.images.applyPoster"),
                "backdrop" => AppStrings.Get("web.item.images.applyBackdrop"),
                "logo" => AppStrings.Get("web.item.images.applyLogo"),
                _ => AppStrings.Get("web.item.images.applyStill", fallback: "Apply Still"),
            };
            apply.Content = _imagePending ? AppStrings.Get("web.item.dialog.applying") : _artworkApplyText;
            tabs.Visibility = UsesWorkspace ? Visibility.Collapsed : Visibility.Visible;
            immediateNotice.Visibility = UsesWorkspace ? Visibility.Collapsed : Visibility.Visible;
            textless.Visibility = type is "logo" or "still" ? Visibility.Collapsed : Visibility.Visible;
            // Upload is busy only for its own request; an apply in flight merely disables it.
            upload.IsEnabled = !WritePending && CurrentOwner;
            uploadText.Text = ItemArtworkUpload.ButtonText(_uploadPending);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(upload, ItemArtworkUpload.UploadName(type));
            var wantsRing = _uploadPending;
            if (uploadIcon.Children.Count == 0 || (uploadIcon.Children[0] is ProgressRing) != wantsRing)
            {
                uploadIcon.Children.Clear();
                uploadIcon.Children.Add(wantsRing ? new ProgressRing { IsActive = true, Width = 16, Height = 16, Foreground = Brush("SecondaryTextBrush") } : WebUiIcon.Create("upload", 14, Brush("SecondaryTextBrush")));
            }
            LayoutTabRow();
            UpdateWorkspaceFooter();
        }
        _refreshImageSelection = SelectionPresentation;
        MediaItemCardActions.BindText(this, "ImageSelection", _ => SelectionPresentation());
        Dictionary<string, string> providerErrors = [];
        void RefreshProviderErrors()
        {
            var providers = string.Join(", ", providerErrors.Keys.Select(key => key.ToUpperInvariant()));
            warnings.Text = providerErrors.Count > 0 ? AppStrings.Get("web.item.images.providerErrors", new Dictionary<string, object?> { ["providers"] = providers }, "Could not load from " + providers) : "";
            warnings.Visibility = providerErrors.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        MediaItemCardActions.BindText(this, "ImageProviderErrors", _ => RefreshProviderErrors());
        void Render(bool preserveDraft = false)
        {
            grid.Children.Clear(); cards.Clear(); if (!preserveDraft) selection = default;
            var ofType = images?.Where(image => String(image, "type") == type &&
                (!String(image, "original_url").StartsWith("upload://", StringComparison.Ordinal) || IsCurrentImage(String(image, "original_url")))).ToArray() ?? [];
            var visible = ofType.Where(image => textless.IsChecked != true || type is "logo" or "still" || String(image, "language").Length == 0).ToArray();
            var providerIds = ofType.Select(image => String(image, "provider_id")).Distinct().ToArray();
            if (providerFilter != null && !providerIds.Contains(providerFilter)) providerFilter = null;
            var choices = providerFilter == null ? visible : visible.Where(image => String(image, "provider_id") == providerFilter).ToArray();
            providers.Visibility = UsesWorkspace && providerIds.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            providers.Children.Clear();
            if (providers.Visibility == Visibility.Visible)
            {
                AddProvider(null, AppStrings.Get("web.item.images.allProviders", fallback: "All"), visible.Length);
                foreach (var provider in providerIds)
                    AddProvider(provider, provider.ToUpperInvariant(), visible.Count(image => String(image, "provider_id") == provider));
            }
            void AddProvider(string? provider, string label, int count)
            {
                var button = new Button
                {
                    Content = label + " · " + count.ToString("N0", AppStrings.FormatCulture), FontSize = 11,
                    Padding = new Thickness(8, 4, 8, 4),
                    Style = (Style)Application.Current.Resources[provider == providerFilter ? "AccentButtonStyle" : "GhostButtonStyle"],
                };
                button.Click += (_, _) => { if (WritePending) return; providerFilter = provider; Render(); };
                providers.Children.Add(button);
            }
            foreach (var tab in tabs.Children.OfType<Button>()) tab.Style = (Style)Application.Current.Resources[Equals(tab.Tag, type) ? "AccentButtonStyle" : "GhostButtonStyle"];
            if (choices.Length == 0) grid.Children.Add(new TextBlock { Text = textless.IsChecked == true ? AppStrings.Get("web.item.images.noTextless") : AppStrings.Get("web.item.images.noImages"), FontSize = 14 }.Keyed(textless.IsChecked == true ? "web.item.images.noTextless" : "web.item.images.noImages"));
            foreach (var image in choices)
            {
                var picture = new Image { Stretch = type == "logo" ? Stretch.Uniform : Stretch.UniformToFill };
                if (String(image, "url") is { Length: > 0 } url) picture.Source = (ImageSource)new UrlToImageSourceConverter().Convert(url, typeof(ImageSource), null!, "");
                var body = new Grid(); body.Children.Add(picture);
                var original = String(image, "original_url"); var isCurrent = IsCurrentImage(original);
                if (isCurrent) body.Children.Add(new Border { Margin = new Thickness(4), Padding = new Thickness(6, 2, 6, 2), CornerRadius = new CornerRadius(4),
                    Background = TranslucentBrush("AccentBrush", .9), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock { Text = AppStrings.Get("web.item.images.current"), FontSize = 9, Foreground = Brush("AccentForegroundBrush"), FontWeight = FontWeights.SemiBold }.Keyed("web.item.images.current") });
                var selectionBadge = new Border { Tag = "selection", Width = 20, Height = 20, Margin = new Thickness(4), CornerRadius = new CornerRadius(10),
                    Background = Brush("AccentBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
                    Child = WebUiIcon.Create("check", 12, Brush("AccentForegroundBrush")) };
                body.Children.Add(selectionBadge);
                body.Children.Add(new Border { Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(4), CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = .6 }, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Child = new TextBlock { Text = String(image, "provider_id").ToUpperInvariant(), FontSize = 9, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) } });
                var button = new Button { Content = body, Tag = original, DataContext = image, Padding = new Thickness(0), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,
                    String(image, "provider_id").ToUpperInvariant() + " · " + ArtworkSlotName(type) + " " + (cards.Count + 1).ToString(AppStrings.FormatCulture));
                cards.Add((button, picture, selectionBadge));
                button.Click += (_, _) => { if (WritePending || UsesWorkspace && isCurrent) return;
                    selection = selection.ValueKind == JsonValueKind.Object && String(selection, "original_url") == original
                        && String(selection, "provider_id") == String(image, "provider_id") ? default : image;
                    SelectionPresentation(); Reflow(); };
                grid.Children.Add(button);
            }
            ResizeImages(); SelectionPresentation(); if (EditorXamlRoot is not null) Reflow();
        }
        string TabKey(string slot) => slot switch
        {
            "poster" => "web.item.images.posters",
            "backdrop" => "web.item.images.backdrops",
            "logo" => "web.item.images.logos",
            _ => "web.item.images.stills",
        };
        void SelectSlot(string slot)
        {
            if (type == slot || (UsesWorkspace && WritePending) || !ItemArtworkUpload.SlotsFor(_item.Type).Contains(slot)) return;
            void Change()
            {
                type = slot;
                _activeArtworkSlot = slot;
                textless.IsChecked = false;
                providerFilter = null;
                if (images != null) Render();
                else SelectionPresentation();
                _workspaceArtworkRefresh?.Invoke();
            }
            if (UsesWorkspace && _hasArtworkDraft) ConfirmDiscard(_artworkRail!, Change);
            else Change();
        }
        _selectArtworkSlot = SelectSlot;
        foreach (var imageType in _item.Type == "season" ? new[] { "poster" } : ItemArtworkUpload.SlotsFor(_item.Type))
        {
            var button = new Button { Content = AppStrings.Get(TabKey(imageType), fallback: imageType == "still" ? "Stills" : imageType), Tag = imageType, FontSize = 12, FontWeight = FontWeights.Medium,
                Height = 30, MinHeight = 0, Padding = new Thickness(12, 6, 12, 6), Style = (Style)Application.Current.Resources[imageType == "poster" ? "AccentButtonStyle" : "GhostButtonStyle"] };
            CollectionText.KeyedContent(button, TabKey(imageType));
            button.Click += (_, _) => SelectSlot(imageType); tabs.Children.Add(button);
        }
        textless.Click += (_, _) =>
        {
            if (images != null) Render(preserveDraft: UsesWorkspace);
        };
        _discardArtworkDraft = () => { selection = default; SelectionPresentation(); };
        _applyArtworkDraft = async () =>
        {
            if (WritePending || !CurrentOwner || selection.ValueKind != JsonValueKind.Object || !AuthorizationPolicy.IsActingAdmin(App.Services.GetRequiredService<AuthService>())) return;
            var selected = selection;
            var selectedType = String(selected, "type");
            _imagePending = true; RefreshWriteControls();
            try { var refreshed = await RunOwnedWriteAsync(async ct => { await _api.ApplyImageAsync(_item.ContentId, String(selected, "original_url"), selectedType, String(selected, "provider_id"), ct); }); if (!CurrentOwner) return;
                applied[selectedType] = String(selected, "original_url");
                if (_resetCapability?.ImageSlotLocks == false && !UsesWorkspace) _state.SetLock(ItemArtworkUpload.AllImagesLock, true);
                if (refreshed != null) RebaseItem(refreshed);
                Render(); Toast().Success(AppStrings.Get("web.item.toast.imageApplied")); }
            catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
            finally { _imagePending = false; RefreshWriteControls(); }
        };
        apply.Click += async (_, _) => await _applyArtworkDraft();
        async Task LoadImagesAsync()
        {
            if (loadingImages || !CurrentOwner) return;
            loadingImages = true;
            grid.Children.Clear();
            grid.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24 });
            var context = _api.CaptureContext();
            try
            {
                var result = await _api.GetImagesAsync(_item.ContentId, _lifetime.Token);
                if (!CurrentOwner) return;
                if (!_api.IsCurrentContext(context)) throw new OperationCanceledException();
                images = result.Items;
                current = result.Current;
                providerErrors = result.Errors;
                _artworkSlotCounts = images.GroupBy(image => String(image, "type")).ToDictionary(group => group.Key, group => group.Count());
                RefreshProviderErrors();
                Render();
                _workspaceArtworkRefresh?.Invoke();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch
            {
                if (!CurrentOwner) return;
                grid.Children.Clear();
                grid.Children.Add(new TextBlock { Text = AppStrings.Get("web.item.images.loadFailed"), FontSize = 14 }.Keyed("web.item.images.loadFailed"));
                var retry = WorkspaceButton("common.tryAgain", "Try again", "retry-images");
                retry.Click += async (_, _) => await LoadImagesAsync();
                grid.Children.Add(retry);
            }
            finally { loadingImages = false; }
        }
        upload.Click += async (_, _) =>
        {
            var slot = type;
            if (WritePending || !CurrentOwner || !ItemArtworkUpload.SlotsFor(_item.Type).Contains(slot) || !AuthorizationPolicy.IsActingAdmin(App.Services.GetRequiredService<AuthService>())) return;
            ArtworkUploadFile? file;
            try { file = await _artworkPicker(); }
            catch (OperationCanceledException) { return; }
            catch { if (CurrentOwner) Toast().Error(ItemArtworkUpload.GenericFailureMessage()); return; }
            // The dialog closed, or the account or server changed, while the picker was open.
            if (file == null || !CurrentOwner || WritePending) return;
            // Refused before anything is sent: wrong type first, then size.
            var refusal = ItemArtworkUpload.Check(file.ContentType, file.Length);
            if (refusal != ArtworkUploadRefusal.None) { Toast().Error(ItemArtworkUpload.RefusalMessage(refusal)); return; }
            _uploadPending = true; RefreshWriteControls();
            try
            {
                byte[]? bytes;
                // A read failure names the file's path; show only the generic text and log nothing about the file.
                try { bytes = await ItemArtworkUpload.ReadAsync(file, _lifetime.Token); }
                catch (OperationCanceledException) { return; }
                catch { if (CurrentOwner) Toast().Error(ItemArtworkUpload.GenericFailureMessage()); return; }
                if (!CurrentOwner) return;
                if (bytes == null) { Toast().Error(ItemArtworkUpload.RefusalMessage(ArtworkUploadRefusal.TooLarge)); return; }
                var owner = _identityOwner; var itemId = _item.ContentId;
                var refreshed = await RunOwnedWriteAsync(async ct => { await _api.UploadImageAsync(owner, itemId, slot, bytes, file.Name, file.ContentType, ct); });
                if (!CurrentOwner) return;
                // The list marks the upload as current once it reloads, so no earlier choice stays marked.
                applied.Remove(slot);
                if (_resetCapability?.ImageSlotLocks == false && !UsesWorkspace) _state.SetLock(ItemArtworkUpload.AllImagesLock, true);
                if (refreshed != null) RebaseItem(refreshed);
                Toast().Success(ItemArtworkUpload.SuccessMessage());
                await LoadImagesAsync();
            }
            catch (OperationCanceledException) when (!CurrentOwner) { }
            catch (Exception ex) { if (CurrentOwner) Toast().Error(ex, ItemArtworkUpload.FailureMessage(ex)); }
            finally { _uploadPending = false; RefreshWriteControls(); }
        };
        _visitImages = () => { SelectionPresentation(); if (images == null) _ = LoadImagesAsync(); };
    }
    // Files are offered by extension; the system names their type. A file it cannot name goes to the server unnamed.
    private static async Task<ArtworkUploadFile?> PickArtworkFileAsync()
    {
        if (App.MainWindowInstance is not { } window) return null;
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        foreach (var extension in ItemArtworkUpload.PickerExtensions) picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return null;
        var properties = await file.GetBasicPropertiesAsync();
        var type = file.FileType.ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", _ => "" };
        return new(file.Name, type, (long)properties.Size, async token => await file.OpenStreamForReadAsync().WaitAsync(token));
    }
}
