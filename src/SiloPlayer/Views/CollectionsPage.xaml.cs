using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SiloPlayer.Views;

public sealed partial class CollectionsPage : Page
{
    private const string CollectionDragPrefix = "collection:";
    private const string GroupDragPrefix = "group:";
    public CollectionsViewModel ViewModel { get; }
    private SiloPlayer.Controls.NewCollectionDialog? _creationDialog;
    private bool _openTemplatesOnLoad;
    private bool _returnAfterTemplates;
    private bool _collectionBuildQueued;
    private int _collectionColumnCount;
    private int _serverCardSizeClass;
    private long _collectionsPageGeneration;
    private bool _libraryRefreshQueued;
    private bool _libraryRefreshPending;
    private SiloPlayer.Core.Api.CatalogApi? _libraryEvents;
    private readonly SiloApiClient _client;
    private SiloPlayer.Services.UICustomizationService? _presentationEvents;

    public CollectionsPage()
    {
        ViewModel = App.Services.GetRequiredService<CollectionsViewModel>();
        _client = App.Services.GetRequiredService<SiloApiClient>();
        this.InitializeComponent();
        // Official #4287: Enter or Escape for an IME candidate must not add or cancel the group.
        ImeCompositionGuard.Attach(AddGroupNameBox);
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        AttachLocalization();
        ViewModel.Collections.CollectionChanged += (_, _) => QueueCollectionBuild();
        ViewModel.Groups.CollectionChanged += (_, _) => QueueCollectionBuild();
        ViewModel.ServerLibraries.CollectionChanged += (_, _) => QueueCollectionBuild();
        ViewModel.Profiles.CollectionChanged += (_, _) => QueueCollectionBuild();

        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.IsLoadingServerCollections) && ViewModel.IsLoadingServerCollections) ResetWallAdmission();
            if (args.PropertyName == nameof(ViewModel.IsEmpty))
                DispatcherQueue.TryEnqueue(UpdateEmptyState);
            else if (args.PropertyName is nameof(ViewModel.IsLoadingServerCollections) or nameof(ViewModel.IsLoading) or nameof(ViewModel.IsLoadingProfiles)
                or nameof(ViewModel.PersonalLoaded) or nameof(ViewModel.ProfilesLoaded) or nameof(ViewModel.ServerLoaded) or nameof(ViewModel.ServerCollectionsErrorMessage))
                DispatcherQueue.TryEnqueue(BuildServerCollectionRows);
            else if (args.PropertyName == nameof(ViewModel.Capabilities)) QueueCollectionBuild();
            else if (args.PropertyName == nameof(ViewModel.ServerCollectionRevision)) BuildServerCollectionRows();
            // A read the wall held back for a refresh is admitted once the refresh's own re-reads are done.
            else if (args.PropertyName == nameof(ViewModel.IsRefreshingServerCollections) && !ViewModel.IsRefreshingServerCollections) QueueWallAdmission();
        };
        SizeChanged += CollectionsPage_SizeChanged;
        CollectionsScrollViewer.ViewChanged += (_, _) => QueueWallAdmission();
        CollectionsScrollViewer.SizeChanged += (_, _) => QueueWallAdmission();
        CollectionsPageShell.SizeChanged += (_, _) => QueueWallAdmission();
        CollectionsLoadMore.LostFocus += (_, _) => UpdateWallLoadAction();
        Loaded += (_, _) =>
        {
            ResetWallAdmission();
            _wallActive = true;
            QueueWallAdmission();
            // Subscribe through captured instances so Unloaded can always unsubscribe, even after the app's container is gone.
            if (_libraryEvents != null) _libraryEvents.LibraryCacheInvalidated -= CollectionsLibraryInvalidated;
            _libraryEvents = App.Services.GetRequiredService<SiloPlayer.Core.Api.CatalogApi>(); _libraryEvents.LibraryCacheInvalidated += CollectionsLibraryInvalidated;
            _client.LocalizedReads.Invalidated -= CollectionsLanguageChanged;
            _client.LocalizedReads.Invalidated += CollectionsLanguageChanged;
            if (_presentationEvents != null) _presentationEvents.Changed -= PosterSizeChanged;
            _presentationEvents = App.Services.GetService<SiloPlayer.Services.UICustomizationService>(); if (_presentationEvents != null) _presentationEvents.Changed += PosterSizeChanged;
        };
        Unloaded += (_, _) =>
        {
            _wallActive = false;
            ResetWallAdmission();
            if (_libraryEvents != null) _libraryEvents.LibraryCacheInvalidated -= CollectionsLibraryInvalidated; _libraryEvents = null;
            _client.LocalizedReads.Invalidated -= CollectionsLanguageChanged;
            if (_presentationEvents != null) _presentationEvents.Changed -= PosterSizeChanged; _presentationEvents = null;
            ++_collectionsPageGeneration; _libraryRefreshPending = _libraryRefreshQueued = false;
        };
    }

    private void CollectionsLanguageChanged(long language)
    {
        var context = _client.CaptureContext(); var visit = _collectionsPageGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || !_wallActive || visit != _collectionsPageGeneration
                || language != _client.LocalizedReads.Generation || !_client.IsCurrentContext(context)) return;
            ResetWallAdmission();
            _ = ViewModel.RefreshLocalizedCollectionsAsync();
        });
    }

    private void CollectionsLibraryInvalidated()
    {
        var client = _client;
        var context = client.CaptureContext(); var generation = _collectionsPageGeneration;
        bool Current() => IsLoaded && generation == _collectionsPageGeneration && client.IsCurrentContext(context);
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (!Current()) return;
            ResetWallAdmission();
            _libraryRefreshPending = true;
            if (_libraryRefreshQueued) return;
            _libraryRefreshQueued = true;
            try
            {
                while (Current() && _libraryRefreshPending)
                {
                    _libraryRefreshPending = false;
                    // Let an earlier page read finish, then perform the invalidated
                    // read. The view model's concurrent-load guard would drop it.
                    while (Current() && ViewModel.LoadCollectionsCommand.IsRunning) await Task.Delay(20);
                    if (Current()) await ViewModel.LoadCollectionsCommand.ExecuteAsync(null);
                }
            }
            finally { if (generation == _collectionsPageGeneration) _libraryRefreshQueued = false; }
        });
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.LoadCollectionsCommand.ExecuteAsync(null);
        BuildCollectionCards();
        if (_openTemplatesOnLoad)
        {
            _openTemplatesOnLoad = false;
            var opened = await OpenNewCollectionPickerAsync();
            if (_returnAfterTemplates && !opened)
                App.Services.GetRequiredService<NavigationService>().GoBack();
        }
    }

    private void QueueCollectionBuild()
    {
        if (_collectionBuildQueued) return;
        _collectionBuildQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _collectionBuildQueued = false;
            BuildCollectionCards();
        });
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ResetWallAdmission();
        _wallActive = true;
        // A fresh visit starts at All (the WebUI link carries no filter); returning keeps the viewer's choice.
        if (e.NavigationMode == Microsoft.UI.Xaml.Navigation.NavigationMode.New) _requestedShow = null;
        if (e.Parameter is CollectionsNavigationArgs args)
        {
            _openTemplatesOnLoad = args.OpenTemplates;
            _returnAfterTemplates = args.ReturnAfterTemplates;
            // The wall's Show filter travels with the navigation (the WebUI keeps it in the URL).
            if (args.Show != null || args.LibraryId != null)
            {
                _requestedShow = args.LibraryId is { } library ? SiloPlayer.Core.Services.CollectionsWall.Library(library) : args.Show;
                if (IsLoaded) QueueCollectionBuild();
            }
        }
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = Visibility.Collapsed;
    }

    private async void CreateCollection_Click(object sender, RoutedEventArgs e)
    {
        await OpenNewCollectionPickerAsync();
    }

    private async Task<bool> OpenNewCollectionPickerAsync()
    {
        if (_creationDialog != null || XamlRoot == null) return false;
        var dialog = new SiloPlayer.Controls.NewCollectionDialog(
            App.Services.GetRequiredService<SiloPlayer.Core.Api.CollectionsApi>(), App.Services.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>()) { XamlRoot = XamlRoot };
        _creationDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { _creationDialog = null; }
        var nav = App.Services.GetRequiredService<NavigationService>();
        if (dialog.SelectedKind == "manual") nav.Navigate<CollectionEditorPage>();
        else if (dialog.SelectedKind == "smart") nav.Navigate<CollectionEditorPage>(new CollectionEditorNavigationArgs("smart"));
        else if (dialog.SelectedKind == "synced") nav.Navigate<CollectionEditorPage>(new CollectionEditorNavigationArgs("synced"));
        return dialog.SelectedKind != null;
    }

    private async void BrowseTemplates_Click(object sender, RoutedEventArgs e)
    {
        await OpenNewCollectionPickerAsync();
    }

    private void CollectionsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 1024;
        CollectionsHeaderActions.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CreateCollectionDock.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        var gutter = e.NewSize.Width < 640 ? 16 : e.NewSize.Width < 1024 ? 24 : 40;
        var top = e.NewSize.Width < 640 ? 32 : e.NewSize.Width < 1024 ? 40 : 56;
        // Full width: the wall's own column count, not a capped shell, decides the poster size.
        CollectionsPageShell.Padding = new Thickness(gutter, top, gutter, compact ? 110 : 40);
        CollectionsTitle.FontSize = Math.Clamp(e.NewSize.Width * .04, 32, 48); CollectionsTitle.LineHeight = CollectionsTitle.FontSize * .95; CollectionsTitle.CharacterSpacing = -50;
        CollectionsSubtitle.FontSize = e.NewSize.Width < 640 ? 14 : 16; CollectionsSubtitle.LineHeight = e.NewSize.Width < 640 ? 20 : 24;
        BuildCollectionSkeletons();
        CollectionsHeaderGrid.ColumnDefinitions[1].Width = compact
            ? new GridLength(0)
            : GridLength.Auto;
        Grid.SetRow(CollectionsHeaderActions, compact ? 1 : 0);
        Grid.SetColumn(CollectionsHeaderActions, compact ? 0 : 1);
        Grid.SetColumnSpan(CollectionsHeaderActions, compact ? 2 : 1);
        CollectionsHeaderActions.HorizontalAlignment = compact
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;

        var columnCount = PosterColumnCount;
        var serverCardSizeClass = e.NewSize.Width >= 1024 ? 2 : e.NewSize.Width >= 640 ? 1 : 0;
        if (_collectionColumnCount != columnCount || _serverCardSizeClass != serverCardSizeClass)
        {
            _collectionColumnCount = columnCount;
            _serverCardSizeClass = serverCardSizeClass;
            QueueCollectionBuild();
        }
    }

    private void PosterSizeChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        BuildCollectionSkeletons();
        QueueCollectionBuild();
    });

    /// <summary>Rebuilds the one poster wall: Show pills, the empty line, then your, shared and server cards.</summary>
    private void BuildCollectionCards() => BuildWall();

    private void ConfigureCollectionDrag(Border card, Collection collection)
    {
        card.CanDrag = true;
        card.AllowDrop = true;
        card.DragStarting += (sender, args) =>
        {
            _ = ViewModel.BeginCollectionDragAsync();
            args.Data.RequestedOperation = DataPackageOperation.Move;
            args.Data.SetText($"{CollectionDragPrefix}{collection.Id}");
        };
        card.DragOver += (_, args) => args.AcceptedOperation = DataPackageOperation.Move;
        card.Drop += async (_, args) =>
        {
            if (!args.DataView.Contains(StandardDataFormats.Text)) return;
            args.Handled = true;
            var payload = await args.DataView.GetTextAsync();
            if (!payload.StartsWith(CollectionDragPrefix, StringComparison.Ordinal)) return;

            var sourceId = payload[CollectionDragPrefix.Length..];
            await ViewModel.DropCollectionAsync(sourceId, collection.Id, collection.GroupId);
        };
    }

    private static void NavigateToCollectionEditor(Collection collection)
    {
        var nav = App.Services.GetRequiredService<NavigationService>();
        nav.Navigate<CollectionEditorPage>(new CollectionEditorNavigationArgs { CollectionId = collection.Id, PosterUrl = collection.PosterUrl, PosterIsCollage = collection.PosterIsCollage });
    }

    private UIElement BuildCollectionGroupSection(CollectionGroup? group, string title, IReadOnlyList<Collection> items)
    {
        var section = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 0, 28), Tag = group };
        AutomationProperties.SetName(section, title);
        section.AllowDrop = true;
        section.DragOver += (_, args) => args.AcceptedOperation = DataPackageOperation.Move;
        section.Drop += async (_, args) =>
        {
            if (!args.DataView.Contains(StandardDataFormats.Text)) return;
            args.Handled = true;
            var payload = await args.DataView.GetTextAsync();
            if (payload.StartsWith(CollectionDragPrefix, StringComparison.Ordinal))
            {
                var source = ViewModel.Collections.FirstOrDefault(collection => collection.Id == payload[CollectionDragPrefix.Length..]);
                if (source != null && PersonalCollectionOwnership.IsOwn(source, App.Services.GetRequiredService<AuthService>().SelectedProfileId)
                    && source.GroupId != group?.Id)
                    await ViewModel.MoveCollectionToGroupAsync(source, group?.Id);
            }
            else if (group != null && payload.StartsWith(GroupDragPrefix, StringComparison.Ordinal))
            {
                await ViewModel.DropGroupAsync(payload[GroupDragPrefix.Length..], group.Id);
            }
        };
        var header = new Grid
        {
            Padding = new Thickness(0, 0, 0, 9),
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (group != null)
        {
            var groupGrip = new FontIcon
            {
                Glyph = "\uE700",
                FontSize = 14,
                Opacity = 0,
                CanDrag = true,
                Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };
            groupGrip.DragStarting += (_, args) =>
            {
                args.Data.RequestedOperation = DataPackageOperation.Move;
                args.Data.SetText($"{GroupDragPrefix}{group.Id}");
            };
            header.PointerEntered += (_, _) => groupGrip.Opacity = 1;
            header.PointerExited += (_, _) => groupGrip.Opacity = 0;
            heading.Children.Add(groupGrip);
        }
        var headingTitle = new TextBlock
        {
            Text = title,
            FontSize = 24,
            FontWeight = FontWeights.Light,
            Foreground = group == null
                ? (Brush)Application.Current.Resources["SecondaryTextBrush"]
                : (Brush)Application.Current.Resources["PrimaryTextBrush"]
        };
        heading.Children.Add(headingTitle);
        heading.Children.Add(new TextBlock
        {
            Text = CollectionText.Number(items.Count),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"]
        });
        header.Children.Add(heading);

        if (group != null)
        {
            var controls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Opacity = 0
            };
            var renameBox = new TextBox
            {
                Text = group.Name,
                Width = 300,
                MaxWidth = 300,
                Style = (Style)Application.Current.Resources["DarkTextBoxStyle"]
            };
            var renameEditor = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Visibility = Visibility.Collapsed
            };
            renameEditor.Children.Add(renameBox);

            void CancelRename()
            {
                renameBox.Text = group.Name;
                renameEditor.Visibility = Visibility.Collapsed;
                heading.Visibility = Visibility.Visible;
                controls.Visibility = Visibility.Visible;
            }

            async Task CommitRenameAsync()
            {
                if (!await ViewModel.RenameGroupAsync(group, renameBox.Text)) return;
                CancelRename();
            }

            // Desktop-only personal groups: the catalog has no group messages, so their names stay English.
            renameEditor.Children.Add(BuildCollectionActionButton("\uE73E", "Save group name", CommitRenameAsync));
            renameEditor.Children.Add(BuildCollectionActionButton("\uE711", CollectionText.Get("common.cancel", "Cancel"), () =>
            {
                CancelRename();
                return Task.CompletedTask;
            }));
            var renameComposition = ImeCompositionGuard.Attach(renameBox);
            renameBox.KeyDown += async (_, args) =>
            {
                if (renameComposition.ShouldIgnore(args)) return;
                if (args.Key == Windows.System.VirtualKey.Enter)
                {
                    args.Handled = true;
                    await CommitRenameAsync();
                }
                else if (args.Key == Windows.System.VirtualKey.Escape)
                {
                    args.Handled = true;
                    CancelRename();
                }
            };
            header.Children.Add(renameEditor);

            controls.Children.Add(BuildCollectionActionButton("\uE70F", "Rename group", () =>
            {
                controls.Visibility = Visibility.Collapsed;
                heading.Visibility = Visibility.Collapsed;
                renameEditor.Visibility = Visibility.Visible;
                renameBox.Focus(FocusState.Programmatic);
                renameBox.SelectAll();
                return Task.CompletedTask;
            }));
            controls.Children.Add(BuildCollectionActionButton("\uE74D", "Delete group", () => DeleteGroupAsync(group)));
            header.PointerEntered += (_, _) => controls.Opacity = 1;
            header.PointerExited += (_, _) => controls.Opacity = 0;
            controls.GotFocus += (_, _) => controls.Opacity = 1;
            Grid.SetColumn(controls, 1);
            header.Children.Add(controls);
        }
        section.Children.Add(header);

        if (items.Count == 0)
        {
            section.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 22, 16, 22),
                Child = new TextBlock
                {
                    Text = "Drop a collection here",
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = (Brush)Application.Current.Resources["TertiaryTextBrush"]
                }
            });
            return section;
        }

        section.Children.Add(BuildPosterBoard(items.Select(BuildCollectionCard).Cast<FrameworkElement>().ToArray()));
        return section;
    }

    private static Button BuildCollectionActionButton(string glyph, string tooltip, Func<Task> action)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(9),
            Content = new FontIcon { Glyph = glyph, FontSize = 13 }
        };
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await action(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private static void NavigateToLibraryCollections(ServerCollectionsLibrary library)
    {
        var libraryModel = App.MainWindowInstance?.FindLibrary(library.LibraryId)
            ?? new SiloPlayer.Core.Models.Catalog.Library
            {
                Id = library.LibraryId,
                Name = library.LibraryName
            };
        App.Services.GetRequiredService<NavigationService>()
            .Navigate<LibraryPage>(new LibraryPage.NavigationArgs(libraryModel, "Collections"));
    }

    private void AddGroup_Click(object sender, RoutedEventArgs e)
    {
        AddGroupButton.Visibility = Visibility.Collapsed;
        AddGroupEditor.Visibility = Visibility.Visible;
        AddGroupNameBox.Text = "";
        AddGroupNameBox.Focus(FocusState.Programmatic);
    }

    private async void AddGroupCommit_Click(object sender, RoutedEventArgs e)
    {
        if (!await ViewModel.CreateGroupAsync(AddGroupNameBox.Text)) return;
        CloseAddGroupEditor();
    }

    private void AddGroupCancel_Click(object sender, RoutedEventArgs e) => CloseAddGroupEditor();

    private async void AddGroupNameBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (ImeCompositionGuard.Attach(AddGroupNameBox).ShouldIgnore(e)) return;
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            if (await ViewModel.CreateGroupAsync(AddGroupNameBox.Text))
                CloseAddGroupEditor();
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            CloseAddGroupEditor();
        }
    }

    private void CloseAddGroupEditor()
    {
        AddGroupNameBox.Text = "";
        AddGroupEditor.Visibility = Visibility.Collapsed;
        BuildWall();
    }

    private async Task DeleteGroupAsync(CollectionGroup group)
    {
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = $"Delete group \"{group.Name}\"? Its collections will move to Ungrouped.",
            TextWrapping = TextWrapping.Wrap
        });
        var error = new TextBlock
        {
            Foreground = (Brush)Application.Current.Resources["ErrorBrush"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        content.Children.Add(error);
        var dialog = new ContentDialog
        {
            Title = "Delete group",
            Content = content,
            PrimaryButtonText = "Delete",
            PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"],
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        CollectionText.Dialog(dialog, () =>
        {
            if (dialog.IsPrimaryButtonEnabled) dialog.PrimaryButtonText = CollectionText.Get("web.collections.deleteDialog.delete", "Delete");
            dialog.CloseButtonText = CollectionText.Get("common.cancel", "Cancel");
        });
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                dialog.PrimaryButtonText = "Deleting...";
                error.Visibility = Visibility.Collapsed;
                if (await ViewModel.DeleteGroupAsync(group))
                {
                    args.Cancel = false;
                    return;
                }

                error.Text = ViewModel.ErrorMessage ?? "The group could not be deleted.";
                error.Visibility = Visibility.Visible;
            }
            finally
            {
                dialog.PrimaryButtonText = CollectionText.Get("web.collections.deleteDialog.delete", "Delete");
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };
        await dialog.ShowAsync();
    }

    private static bool CanSyncCollection(Collection collection) => CollectionHeroActions.CanSync(collection);

    private async Task ShowDeleteConfirmationAsync(Collection collection)
        => await CollectionDeleteDialog.ShowAsync(XamlRoot, collection.Name, collection.IsShared, async () =>
        {
            await ViewModel.DeleteCollectionCommand.ExecuteAsync(collection.Id);
            return ViewModel.Collections.All(candidate => candidate.Id != collection.Id)
                && ViewModel.GetServerCollectionCards().All(card => card.Collection.Id != collection.Id)
                ? null : ViewModel.ErrorMessage ?? "The collection could not be deleted.";
        });
}

/// <summary>Show is the wall's filter ("all", "mine", "shared", "server"); LibraryId picks one library's collections, as the WebUI's ?show= and ?library= do.</summary>
public sealed record CollectionsNavigationArgs(bool OpenTemplates = false, bool ReturnAfterTemplates = false, string? Show = null, int? LibraryId = null);
