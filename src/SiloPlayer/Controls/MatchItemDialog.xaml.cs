using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.MediaMaintenance;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Core.Localization;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

public sealed partial class MatchItemDialog : ContentDialog
{
    private readonly MediaMaintenanceApi _maintenanceApi;
    private readonly string _itemId;
    private readonly string _itemType;
    private readonly string? _seriesId;
    private readonly SiloApiClient _client;
    private readonly AuthService _auth;
    private readonly ApiRequestContext _context;
    private readonly long _session;
    private readonly string? _userId;
    private readonly bool _inventory;
    private readonly ItemLibraryScopePicker _scope;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenRegistration _navigationRegistration;
    private ItemLibraryScope.Scope _candidateScope;
    private int _searchRevision;
    private volatile bool _authorityRetired;
    private readonly List<ProviderIdInput> _providerIdInputs = [];
    private readonly List<Action> _candidateLocaleRefreshers = [];
    private MatchCandidate? _selectedCandidate;
    private bool _searching;
    private bool _applying;
    private bool _applyUnconfirmed;
    private readonly TaskCompletionSource _initialScope = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _hintsTask = Task.CompletedTask;
    private ItemLibraryScope.Scope? _hintsScope;
    private int _hintsRevision;
    private bool _hintsPending = true, _seedingHints;
    private readonly HashSet<TextBox> _editedHintFields = [];
    private readonly Dictionary<TextBox, string> _hintValues = [];
    private readonly string _fallbackTitle, _fallbackYear;

    public MatchCandidate? SelectedCandidate => _selectedCandidate;
    public bool HasAppliedMatch { get; private set; }
    public string? AppliedContentId { get; private set; }

    public MatchItemDialog(string itemId)
        : this(itemId, "", null, "movie", null, null, null)
    {
    }

    public MatchItemDialog(
        string itemId,
        string title,
        int? year,
        string itemType,
        int? libraryId,
        IList<FileVersion>? versions,
        IList<string>? folderPaths,
        string? seriesId = null)
    {
        _maintenanceApi = App.Services.GetRequiredService<MediaMaintenanceApi>();
        _itemId = itemId; _seriesId = seriesId;
        _fallbackTitle = title; _fallbackYear = year is > 0 ? year.Value.ToString() : "";
        _itemType = string.IsNullOrWhiteSpace(itemType) ? "item" : itemType.Trim().ToLowerInvariant();
        _client = App.Services.GetRequiredService<SiloApiClient>();
        _auth = App.Services.GetRequiredService<AuthService>();
        _context = _client.CaptureContext(); _session = _auth.SessionGeneration; _userId = _auth.CurrentUser?.Id;
        _inventory = AuthorizationPolicy.IsActingAdmin(_auth);
        this.InitializeComponent();
        _scope = new(_client, _context, itemId, libraryId, split: false, inventory: _inventory, () => CanAct, _lifetime.Token);
        LibraryScopeHost.Content = _scope; LibraryScopeHost.Visibility = _inventory ? Visibility.Visible : Visibility.Collapsed; _scope.Changed += RetireCandidates;
        SearchButton.IsEnabled = false;
        EditorDialogPresentation.Configure(this, 512, new Thickness(24));
        SiloPlayer.Services.AppLocalization.Register(this, () =>
        {
            foreach (var refresh in _candidateLocaleRefreshers) refresh();
        });
        var heading = new Grid();
        heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.Children.Add(MediaItemCardActions.Localize(new TextBlock { Text = AppStrings.Get("web.item.dialog.matchItemTitle", fallback: "Match Item"), FontSize = 18, FontWeight = FontWeights.SemiBold,
            LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight }, text: "web.item.dialog.matchItemTitle"));
        var close = EditorDialogPresentation.CornerClose(this);
        close.Width = close.Height = 16; close.Padding = new Thickness(0); close.Margin = new Thickness(0, -8, -8, 0); close.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(close, 1); heading.Children.Add(close); Title = heading;
        SearchIcon.Visibility = Visibility.Collapsed;
        ((StackPanel)SearchButton.Content).Children.Insert(0, WebUiIcon.Create("search", 16, (Brush)Application.Current.Resources["AccentForegroundBrush"]));
        foreach (var box in new[] { TitleBox, YearBox, ImdbIdBox, TmdbIdBox, TvdbIdBox, GenericTitleBox, GenericYearBox })
        {
            ConfigureInput(box);
            // Official #4287: Enter confirming an IME candidate must not start a match search.
            ImeCompositionGuard.Attach(box);
        }
        Opened += async (_, _) =>
        {
            _auth.UserChanged += AuthorityChanged; _auth.LoggedOut += AuthorityChanged;
            EditorDialogPresentation.PlaceCornerClose(this, heading, close); UpdateViewport(); if (XamlRoot != null) XamlRoot.Changed += RootChanged;
            try { await _scope.RefreshAsync(); } catch (OperationCanceledException) { } catch (Exception ex) { EmptyText.Text = ex.DisplayMessage(); EmptyText.Visibility = Visibility.Visible; }
            StartHints();
            _initialScope.TrySetResult();
            UpdateCommands();
        };
        Closing += (_, args) => { if (_applying) args.Cancel = true; };
        Closed += (_, _) => { _lifetime.Cancel(); _navigationRegistration.Dispose(); _auth.UserChanged -= AuthorityChanged; _auth.LoggedOut -= AuthorityChanged; if (XamlRoot != null) XamlRoot.Changed -= RootChanged; };
        SizeChanged += (_, _) => UpdateViewport();

        CurrentTitleText.Text = string.IsNullOrWhiteSpace(title) ? "Untitled" : title;
        CurrentYearText.Text = year is > 0 ? $"({year})" : "";
        CurrentTypeText.Text = ItemTypeLabels.Label(_itemType); // official e2037e02d: shown in the interface language; _itemType still drives the logic

        var yearText = year is > 0 ? year.Value.ToString() : "";
        if (IsVideoMatchType(_itemType))
        {
            VideoSearchFields.Visibility = Visibility.Visible;
            GenericSearchFields.Visibility = Visibility.Collapsed;
            TitleBox.Text = title;
            YearBox.Text = yearText;
        }
        else
        {
            VideoSearchFields.Visibility = Visibility.Collapsed;
            GenericSearchFields.Visibility = Visibility.Visible;
            GenericTitleBox.Text = title;
            GenericYearBox.Text = yearText;
            AddProviderIdRow();
        }

        foreach (var box in new[] { TitleBox, YearBox, ImdbIdBox, TmdbIdBox, TvdbIdBox, GenericTitleBox, GenericYearBox })
        {
            _hintValues[box] = box.Text;
            box.TextChanged += (_, _) => { if (!_seedingHints && box.Text != _hintValues[box]) _editedHintFields.Add(box); };
        }
        PopulateLocalMedia(versions, folderPaths, _itemType == "series");
    }

    private bool CanAct => !_authorityRetired && !_lifetime.IsCancellationRequested && _client.IsCurrentContext(_context)
        && _auth.SessionGeneration == _session && _auth.CurrentUser?.Id == _userId && AuthorizationPolicy.CanCurateMetadata(_auth)
        && (!_inventory || AuthorizationPolicy.IsActingAdmin(_auth));
    public void BindNavigation(CancellationToken token)
    {
        _navigationRegistration.Dispose();
        _navigationRegistration = token.Register(() => { _lifetime.Cancel(); DispatcherQueue.TryEnqueue(() => { RetireCandidates(); if (!_applying) Hide(); }); });
    }
    private void AuthorityChanged()
    {
        if (!CanAct) { _authorityRetired = true; _lifetime.Cancel(); }
        DispatcherQueue.TryEnqueue(() => { if (!CanAct) RetireCandidates(); UpdateCommands(); });
    }
    private void RetireCandidates()
    {
        _searchRevision++; _selectedCandidate = null; _candidateLocaleRefreshers.Clear(); ResultsPanel.Children.Clear(); ResultsSection.Visibility = Visibility.Collapsed;
        ApplyMatchButton.Visibility = ApplyMatchFooter.Visibility = Visibility.Collapsed; ApplyStatusText.Visibility = Visibility.Collapsed; StartHints(); UpdateCommands(); UpdateViewport();
    }
    private void UpdateCommands()
    {
        SearchButton.IsEnabled = CanAct && _scope.CanSearch && !_hintsPending && !_searching && !_applying && !_applyUnconfirmed;
        ApplyMatchButton.IsEnabled = CanAct && _selectedCandidate != null && _scope.IsCurrent(_candidateScope) && !_applying && !_searching && !_applyUnconfirmed;
        _scope.SetEditing(CanAct && !_applying && !_applyUnconfirmed);
    }

    private void StartHints()
    {
        if (!CanAct || !_scope.CanSearch)
        {
            ++_hintsRevision; _hintsScope = null; _hintsPending = false;
            return;
        }
        var scope = _scope.State.Capture();
        if (_hintsScope == scope) return;
        // An apply moves the item's files, so hints are not asked until it has answered (official #6268).
        if (_applying) return;
        _hintsScope = scope; _hintsPending = true;
        _hintsTask = LoadHintsAsync(scope, ++_hintsRevision);
    }

    private async Task LoadHintsAsync(ItemLibraryScope.Scope scope, int revision)
    {
        ItemMatchHints? hints = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            // This item-scoped route accepts curators; the admin capability
            // endpoint does not. Old servers safely fall back on 404/405.
            hints = await _maintenanceApi.GetMatchHintsAsync(_context, _itemId, scope.LibraryId, deadline.Token);
        }
        catch (Exception) { /* Optional hints: retain current-item fallback and the viewer's input. */ }
        if (!CanAct || revision != _hintsRevision || !_scope.IsCurrent(scope)) return;
        void Suggest(TextBox box, string value)
        {
            // TextChanged can still be queued when a hint arrives. The visible
            // draft, as well as observed edits, owns this field at the merge.
            if (_editedHintFields.Contains(box)) return;
            if (box.Text != _hintValues[box]) { _editedHintFields.Add(box); return; }
            _hintValues[box] = value;
            box.Text = value;
        }
        _seedingHints = true;
        try
        {
            var hasTitle = !string.IsNullOrEmpty(hints?.Title);
            Suggest(IsVideoMatchType(_itemType) ? TitleBox : GenericTitleBox, hasTitle ? hints!.Title : _fallbackTitle);
            Suggest(IsVideoMatchType(_itemType) ? YearBox : GenericYearBox, hasTitle ? hints!.Year > 0 ? hints.Year.ToString() : "" : _fallbackYear);
            if (IsVideoMatchType(_itemType))
            {
                Suggest(ImdbIdBox, hints?.ProviderIds?.GetValueOrDefault("imdb") ?? "");
                Suggest(TmdbIdBox, hints?.ProviderIds?.GetValueOrDefault("tmdb") ?? "");
                Suggest(TvdbIdBox, hints?.ProviderIds?.GetValueOrDefault("tvdb") ?? "");
            }
        }
        finally { _seedingHints = false; _hintsPending = false; UpdateCommands(); }
    }

    private async void ApplyMatch_Click(object sender, RoutedEventArgs args)
    {
        if (_selectedCandidate == null || _applying || _searching || _applyUnconfirmed || !CanAct || !_scope.IsCurrent(_candidateScope))
            return;
        var selected = _selectedCandidate; var scope = _candidateScope;
        var dispatched = false;
        var rejected = false;
        ItemMatchApplyResponse? applied = null;
        _applying = true;
        ApplyMatchButton.IsEnabled = false;
        SearchButton.IsEnabled = false;
        ApplyMatchButton.Content = AppStrings.Get("web.item.dialog.applying", fallback: "Applying...");
        ApplyStatusText.Text = "Applying match…";
        ApplyStatusText.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        ApplyStatusText.Visibility = Visibility.Visible;
        try
        {
            UpdateCommands();
            await _scope.RefreshAsync();
            if (!CanAct) return;
            if (!_scope.IsCurrent(scope))
            {
                ApplyStatusText.Text = "Item files changed. Search again and apply the match.";
                ApplyStatusText.Visibility = Visibility.Visible;
                return;
            }
            if (_selectedCandidate != selected) return;
            // Once dispatched this non-idempotent write must finish independently
            // of the launching surface; only its UI effects belong to the lifetime.
            dispatched = true;
            applied = await _maintenanceApi.ApplyMatchAsync(_context, _itemId, new ItemMatchApplyRequest
            {
                ProviderIds = selected.ProviderIds,
                LibraryId = scope.LibraryId,
            }, CancellationToken.None);
            InvalidateAppliedMatch(applied);
            if (!CanAct || !_scope.IsCurrent(scope) || _selectedCandidate != selected) return;
            AppliedContentId = string.IsNullOrWhiteSpace(applied.ContentId) ? _itemId : applied.ContentId;
            HasAppliedMatch = true;
            App.Services.GetService<SiloPlayer.Services.ToastService>()?.Success("Match applied");
            _applying = false; Hide();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !dispatched) { }
        catch (Exception ex)
        {
            // A definite rejection did not commit a replacement. Keep retry and
            // unrelated prefetched details available, even if the owner departed.
            rejected = dispatched && ex is ApiException { StatusCode: >= 400 and < 500 };
            if (rejected) App.Services.GetService<ItemDetailPrefetchCache>()?.Invalidate(_itemId);
            // A failed inventory read makes the picker unavailable and retires
            // candidates, but only a changed inventory snapshot is scope drift.
            if (!CanAct || !_scope.State.IsCurrent(scope)) return;
            ApplyStatusText.Text = dispatched && !rejected
                ? $"Match could not be applied or confirmed: {ex.DisplayMessage()} Reload the item before trying again."
                : $"Match could not be applied: {ex.DisplayMessage()}";
            ApplyStatusText.Foreground = (Brush)Application.Current.Resources["ErrorBrush"];
            ApplyStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (dispatched && applied == null && !rejected)
            {
                // A lost response may conceal a committed non-idempotent write.
                // Do not arm another attempt in this dialog.
                _applyUnconfirmed = true;
                InvalidateAppliedMatch(null);
            }
            _applying = false;
            // Ask for any hints held back while a dialog that stays open was applying.
            if (!HasAppliedMatch && !_applyUnconfirmed) StartHints();
            ApplyMatchButton.Content = AppStrings.Get("web.item.match.applyMatch", fallback: "Apply Match"); UpdateCommands();
            if (_lifetime.IsCancellationRequested) Hide();
        }
    }

    private void InvalidateAppliedMatch(ItemMatchApplyResponse? applied)
    {
        var cache = App.Services.GetService<ItemDetailPrefetchCache>();
        if (applied == null)
            // A timeout or retired API context can hide a committed replacement ID.
            cache?.Clear();
        else
        {
            cache?.Invalidate(_itemId);
            cache?.Invalidate(applied.ContentId);
        }
        // Shared invalidation is independent of navigation/permissions, but a
        // departed account/profile must never refresh another owner's surfaces.
        if (!_client.IsCurrentContext(_context) || _auth.SessionGeneration != _session || _auth.CurrentUser?.Id != _userId) return;
        WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(
            MediaSurfaceChangeKind.ItemMetadataRefreshed, _itemId, _seriesId, context: _context));
        // A series match can answer with another item, which gained these files (official #6268).
        if (_itemType == "series" && applied?.ContentId is { Length: > 0 } movedTo && movedTo != _itemId)
            WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(
                MediaSurfaceChangeKind.ItemMetadataRefreshed, movedTo, context: _context));
        if (applied == null)
            App.Services.GetService<SiloPlayer.Services.ToastService>()?.Warning("Match outcome could not be confirmed. Reload the item before trying again.");
    }

    private void UpdateViewport()
    {
        MatchBody.Width = Math.Max(0, Math.Min(462, (XamlRoot?.Size.Width ?? 960) - 50));
        if (Title is Grid heading) heading.Width = MatchBody.Width;
        var maxHeight = (XamlRoot?.Size.Height ?? 900) * .85;
        Resources["ContentDialogMaxHeight"] = maxHeight;
        var footerHeight = ApplyMatchButton.Visibility == Visibility.Visible ? 69 : 0;
        MatchBody.RowSpacing = footerHeight > 0 ? 16 : 0;
        MatchScroller.MaxHeight = Math.Max(60, maxHeight - 84 - footerHeight);
        MatchBody.MaxHeight = Math.Max(60, maxHeight - 84);
        var shell = EditorDialogPresentation.Descendants<Border>(this).FirstOrDefault(border => border.Name == "BackgroundElement");
        if (shell != null) shell.MaxHeight = maxHeight;
    }
    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateViewport();
    private static void ConfigureInput(TextBox box)
    {
        box.FontSize = 14; box.MinHeight = 36; box.Padding = new Thickness(12, 4, 12, 4);
        box.Resources["TextBoxTopHeaderMargin"] = new Thickness(0);
        if (box.Header is string caption)
        {
            var key = Localized.GetHeader(box);
            Localized.SetHeader(box, null);
            var header = new TextBlock { Text = caption, FontSize = 14, FontWeight = FontWeights.Medium,
                LineHeight = 14, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            if (key != null) Localized.SetText(header, key);
            box.Header = header;
        }
        foreach (var state in new[] { "", "PointerOver", "Focused" })
        {
            box.Resources["TextControlBackground" + state] = (Brush)Application.Current.Resources["AppBackgroundBrush"];
            box.Resources["TextControlBorderBrush" + state] = (Brush)Application.Current.Resources[state == "Focused" ? "AccentMarkBrush" : "BorderBrush"];
        }
    }

    /// <summary>
    /// Extended constructor that also displays the item's on-disk locations
    /// (mirrors the webui MediaLocations / FolderPathsList sections that
    /// appear inside MatchItemDialog). Movies show one row per FileVersion
    /// with folder + filename; series show one row per library root path.
    /// </summary>
    public MatchItemDialog(string itemId, IList<FileVersion>? versions,
        IList<string>? folderPaths, bool isSeries)
        : this(itemId, "", null, isSeries ? "series" : "movie", null, versions, folderPaths)
    {
    }

    private static bool IsVideoMatchType(string type) => type.Trim().ToLowerInvariant() is
        "movie" or "movies" or "series" or "show" or "shows" or "tv" or
        "season" or "seasons" or "episode" or "episodes";

    private void PopulateLocalMedia(IList<FileVersion>? versions,
        IList<string>? folderPaths, bool isSeries)
    {
        LocalMediaPanel.Children.Clear();

        if (isSeries)
        {
            if (folderPaths == null || folderPaths.Count == 0)
            {
                LocalMediaSection.Visibility = Visibility.Visible;
                LocalMediaEmpty.Text = AppStrings.Get("web.item.match.noFolderPaths", fallback: "No folder paths are available for this item.");
                LocalMediaEmpty.Visibility = Visibility.Visible;
                return;
            }
            var rootPath = ComputeRootPath(folderPaths);
            var folders = new StackPanel();
            if (!string.IsNullOrWhiteSpace(rootPath))
                folders.Children.Add(BuildRootPathRow(rootPath));
            foreach (var path in folderPaths)
                folders.Children.Add(new Border
                {
                    BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                    BorderThickness = new Thickness(0, folders.Children.Count > 0 ? 1 : 0, 0, 0),
                    Child = BuildFolderRow(path),
                });
            LocalMediaPanel.Children.Add(new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                Background = (Brush)Application.Current.Resources["AppBackgroundBrush"],
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = folders,
            });
            LocalMediaSection.Visibility = Visibility.Visible;
            return;
        }

        if (versions == null || versions.Count == 0)
        {
            LocalMediaSection.Visibility = Visibility.Visible;
            LocalMediaEmpty.Text = AppStrings.Get("web.item.match.noFilePaths", fallback: "No file paths are available for this item.");
            LocalMediaEmpty.Visibility = Visibility.Visible;
            return;
        }

        int shown = 0;
        foreach (var v in versions.OrderByDescending(VersionSortKey))
        {
            if (string.IsNullOrWhiteSpace(v.FilePath)) continue;
            LocalMediaPanel.Children.Add(BuildVersionRow(v));
            shown++;
        }

        if (shown == 0)
        {
            LocalMediaEmpty.Text = AppStrings.Get("web.item.match.noFilePaths", fallback: "No file paths are available for this item.");
            LocalMediaEmpty.Visibility = Visibility.Visible;
        }
        LocalMediaSection.Visibility = Visibility.Visible;
    }

    /// <summary>Resolution + HDR score for sorting versions high-to-low.</summary>
    private static int VersionSortKey(FileVersion v)
    {
        int res = v.Resolution switch
        {
            "2160p" => 4000,
            "1080p" => 3000,
            "720p" => 2000,
            "480p" => 1000,
            _ => 0,
        };
        return res + (v.Hdr ? 1 : 0);
    }

    private static (string folderName, string folderPath, string fileName) SplitPath(
        string? filePath, string? fallbackName)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return ("", "", fallbackName?.Trim() ?? "");

        int lastSlash = Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\'));
        if (lastSlash < 0)
            return ("", "", filePath);

        string folderPath = filePath.Substring(0, lastSlash);
        string fileName = filePath.Substring(lastSlash + 1);
        if (string.IsNullOrEmpty(fileName))
            fileName = fallbackName?.Trim() ?? AppStrings.Get("web.item.locations.unknownFile", fallback: "Unknown file");

        var segs = folderPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        string folderName = segs.Length > 0 ? segs[^1] : folderPath;
        return (folderName, folderPath, fileName);
    }

    private static string BuildVersionLabel(FileVersion v)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(v.Resolution)) parts.Add(v.Resolution);
        if (v.Hdr) parts.Add("HDR");
        if (!string.IsNullOrEmpty(v.CodecVideo)) parts.Add(v.CodecVideo.ToUpperInvariant());
        if (!string.IsNullOrEmpty(v.CodecAudio)) parts.Add(v.CodecAudio.ToUpperInvariant());
        return parts.Count > 0 ? string.Join(" · ", parts) : $"Version {v.FileId}";
    }

    private FrameworkElement BuildVersionRow(FileVersion v)
    {
        var border = new Border
        {
            Background = (SolidColorBrush)Application.Current.Resources["AppBackgroundBrush"],
            BorderBrush = (SolidColorBrush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 8, 8),
        };

        var root = new Grid { ColumnSpacing = 8 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 6 };
        info.Children.Add(new TextBlock
        {
            Text = BuildVersionLabel(v),
            FontSize = 14,
            Height = 20, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.Medium,
            Foreground = (SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"],
        });

        var (folderName, folderPath, fileName) = SplitPath(v.FilePath, v.FileName);

        var pathRow = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Consolas"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        if (!string.IsNullOrEmpty(folderName))
        {
            pathRow.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = $"{folderName}/",
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
            });
        }
        pathRow.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
                Text = " " + fileName,
            Foreground = (SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"],
        });
        ToolTipService.SetToolTip(pathRow, string.IsNullOrEmpty(folderPath) ? fileName : $"{folderPath}\\{fileName}");
        info.Children.Add(pathRow);

        Grid.SetColumn(info, 0);
        root.Children.Add(info);

        if (!string.IsNullOrEmpty(folderPath))
        {
            var copyBtn = new Button
            {
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0), Width = 28, Height = 28, MinHeight = 0, MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Top,
                Content = WebUiIcon.Create("copy", 12, (Brush)Application.Current.Resources["SecondaryTextBrush"]),
            };
            AutomationProperties.SetName(copyBtn, "Copy full folder path for " + fileName);
            ToolTipService.SetToolTip(copyBtn, "Copy folder path");
            copyBtn.Click += (_, _) => CopyToClipboard(folderPath, AppStrings.Get("web.item.dialog.copiedFolderPath", fallback: "Copied folder path"));
            Grid.SetColumn(copyBtn, 1);
            root.Children.Add(copyBtn);
        }

        border.Child = root;
        return border;
    }

    private FrameworkElement BuildFolderRow(string path, bool isRootPath = false)
    {
        var border = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
        };

        var root = new Grid { ColumnSpacing = 8 };
        if (!isRootPath) root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (!isRootPath) root.Children.Add(WebUiIcon.Create("folder", 14, (Brush)Application.Current.Resources["SecondaryTextBrush"]));

        var text = new TextBlock
        {
            Text = isRootPath ? path : path.TrimEnd('/', '\\').Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path,
            FontSize = 12,
            FontFamily = new FontFamily("Consolas"),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = isRootPath ? FontWeights.Normal : FontWeights.Medium,
            Foreground = (Brush)Application.Current.Resources[isRootPath ? "SecondaryTextBrush" : "PrimaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(text, path);
        Grid.SetColumn(text, isRootPath ? 0 : 1);
        root.Children.Add(text);

        var copyBtn = new Button
        {
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Width = 24, Height = 24, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), Opacity = isRootPath ? 1 : 0,
            Content = WebUiIcon.Create("copy", 12, (Brush)Application.Current.Resources["SecondaryTextBrush"]),
        };
        AutomationProperties.SetName(copyBtn, (isRootPath ? "Copy root path " : "Copy folder path ") + path);
        if (!isRootPath)
        {
            border.PointerEntered += (_, _) => copyBtn.Opacity = 1;
            border.PointerExited += (_, _) => { if (copyBtn.FocusState == FocusState.Unfocused) copyBtn.Opacity = 0; };
            copyBtn.GotFocus += (_, _) => copyBtn.Opacity = 1;
            copyBtn.LostFocus += (_, _) => copyBtn.Opacity = 0;
        }
        ToolTipService.SetToolTip(copyBtn, isRootPath ? AppStrings.Get("web.item.match.copyRootPath", fallback: "Copy root path") : AppStrings.Get("web.item.match.copyFullPath", fallback: "Copy full path"));
        copyBtn.Click += (_, _) => CopyToClipboard(
            path,
            isRootPath ? AppStrings.Get("web.item.match.copiedRootPath", fallback: "Copied root path") : AppStrings.Get("web.item.dialog.copiedFolderPath", fallback: "Copied folder path"));
        Grid.SetColumn(copyBtn, isRootPath ? 1 : 2);
        root.Children.Add(copyBtn);

        border.Child = root;
        return border;
    }

    private FrameworkElement BuildRootPathRow(string path)
    {
        var root = new StackPanel { Spacing = 4, Margin = new Thickness(12, 8, 12, 8) };
        root.Children.Add(new TextBlock
        {
            Text = AppStrings.Uppercase(AppStrings.Get("web.item.match.rootPath", fallback: "Root path")),
            FontSize = 11,
            FontWeight = FontWeights.Medium, CharacterSpacing = 80,
            Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
        });
        var row = BuildFolderRow(path, isRootPath: true);
        if (row is Border body) body.Padding = new Thickness(0);
        root.Children.Add(row);
        return root;
    }

    private static string ComputeRootPath(IList<string> paths)
    {
        if (paths.Count == 0) return "";
        var parents = paths
            .Select(path => path.Trim().TrimEnd('/', '\\')
                .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .SkipLast(1)
                .ToArray())
            .ToList();
        if (parents.Count == 0 || parents.Any(parts => parts.Length == 0)) return "";
        var shared = 0;
        var limit = parents.Min(parts => parts.Length);
        while (shared < limit && parents.All(parts =>
                   string.Equals(parts[shared], parents[0][shared], StringComparison.Ordinal)))
            shared++;
        if (shared == 0) return "";
        var separator = paths[0].Contains('\\') ? "\\" : "/";
        var prefix = paths[0].StartsWith(separator, StringComparison.Ordinal) ? separator : "";
        return prefix + string.Join(separator, parents[0].Take(shared));
    }

    private static void CopyToClipboard(string text, string successMessage)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            App.Services.GetService<SiloPlayer.Services.ToastService>()?.Success(successMessage);
        }
        catch
        {
            App.Services.GetService<SiloPlayer.Services.ToastService>()?.Error(AppStrings.Get("web.item.dialog.copyPathFailed", fallback: "Failed to copy path"));
        }
    }

    private sealed class ProviderIdInput(Grid host, TextBox providerBox, TextBox valueBox)
    {
        public Grid Host { get; } = host;
        public TextBox ProviderBox { get; } = providerBox;
        public TextBox ValueBox { get; } = valueBox;
    }

    private void AddProviderId_Click(object sender, RoutedEventArgs e) => AddProviderIdRow();

    private void AddProviderIdRow()
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var providerBox = new TextBox
        {
            PlaceholderText = "isbn",
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
        };
        ConfigureInput(providerBox);
        ImeCompositionGuard.Attach(providerBox);
        providerBox.KeyDown += SearchField_KeyDown;
        AutomationProperties.SetName(providerBox, AppStrings.Get("web.item.match.provider", fallback: "Provider"));
        row.Children.Add(providerBox);

        var valueBox = new TextBox
        {
            PlaceholderText = "978...",
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
        };
        ConfigureInput(valueBox);
        ImeCompositionGuard.Attach(valueBox);
        valueBox.KeyDown += SearchField_KeyDown;
        AutomationProperties.SetName(valueBox, AppStrings.Get("web.item.match.providerId", fallback: "Provider ID"));
        Grid.SetColumn(valueBox, 1);
        row.Children.Add(valueBox);

        var removeButton = new Button
        {
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        AutomationProperties.SetName(removeButton, AppStrings.Get("web.item.match.removeProviderId", fallback: "Remove provider ID"));
        ToolTipService.SetToolTip(removeButton, AppStrings.Get("web.item.match.removeProviderId", fallback: "Remove provider ID"));
        Grid.SetColumn(removeButton, 2);
        row.Children.Add(removeButton);

        var input = new ProviderIdInput(row, providerBox, valueBox);
        removeButton.Click += (_, _) =>
        {
            if (_providerIdInputs.Count == 1)
            {
                providerBox.Text = "";
                valueBox.Text = "";
                return;
            }
            _providerIdInputs.Remove(input);
            ProviderIdsPanel.Children.Remove(row);
        };

        _providerIdInputs.Add(input);
        ProviderIdsPanel.Children.Add(row);
    }

    private Dictionary<string, string>? GetProviderIds()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in _providerIdInputs)
        {
            var provider = input.ProviderBox.Text.Trim().ToLowerInvariant();
            var value = input.ValueBox.Text.Trim();
            if (provider.Length > 0 && value.Length > 0)
                values[provider] = value;
        }
        return values.Count > 0 ? values : null;
    }

    private void SearchField_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is TextBox box && ImeCompositionGuard.Attach(box).ShouldIgnore(e)) return;
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            SearchFromEnter();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Enter in a search field submits the same search as the Search button, under the same disabled conditions (official #4646: the
    /// fields sit in a form whose submit handler returns while the button is disabled). While the hints load, a search runs, a match is
    /// being applied or the library scope cannot search, Enter does nothing, and is not queued to run later.
    /// </summary>
    private bool SearchFromEnter()
    {
        if (!SearchButton.IsEnabled) return false;
        _ = DoSearchAsync();
        return true;
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        await DoSearchAsync();
    }

    private async Task DoSearchAsync()
    {
        if (_searching || _applying || !CanAct) return;
        try { await _initialScope.Task.WaitAsync(_lifetime.Token); await _hintsTask; }
        catch (OperationCanceledException) { return; }
        catch (Exception) { /* Optional hints must not prevent a manual search. */ }
        if (!CanAct || _searching || _applying || _hintsPending || _applyUnconfirmed || !_scope.CanSearch) return;
        var scope = _scope.State.Capture(); var revision = ++_searchRevision;
        var isVideo = IsVideoMatchType(_itemType);
        var title = (isVideo ? TitleBox.Text : GenericTitleBox.Text).Trim();
        var yearText = (isVideo ? YearBox.Text : GenericYearBox.Text).Trim();
        var year = int.TryParse(yearText, out var parsedYear) ? parsedYear : (int?)null;
        var imdbId = isVideo ? ImdbIdBox.Text.Trim() : "";
        var tmdbId = isVideo ? TmdbIdBox.Text.Trim() : "";
        var tvdbId = isVideo ? TvdbIdBox.Text.Trim() : "";
        var providerIds = isVideo ? null : GetProviderIds();

        _searching = true;
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;
        SearchButton.IsEnabled = false;
        SearchButtonText.Text = AppStrings.Get("web.collections.manual.searching", fallback: "Searching...");
        _candidateLocaleRefreshers.Clear(); ResultsPanel.Children.Clear();
        ResultsSection.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        _selectedCandidate = null;
        ApplyMatchButton.Visibility = Visibility.Collapsed;
        ApplyMatchFooter.Visibility = Visibility.Collapsed;
        UpdateViewport();
        ApplyStatusText.Visibility = Visibility.Collapsed;

        try
        {
            await _scope.RefreshAsync();
            if (!CanAct) return;
            if (!_scope.IsCurrent(scope))
            {
                EmptyText.Text = "Item files changed. Search again and apply the match.";
                EmptyText.Visibility = Visibility.Visible;
                return;
            }
            if (revision != _searchRevision) return;
            var request = new ItemMatchSearchRequest
            {
                Title = title.Length > 0 ? title : null,
                Year = year,
                ImdbId = imdbId.Length > 0 ? imdbId : null,
                TmdbId = tmdbId.Length > 0 ? tmdbId : null,
                TvdbId = tvdbId.Length > 0 ? tvdbId : null,
                ProviderIds = providerIds,
                LibraryId = scope.LibraryId,
            };

            var response = await _maintenanceApi.SearchMatchesAsync(_context, _itemId, request, _lifetime.Token);
            await _scope.RefreshAsync();
            if (!CanAct) return;
            if (!_scope.IsCurrent(scope))
            {
                EmptyText.Text = "Item files changed. Search again and apply the match.";
                EmptyText.Visibility = Visibility.Visible;
                return;
            }
            if (revision != _searchRevision) return;
            TruncatedText.Visibility = response.Truncated ? Visibility.Visible : Visibility.Collapsed;

            if (response.Candidates.Count == 0)
            {
                EmptyText.Text = AppStrings.Get("web.item.dialog.noCandidates", fallback: "No candidates found.");
                EmptyText.Visibility = Visibility.Visible;
            }
            else
            {
                ResultsSection.Visibility = Visibility.Visible;
                foreach (var candidate in response.Candidates)
                {
                    ResultsPanel.Children.Add(BuildCandidateRow(candidate, scope, revision));
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!CanAct || revision != _searchRevision) return;
            EmptyText.Text = $"Error: {ex.DisplayMessage()}";
            EmptyText.Visibility = Visibility.Visible;
        }
        finally
        {
            _searching = false;
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            UpdateCommands();
            SearchButtonText.Text = AppStrings.Get("web.item.dialog.search", fallback: "Search");
        }
    }

    private FrameworkElement BuildCandidateRow(MatchCandidate candidate, ItemLibraryScope.Scope scope, int revision)
    {
        var matchedFallbackTitle = candidate.TitleIsFallback &&
            !string.IsNullOrWhiteSpace(candidate.MatchedTitle) &&
            !string.Equals(candidate.MatchedTitle, candidate.Title, StringComparison.Ordinal)
                ? candidate.MatchedTitle
                : null;
        var displayTitle = matchedFallbackTitle ?? candidate.Title;

        var rowBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderBrush = (SolidColorBrush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8)
        };
        AutomationProperties.SetName(rowBtn, displayTitle);

        var root = new Grid { ColumnSpacing = 12 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Poster thumbnail
        if (!string.IsNullOrEmpty(candidate.ImageUrl) &&
            Uri.TryCreate(candidate.ImageUrl, UriKind.Absolute, out var imageUri))
        {
            var poster = new Border
            {
                Width = 64, Height = 96,
                CornerRadius = new CornerRadius(6),
                Background = (SolidColorBrush)Application.Current.Resources["SurfaceRaisedBrush"]
            };
            var img = new Image
            {
                Source = new BitmapImage(imageUri) { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 64 },
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
            };
            poster.Child = img;
            ToolTipService.SetToolTip(poster, new ToolTip
            {
                Content = new Image
                {
                    Source = new BitmapImage(imageUri) { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 192 },
                    Width = 192,
                    Height = 288,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                }
            });
            Grid.SetColumn(poster, 0);
            root.Children.Add(poster);
        }
        else
        {
            var placeholder = new Border
            {
                Width = 64,
                Height = 96,
                CornerRadius = new CornerRadius(6),
                Background = (SolidColorBrush)Application.Current.Resources["SurfaceRaisedBrush"],
            };
            Grid.SetColumn(placeholder, 0);
            root.Children.Add(placeholder);
        }

        // Info
        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Top };
        info.Children.Add(new TextBlock
        {
            Text = displayTitle,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = (SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (matchedFallbackTitle != null)
        {
            info.Children.Add(CandidateLabel(new TextBlock
            {
                FontSize = 11,
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            }, "web.item.match.nativeTitle", () => candidate.Title, "title"));
        }
        else if (!string.IsNullOrWhiteSpace(candidate.OriginalTitle) &&
                 !string.Equals(candidate.OriginalTitle, candidate.Title, StringComparison.Ordinal))
        {
            info.Children.Add(CandidateLabel(new TextBlock
            {
                FontSize = 11,
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            }, "web.item.match.originalTitle", () => candidate.OriginalTitle, "title"));
        }

        if (matchedFallbackTitle == null &&
            !string.IsNullOrWhiteSpace(candidate.MatchedTitle) &&
            !string.Equals(candidate.MatchedTitle, candidate.Title, StringComparison.Ordinal) &&
            !string.Equals(candidate.MatchedTitle, candidate.OriginalTitle, StringComparison.Ordinal))
        {
            info.Children.Add(CandidateLabel(new TextBlock
            {
                FontSize = 11,
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            }, "web.item.match.matchedAlias", () => candidate.MatchedTitle, "title"));
        }

        info.Children.Add(new TextBlock
        {
            Text = candidate.Year > 0 ? candidate.Year.ToString() : "",
            FontSize = 11,
            Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
        });

        var badges = new WrapPanel
        {
            HorizontalSpacing = 5,
            VerticalSpacing = 4,
        };
        if (candidate.MatchScore.HasValue)
        {
            var scoreBadge = BuildCandidateBadge("", filled: true);
            CandidateLabel((TextBlock)scoreBadge.Child, "web.item.match.score",
                () => candidate.MatchScore.Value.ToString("F1", AppStrings.FormatCulture), "score");
            badges.Children.Add(scoreBadge);
        }
        foreach (var source in candidate.Sources)
            badges.Children.Add(BuildCandidateBadge(source, filled: false));
        if (candidate.Sources.Count > 1)
            badges.Children.Add(BuildCandidateBadge($"{candidate.Sources.Count} sources agree", filled: true));
        if (badges.Children.Count > 0)
            info.Children.Add(badges);

        if (candidate.MatchReasons.Count > 0)
        {
            info.Children.Add(new TextBlock
            {
                Text = "Match reasons: " + string.Join(", ", candidate.MatchReasons.Select(
                    reason => reason.Replace('_', ' '))),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
            });
        }

        Grid.SetColumn(info, 1);
        root.Children.Add(info);

        rowBtn.Content = root;

        var capturedCandidate = candidate;
        rowBtn.Click += async (_, _) =>
        {
            if (_applying || _searching || _applyUnconfirmed || !CanAct || revision != _searchRevision || !_scope.IsCurrent(scope)) return;
            try { await _scope.RefreshAsync(); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (CanAct && _scope.State.IsCurrent(scope))
                {
                    ApplyStatusText.Text = $"Match could not be applied: {ex.DisplayMessage()}";
                    ApplyStatusText.Foreground = (Brush)Application.Current.Resources["ErrorBrush"];
                    ApplyStatusText.Visibility = Visibility.Visible;
                }
                return;
            }
            if (_applying || _searching || _applyUnconfirmed || !CanAct || revision != _searchRevision || !_scope.IsCurrent(scope)) return;
            // Deselect all, select this one
            foreach (var child in ResultsPanel.Children)
            {
                if (child is Button btn)
                {
                    btn.Background = new SolidColorBrush(Colors.Transparent);
                    btn.BorderBrush = (SolidColorBrush)Application.Current.Resources["BorderBrush"];
                }
            }
            rowBtn.Background = (SolidColorBrush)Application.Current.Resources["AccentBackgroundBrush"];
            rowBtn.BorderBrush = (SolidColorBrush)Application.Current.Resources["AccentMarkBrush"];
            _selectedCandidate = capturedCandidate;
            _candidateScope = scope;
            ApplyStatusText.Visibility = Visibility.Collapsed;
            ApplyMatchButton.Visibility = Visibility.Visible;
            ApplyMatchFooter.Visibility = Visibility.Visible;
            UpdateCommands();
            ApplyMatchButton.Content = AppStrings.Get("web.item.match.applyMatch", fallback: "Apply Match");
            UpdateViewport();
        };

        return rowBtn;
    }

    private TextBlock CandidateLabel(TextBlock label, string key, Func<string?> value, string argument)
    {
        void Refresh() => label.Text = AppStrings.Get(key, new Dictionary<string, object?> { [argument] = value() });
        Refresh(); _candidateLocaleRefreshers.Add(Refresh);
        return label;
    }

    private static Border BuildCandidateBadge(string text, bool filled)
    {
        return new Border
        {
            Background = filled
                ? (SolidColorBrush)Application.Current.Resources["SurfaceRaisedBrush"]
                : new SolidColorBrush(Colors.Transparent),
            BorderBrush = (SolidColorBrush)Application.Current.Resources["BorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1, 6, 1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10,
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
            },
        };
    }
}
