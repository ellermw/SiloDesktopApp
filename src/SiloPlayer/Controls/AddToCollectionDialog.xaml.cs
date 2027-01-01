using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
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
    private readonly ApiRequestContext _owner;
    private bool _saving;
    private Func<string>? _status;

    public event Action? ItemAdded;

    public AddToCollectionDialog(string mediaItemId, string? itemTitle)
    {
        _mediaItemId = mediaItemId;
        _collectionsApi = App.Services.GetRequiredService<CollectionsApi>();

        _client = App.Services.GetRequiredService<SiloApiClient>();
        _owner = _client.CaptureContext();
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

    private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        try
        {
            var picks = new List<CollectionPick>();
            var userTask = _collectionsApi.GetCollectionsAsync(_lifetimeCts.Token);
            var userCollections = await userTask;
            if (!_client.IsCurrentContext(_owner)) { Hide(); return; }
            picks.AddRange(userCollections.Collections
                .Where(collection => collection.CollectionType.Equals("manual", StringComparison.OrdinalIgnoreCase)
                    && PersonalCollectionOwnership.IsOwn(collection, _owner.ProfileId))
                .Select(collection => new CollectionPick(collection.Id, collection.Name, "My Collections")));

            RenderPicks(picks);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            _status = () => ex is ApiException problem ? SiloPlayer.Core.Localization.ApiProblemText.Display(problem) : ex.Message;
            RefreshStatus();
            MediaItemCardActions.Localize(EmptyText, text: "web.collections.addToCollection.loadFailed");
            EmptyText.Visibility = Visibility.Visible;
        }
    }

    private void RenderPicks(IReadOnlyList<CollectionPick> picks)
    {
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;
        GroupsPanel.Children.Clear();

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
                    if (_saving || button.Visibility != Visibility.Visible ||
                        !pick.Title.Contains(CollectionSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return;
                    if (_selectedButton != null)
                        _selectedButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    _selected = pick;
                    _selectedButton = button;
                    button.Background = (Brush)Application.Current.Resources["SurfaceHoverBrush"];
                    IsPrimaryButtonEnabled = true;
                };
                MediaItemCardActions.BindText(button, "Name", element => AutomationProperties.SetName(element, SiloPlayer.Core.Localization.AppStrings.Get("web.item.card.select", new Dictionary<string, object?> { ["title"] = pick.Title })));
                GroupsPanel.Children.Add(button);
            }
        }

        CollectionSearch.Visibility = Visibility.Visible;
        CollectionSearch.TextChanging += (sender, _) => FilterChoices(sender.Text);
        FilterChoices(CollectionSearch.Text);
    }

    private void FilterChoices(string filter)
    {
        var query = filter.Trim();
        var found = false;
        foreach (var button in GroupsPanel.Children.OfType<Button>())
        {
            var match = button.Tag is CollectionPick pick && pick.Title.Contains(query, StringComparison.OrdinalIgnoreCase);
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
            element.Text = SiloPlayer.Core.Localization.AppStrings.Get("web.collections.addToCollection.noMatches",
                new Dictionary<string, object?> { ["query"] = query }));
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!_client.IsCurrentContext(_owner)) return;
        if (_selected == null || _saving)
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        args.Cancel = true;
        _saving = true;
        CollectionSearch.IsEnabled = false;
        foreach (var choice in GroupsPanel.Children.OfType<Button>()) choice.IsEnabled = false;
        _status = () => SiloPlayer.Core.Localization.AppStrings.Get("web.collections.manual.saving");
        StatusText.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        RefreshStatus();
        try
        {
            await _collectionsApi.AddCollectionItemAsync(_selected.Id, _mediaItemId, _lifetimeCts.Token);

            ItemAdded?.Invoke();
            args.Cancel = false;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _saving = false;
            CollectionSearch.IsEnabled = true;
            foreach (var choice in GroupsPanel.Children.OfType<Button>()) choice.IsEnabled = true;
            _status = () => MediaItemCardActions.Problem(ex);
            StatusText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFC, 0xA5, 0xA5));
            RefreshStatus();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private sealed record CollectionPick(string Id, string Title, string Group);
}
