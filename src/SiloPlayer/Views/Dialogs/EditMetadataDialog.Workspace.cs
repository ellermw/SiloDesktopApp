using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class EditMetadataDialog
{
    private readonly bool _embedded;
    private EditMetadataDialog? _workspaceHost;
    private MetadataResetCapability? _openingCapability;
    private MediaItemDetail? _initialSeasonItem;
    private Button? _imageNavigation, _workspaceRefresh;
    private StackPanel? _workspaceTabs;
    private TextBlock? _heroTitle, _heroFacts;
    private Image? _heroPoster, _heroBackdrop;
    private string _workspaceTab = "details", _detailSection = "general";
    private bool _allowClose, _followingWorkspaceRefresh;
    private bool _hasArtworkDraft;
    private Func<Task>? _applyArtworkDraft;
    private Action? _discardArtworkDraft;
    private Action? _workspaceArtworkRefresh;
    private string? _artworkApplyText;
    private long? _initialSeasonWriteRevision;

    private bool UsesWorkspace => _workspaceTabs != null;
    private XamlRoot? EditorXamlRoot => _embedded ? _root.XamlRoot ?? _workspaceHost?.XamlRoot : XamlRoot;
    private EditMetadataDialog? ActiveEditor => _workspaceTab switch
    {
        "seasons" => _activeSeasonEditor,
        "artwork" => _inlineSeasonPicker ?? this,
        _ => this,
    };
    private bool HasFieldDraft => _state.HasChanges(_item.LockedFields) || _tagInputs.Values.Any(input => input.HasPending);
    private bool HasDraft => HasFieldDraft || _hasArtworkDraft;
    private bool ActiveDraft => ActiveEditor is { } editor && (editor._workspaceTab == "artwork" ? editor._hasArtworkDraft : editor.HasFieldDraft);

    private StackPanel? ActiveResetFooter
    {
        get
        {
            var active = ActiveEditor;
            if (active is { _workspaceTab: "details" }) return active._resetFooter;
            return UsesWorkspace ? null : _resetFooter;
        }
    }

    /// <summary>Try to open the series workspace with the requested season or episode selected.</summary>
    internal async Task<EditMetadataDialog> PrepareWorkspaceAsync(long writeRevision, CancellationToken ct = default)
    {
        if (ResetSeriesId is not { Length: > 0 } seriesId || _item.SeasonNumber is null) return this;
        var owner = _owner;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(TimeSpan.FromSeconds(30));
        MetadataResetCapability capability;
        MediaItemDetail series;
        try
        {
            capability = await GetEditorCapabilityAsync(owner, read.Token);
            read.Token.ThrowIfCancellationRequested();
            _openingCapability = capability;
            if (capability.ImageSlotLocks != true) return this;
            series = await App.Services.GetRequiredService<CatalogApi>().GetItemDetailAsync(_identityOwner, seriesId, LibraryId, read.Token);
            read.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && CurrentOwner && _api.IsCurrentContext(owner))
        {
            // Parent metadata is optional; the requested item is already available for editing.
            if (ex is not ApiException { StatusCode: 403 or 404 })
                LocalLog.AppendException("state_trace.txt", ex, "metadata_workspace_prepare");
            return this;
        }
        if (!CurrentOwner || !_api.IsCurrentContext(owner)) throw new OperationCanceledException(ct);
        if (series.Type != "series" || series.ContentId != seriesId) return this;
        return new EditMetadataDialog(series, writeRevision)
        {
            XamlRoot = XamlRoot,
            LibraryId = LibraryId,
            _initialSeasonItem = _item,
            _initialSeasonWriteRevision = writeRevision,
            _openingCapability = capability,
        };
    }

    private async Task<MetadataResetCapability> GetEditorCapabilityAsync(ApiRequestContext context, CancellationToken ct)
    {
        if (_workspaceHost?._resetCapability is { } current && current.Owner == context) return current;
        var capability = await _api.GetResetCapabilityAsync(context, ct);
        if (capability.ImageSlotLocks.HasValue) return capability;

        // The capabilities document is acting-admin only. The scoped listing is
        // available to curators on the server version that introduced slot locks.
        try
        {
            await _api.ListMetadataItemsAsync(context, new(Limit: 1), ct);
            return capability with { ImageSlotLocks = true, MetadataListing = true };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && _api.IsCurrentContext(context))
        {
            if (ex is not ApiException { StatusCode: 403 or 404 or 405 or 503 })
                LocalLog.AppendException("state_trace.txt", ex, "metadata_workspace_listing_probe");
            return capability with { ImageSlotLocks = false };
        }
    }

    private Button WorkspaceButton(string key, string fallback, string tag)
    {
        return new Button
        {
            Content = AppStrings.Get(key, fallback: fallback), Tag = tag, FontSize = 13,
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
        }.Keyed(key);
    }

    private void EnableWorkspace()
    {
        if (UsesWorkspace || !_sections.ContainsKey("images")) return;
        var openingArtwork = _sections["images"].Visibility == Visibility.Visible;
        _imageNavigation!.Visibility = Visibility.Collapsed;
        _attachArtworkLayout?.Invoke();
        _workspaceTabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        AddTab("details", "web.admin.metadata.tab.details", "Details");
        if (_item.Type == "series")
        {
            AddTab("seasons", "web.admin.metadata.tab.seasons", "Seasons & episodes");
            BuildSeasonsPane();
        }
        AddTab("artwork", "web.admin.metadata.tab.artwork", "Artwork");
        var tabs = new ScrollViewer
        {
            Content = _workspaceTabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, Padding = new Thickness(_embedded ? 0 : 16, 0, 16, 0),
        };
        if (_embedded)
        {
            var frame = new Grid();
            frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
            frame.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            frame.Children.Add(tabs);
            Grid.SetRow(_root, 1);
            frame.Children.Add(_root);
            _embeddedFrame = frame;
        }
        else
        {
            Localized.SetCloseButton(this, null);
            BuildWorkspaceHero(tabs);
            DefaultButton = ContentDialogButton.None;
        }
        ShowWorkspaceTab(_initialSeasonItem != null ? "seasons" : openingArtwork ? "artwork" : "details");

        void AddTab(string id, string key, string fallback)
        {
            var tab = WorkspaceButton(key, fallback, id);
            tab.Click += (_, _) => ShowWorkspaceTab(id);
            _workspaceTabs.Children.Add(tab);
        }
    }

    private void BuildWorkspaceHero(FrameworkElement tabs)
    {
        _header.Children.Clear();
        _header.ColumnDefinitions.Clear();
        _header.Padding = new Thickness(0);
        _header.Background = Brush("SurfaceRaisedBrush");
        _header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _heroBackdrop = new Image { Stretch = Stretch.UniformToFill, Opacity = .18, IsHitTestVisible = false };
        var backdropClip = new Border { Child = _heroBackdrop, Height = 118, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetRowSpan(backdropClip, 2);
        _header.Children.Add(backdropClip);
        var hero = new Grid { ColumnSpacing = 12, Padding = new Thickness(16, 12, 12, 8) };
        hero.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        hero.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        hero.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _heroPoster = new Image { Stretch = Stretch.UniformToFill };
        hero.Children.Add(new Border
        {
            Child = _heroPoster, Width = 48, Height = 72, CornerRadius = new CornerRadius(6),
            Background = Brush("MutedBrush"), BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1),
        });
        _heroTitle = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _heroFacts = new TextBlock { FontSize = 12, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap };
        var names = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { _heroTitle, _heroFacts } };
        Grid.SetColumn(names, 1);
        hero.Children.Add(names);
        _workspaceRefresh = new Button
        {
            Content = WebUiIcon.Create("refresh-cw", 16, Brush("SecondaryTextBrush")), Tag = "refresh",
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_workspaceRefresh, "Refresh metadata");
        _workspaceRefresh.KeyedName("web.admin.metadata.refresh");
        ToolTipService.SetToolTip(_workspaceRefresh, AppStrings.Get("web.admin.metadata.refresh", fallback: "Refresh metadata"));
        _workspaceRefresh.Click += async (_, _) => await RefreshWorkspaceMetadataAsync();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top,
            Children = { _workspaceRefresh, EditorDialogPresentation.CornerClose(this) },
        };
        Grid.SetColumn(actions, 2);
        hero.Children.Add(actions);
        _header.Children.Add(hero);
        Grid.SetRow(tabs, 1);
        _header.Children.Add(tabs);
        RefreshWorkspaceHero();
    }

    private void RefreshWorkspaceHero()
    {
        if (_heroTitle == null) return;
        _heroTitle.Text = _item.Title;
        var type = _item.Type == "series" ? AppStrings.Get("web.admin.metadata.type.show", fallback: "Show") : TypeBadge(_item.Type).Text;
        var lockCount = _item.LockedFields.Count;
        var lockText = lockCount == 0 ? AppStrings.Get("web.admin.metadata.noLocks", fallback: "No locked fields")
            : CountText("web.admin.metadata.lockedFields", lockCount, "Locked fields: ");
        _heroFacts!.Text = string.Join(" · ", new[]
        {
            type, _item.Year > 0 ? _item.Year.ToString(AppStrings.FormatCulture) : "",
            _item.Status == "unmatched" ? AppStrings.Get("web.admin.metadata.unmatched", fallback: "Unmatched") : "", lockText,
        }.Where(value => value.Length != 0));
        SetArtworkSource(_heroPoster!, _item.PosterUrl);
        SetArtworkSource(_heroBackdrop!, _item.BackdropUrl);
    }

    private void SetArtworkSource(Image image, string? url)
    {
        if (Equals(image.Tag, url)) return;
        image.Tag = url;
        image.Source = string.IsNullOrWhiteSpace(url) ? null
            : (ImageSource?)new UrlToImageSourceConverter().Convert(url, typeof(ImageSource), null!, "");
    }

    private async Task RefreshWorkspaceMetadataAsync()
    {
        if (WritePending || _followingWorkspaceRefresh || !CurrentOwner) return;
        var item = _item;
        MetadataRefreshStart? receipt = null;
        _pending = true;
        RefreshWriteControls();
        try
        {
            var detail = await RunOwnedWriteAsync(async ct =>
            {
                receipt = await MetadataRefreshFlow.StartAsync(_api, Toast(), item.ContentId, "quick", LibraryId, ct);
            });
            if (CurrentOwner && detail != null) RebaseItem(detail);
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
        finally
        {
            _pending = false;
            _followingWorkspaceRefresh = receipt != null;
            if (CurrentOwner) RefreshWriteControls();
        }
        if (receipt is not { } started) return;
        try
        {
            // The accepted job belongs to the starting identity, not to this dialog.
            var result = await MetadataRefreshFlow.FollowAsync(_api, Toast(), App.Services.GetService<ItemDetailPrefetchCache>(),
                started, item.ContentId, item.Type, item.SeriesId, "quick");
            if (result == null || MetadataRefreshFollow.IsDefiniteFailure(result)) return;
            MetadataRefreshFlow.NotifyChangedItems(_api, started, result, item.ContentId, item.Type, item.SeriesId, "quick");
            if (CurrentOwner)
                await FollowPendingWritesAsync(retry: true);
        }
        catch (OperationCanceledException) when (!CurrentOwner) { }
        catch (Exception ex) { if (CurrentOwner) Toast().Error(ex); }
        finally { _followingWorkspaceRefresh = false; if (CurrentOwner) RefreshWriteControls(); }
    }

    private void ShowWorkspaceTab(string tab)
    {
        if (tab == "seasons" && _seasonsPane == null) return;
        if (_workspaceTab == "details")
            _detailSection = _sections.FirstOrDefault(pair => pair.Key != "images" && pair.Value.Visibility == Visibility.Visible).Key ?? _detailSection;
        _workspaceTab = tab;
        if (_seasonsPane != null) _seasonsPane.Visibility = tab == "seasons" ? Visibility.Visible : Visibility.Collapsed;
        if (tab == "seasons") _ = EnsureSeasonsAsync();
        else ShowSection(tab == "artwork" ? "images" : _detailSection);
        if (tab == "artwork") _ = LoadArtworkSeasonsAsync();
        foreach (var button in _workspaceTabs!.Children.OfType<Button>())
        {
            var selected = Equals(button.Tag, tab);
            button.BorderBrush = Brush("AccentMarkBrush");
            button.BorderThickness = selected ? new Thickness(0, 0, 0, 2) : new Thickness(0);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? AppStrings.Get("web.item.images.selected", fallback: "Selected") : "");
        }
        UpdateWorkspaceFooter();
        Reflow();
        _workspaceHost?.Reflow();
    }

    private void UpdateWorkspaceFooter()
    {
        if (_embedded)
        {
            _workspaceHost?.UpdateWorkspaceFooter();
            return;
        }
        if (!UsesWorkspace)
        {
            IsPrimaryButtonEnabled = CurrentOwner && !WritePending;
            PrimaryButtonText = AppStrings.Get(WritePending ? "web.item.dialog.saving" : "web.item.editMetadata.saveChanges");
            return;
        }
        var editor = ActiveEditor;
        var pending = editor?.WritePending == true;
        var artwork = editor?._workspaceTab == "artwork";
        var hasDraft = ActiveDraft;
        PrimaryButtonText = hasDraft
            ? pending ? AppStrings.Get("web.item.dialog.saving") : artwork ? editor!._artworkApplyText ?? "" : AppStrings.Get("web.item.editMetadata.saveChanges")
            : "";
        CloseButtonText = hasDraft ? AppStrings.Get("web.shell.unsavedChanges.discard", fallback: "Discard") : AppStrings.Get("common.done", fallback: "Done");
        IsPrimaryButtonEnabled = hasDraft && !pending && editor?.CurrentOwner == true;
        if (_workspaceRefresh != null) _workspaceRefresh.IsEnabled = CurrentOwner && !WritePending && !_followingWorkspaceRefresh;
    }

    private void DiscardActiveDraft(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!UsesWorkspace || !ActiveDraft || ActiveEditor is not { } editor) return;
        args.Cancel = true;
        if (editor.WritePending) return;
        if (editor._workspaceTab == "artwork") editor._discardArtworkDraft?.Invoke();
        else
        {
            foreach (var tags in editor._tagInputs.Values) tags.DiscardPending();
            editor._state.DiscardChanges();
            editor.RebaseItem(editor._item);
        }
        UpdateWorkspaceFooter();
    }

    private void GuardWorkspaceClose(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!UsesWorkspace || !CurrentOwner || _allowClose
            || (!HasDraft && _inlineSeasonPicker?.HasDraft != true && !_seasonEditors.Values.Any(editor => editor.HasDraft))) return;
        args.Cancel = true;
        var anchor = _header.Children.OfType<Grid>().FirstOrDefault() ?? _header;
        DispatcherQueue.TryEnqueue(() => ConfirmDiscard(anchor, () => { _allowClose = true; Hide(); }));
    }

    private void ConfirmDiscard(FrameworkElement anchor, Action discard)
    {
        var content = new StackPanel { Spacing = 12, MaxWidth = 320 };
        content.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("web.shell.unsavedChanges.title", fallback: "Discard unsaved changes?"),
            FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("web.shell.unsavedChanges.description", fallback: "This page has edits that were never saved. Leaving now throws them away."),
            TextWrapping = TextWrapping.Wrap,
        });
        var cancel = WorkspaceButton("common.cancel", "Cancel", "cancel");
        var confirm = WorkspaceButton("web.shell.unsavedChanges.discard", "Discard", "discard");
        confirm.Style = (Style)Application.Current.Resources["DestructiveButtonStyle"];
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, confirm } });
        var flyout = new Flyout { Content = content };
        cancel.Click += (_, _) => flyout.Hide();
        confirm.Click += (_, _) => { flyout.Hide(); if (CurrentOwner) discard(); };
        flyout.ShowAt(anchor);
    }
}
