using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// Current WebUI add-to-collection picker. It includes the user's manual
/// collections available to the active profile.
/// </summary>
public sealed partial class AddToCollectionDialog : ContentDialog
{
    private readonly string _mediaItemId;
    private readonly CollectionsApi _collectionsApi;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CollectionPick? _selected;
    private Button? _selectedButton;
    private readonly SiloApiClient _client;
    private readonly ApiIdentityContext _owner;
    private ApiRequestContext _choicesContext;
    private bool _saving;
    private Func<string>? _status;

    public event Action? ItemAdded;

    public AddToCollectionDialog(string mediaItemId, string? itemTitle)
    {
        _mediaItemId = mediaItemId;
        _collectionsApi = App.Services.GetRequiredService<CollectionsApi>();

        _client = App.Services.GetRequiredService<SiloApiClient>();
        _owner = _client.CaptureIdentityContext();
        InitializeComponent();
        SiloPlayer.Helpers.ScrollbarGutter.Reserve(CollectionsScroller); // checkboxes and badges keep clear of the scrollbar while they scroll
        DescriptionText.Text = string.IsNullOrWhiteSpace(itemTitle)
            ? "Pick a manual collection."
            : $"Pick a manual collection to add \u201c{itemTitle}\u201d to.";
        IsPrimaryButtonEnabled = false;
        // The popup can move its template while the status block is collapsed.
        // Keep the pending message attached for the whole open dialog lifetime.
        SiloPlayer.Services.AppLocalization.Register(this, RefreshStatus);
        Opened += OnOpened;
        Closed += (_, _) => _lifetimeCts.Cancel();
        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    private void RefreshStatus()
    {
        if (_status == null) return;
        StatusText.Text = _status();
        StatusText.Visibility = Visibility.Visible;
        IsPrimaryButtonEnabled = !_saving && _selected != null;
    }

    private bool EnsureCurrentOwner()
    {
        if (_lifetimeCts.IsCancellationRequested) return false;
        if (_client.IsCurrentIdentityContext(_owner)) return true;

        // Leave only a dismissible notice, never the previous viewer's choices.
        _saving = false;
        ClearPicks();
        DescriptionText.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        _status = () => AppStrings.Get("error.precondition_failed");
        RefreshStatus();
        return false;
    }

    private async Task<bool> LoadPicksAsync()
    {
        var context = _client.CaptureContext();
        if (!EnsureCurrentOwner()) return false;
        var userCollections = await _collectionsApi.GetCollectionsAsync(_lifetimeCts.Token);
        if (!EnsureCurrentOwner()) return false;
        var picks = userCollections.Collections
            .Where(collection => string.Equals(collection.CollectionType, "manual", StringComparison.OrdinalIgnoreCase)
                && PersonalCollectionOwnership.IsOwn(collection, _owner.ProfileId)
                && !string.IsNullOrWhiteSpace(collection.Name))
            .Select(collection => new CollectionPick(collection.Id, collection.Name, "My Collections"))
            .ToList();
        RenderPicks(picks);
        _choicesContext = context;
        return true;
    }

    private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        try
        {
            await LoadPicksAsync();
        }
        catch (Exception ex)
        {
            if (!EnsureCurrentOwner()) return;
            LoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            _status = () => ex is ApiException problem ? ApiProblemText.Display(problem) : ex.Message;
            RefreshStatus();
            MediaItemCardActions.Localize(EmptyText, text: "web.collections.addToCollection.loadFailed");
            EmptyText.Visibility = Visibility.Visible;
        }
    }

    private void ClearPicks()
    {
        CollectionSearch.TextChanging -= OnSearchTextChanging;
        CollectionSearch.Visibility = Visibility.Collapsed;
        CollectionsScroller.Visibility = Visibility.Collapsed;
        GroupsPanel.Children.Clear();
        _selected = null;
        _selectedButton = null;
        IsPrimaryButtonEnabled = false;
    }

    private void RenderPicks(IReadOnlyList<CollectionPick> picks)
    {
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;
        var selectedId = _selected?.Id;
        ClearPicks();

        var groups = picks
            .GroupBy(pick => pick.Group)
            .Select(group => new { Name = group.Key, Picks = group.OrderBy(pick => pick.Title, StringComparer.CurrentCultureIgnoreCase).ToList() })
            .ToList();
        if (groups.Count == 0)
        {
            EmptyText.Visibility = Visibility.Visible;
            return;
        }

        foreach (var group in groups)
        {
            GroupsPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 6, 12, 6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
                Child = new TextBlock
                {
                    Text = group.Name.ToUpperInvariant(),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    CharacterSpacing = 120,
                    Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"],
                },
            });

            foreach (var pick in group.Picks)
            {
                var title = new TextBlock
                {
                    Text = pick.Title,
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var icon = new FontIcon { Glyph = "\uE8F7", FontSize = 16, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] };
                Grid.SetColumn(icon, 0);
                Grid.SetColumn(title, 1);
                row.Children.Add(icon);
                row.Children.Add(title);
                var button = new Button
                {
                    Content = row,
                    Tag = pick,
                    IsEnabled = !_saving,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 10, 12, 10),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                };
                button.Click += (_, _) =>
                {
                    // A queued click can arrive after the search has hidden its row.
                    if (_saving || button.Parent != GroupsPanel || button.Visibility != Visibility.Visible ||
                        !pick.Matches(CollectionSearch.Text.Trim())) return;
                    if (_selectedButton != null)
                        _selectedButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    SelectPick(pick, button);
                };
                MediaItemCardActions.BindText(button, "Name", element => AutomationProperties.SetName(element, AppStrings.Get("web.item.card.select", new Dictionary<string, object?> { ["title"] = pick.Title })));
                GroupsPanel.Children.Add(button);
                if (pick.Id == selectedId) SelectPick(pick, button);
            }
        }

        FilterChoices(CollectionSearch.Text);
        CollectionSearch.Visibility = Visibility.Visible;
        CollectionSearch.TextChanging += OnSearchTextChanging;
    }

    private void SelectPick(CollectionPick pick, Button button)
    {
        _selected = pick;
        _selectedButton = button;
        button.Background = (Brush)Application.Current.Resources["SurfaceHoverBrush"];
        IsPrimaryButtonEnabled = !_saving;
    }

    private void OnSearchTextChanging(TextBox sender, TextBoxTextChangingEventArgs args) => FilterChoices(sender.Text);

    private void FilterChoices(string filter)
    {
        var query = filter.Trim();
        var found = false;
        foreach (var button in GroupsPanel.Children.OfType<Button>())
        {
            var match = button.Tag is CollectionPick pick && pick.Matches(query);
            button.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            found |= match;
            if (!match && _selected != null && Equals(button.Tag, _selected))
            {
                button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                _selectedButton = null;
                _selected = null;
                IsPrimaryButtonEnabled = false;
            }
        }
        CollectionsScroller.Visibility = found ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        if (!found) MediaItemCardActions.BindText(EmptyText, "Text", element =>
            element.Text = AppStrings.Get("web.collections.addToCollection.noMatches",
                new Dictionary<string, object?> { ["query"] = query }));
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_saving || !EnsureCurrentOwner() || _selected == null) return;

        var deferral = args.GetDeferral();
        _saving = true;
        CollectionSearch.IsEnabled = false;
        foreach (var choice in GroupsPanel.Children.OfType<Button>()) choice.IsEnabled = false;
        _status = () => AppStrings.Get("web.collections.manual.saving");
        StatusText.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        RefreshStatus();
        try
        {
            // A reconnect retires the list, not its owner. Recheck writability before the PUT.
            if (!_client.IsCurrentContext(_choicesContext) && !await LoadPicksAsync()) return;
            if (_selected == null)
            {
                RestoreEditing(() => AppStrings.Get("web.catalog.page.collectionUnavailable"));
                return;
            }
            await _collectionsApi.AddCollectionItemAsync(_choicesContext, _selected.Id, _mediaItemId, _lifetimeCts.Token);
            if (!EnsureCurrentOwner()) return;
            ItemAdded?.Invoke();
            args.Cancel = false;
        }
        catch (Exception ex)
        {
            if (!EnsureCurrentOwner()) return;
            if (ex is OperationCanceledException && !_client.IsCurrentContext(_choicesContext))
                RestoreEditing(() => AppStrings.Get("error.precondition_failed"));
            else
                RestoreEditing(() => MediaItemCardActions.Problem(ex));
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void RestoreEditing(Func<string> status)
    {
        _saving = false;
        CollectionSearch.IsEnabled = true;
        foreach (var choice in GroupsPanel.Children.OfType<Button>()) choice.IsEnabled = true;
        _status = status;
        StatusText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFC, 0xA5, 0xA5));
        RefreshStatus();
    }

    private sealed record CollectionPick(string Id, string Title, string Group)
    {
        public bool Matches(string query) => Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }
}
