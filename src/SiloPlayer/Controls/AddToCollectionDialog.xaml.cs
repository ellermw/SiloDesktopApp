using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using Membership = SiloPlayer.Core.Api.CollectionsApi.Membership;

namespace SiloPlayer.Controls;

public sealed partial class AddToCollectionDialog : ContentDialog
{
    private const string Prefix = "web.collections.addToCollection.";
    private readonly string _mediaItemId;
    private readonly string? _itemTitle;
    private readonly SiloApiClient _client = App.Services.GetRequiredService<SiloApiClient>();
    private readonly CollectionsApi _api = App.Services.GetRequiredService<CollectionsApi>();
    private readonly ApiIdentityContext _owner;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Choice> _choices = [];
    private List<Choice> _shown = [];
    private bool _ready, _creating, _retired, _closed;
    private XamlRoot? _root;
    private Choice? _partial;
    private Func<string>? _problem;
    private readonly DispatcherTimer _flashTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Choice? _flash;
    private sealed class Choice(Membership data, ApiRequestContext context)
    {
        internal readonly Membership Item = data;
        internal ApiRequestContext Context = context;
        internal bool Saving;
        internal CheckBox? Box;
    }

    public event Action? MembershipChanged;

    public AddToCollectionDialog(string mediaItemId, string? itemTitle)
    {
        _mediaItemId = mediaItemId;
        _itemTitle = itemTitle;
        _owner = _client.CaptureIdentityContext();
        InitializeComponent();
        ScrollbarGutter.Reserve(CollectionsScroller);
        CollectionSearch.TextChanging += (_, _) => Filter();
        NewName.TextChanging += (_, _) => RefreshActions();
        _flashTimer.Tick += (_, _) => Flash(null);
        Opened += async (_, _) =>
        {
            _root = XamlRoot;
            _root.Changed += Resized;
            FitWidth();
            await LoadAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            if (_root != null) _root.Changed -= Resized;
            _root = null;
            _flashTimer.Stop();
            _lifetime.Cancel();
        };
        AppLocalization.Register(this, RefreshText);
        RefreshText();
    }

    private void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => FitWidth();
    private void FitWidth() => PanelRoot.Width = Math.Clamp((_root?.Size.Width ?? 560) - 88, 120, 472);

    private string ItemTitle => string.IsNullOrWhiteSpace(_itemTitle) ? AppStrings.Get(Prefix + "thisTitle") : _itemTitle;
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private bool Current()
    {
        if (_lifetime.IsCancellationRequested || _retired) return false;
        if (!string.IsNullOrWhiteSpace(_owner.ProfileId) && _client.IsCurrentIdentityContext(_owner)) return true;
        _retired = true;
        _ready = false;
        _flashTimer.Stop();
        _partial = null;
        _choices.Clear();
        _shown = [];
        GroupsPanel.ItemsSource = null;
        LoadingRing.IsActive = false;
        LoadingPanel.Visibility = ItemChip.Visibility = SearchRow.Visibility = LoadError.Visibility =
            Choices.Visibility = Footnote.Visibility = InCollections.Visibility = SmartLink.Visibility = Visibility.Collapsed;
        AutomationProperties.SetHelpText(this, "");
        _problem = () => AppStrings.Get("error.precondition_failed");
        RefreshActions();
        return false;
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (!Current()) return;
        LoadError.Visibility = EmptyText.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = true;
        LoadingPanel.Visibility = Visibility.Visible;
        try
        {
            var context = _client.CaptureContext();
            var items = await _api.GetMembershipsAsync(context, _mediaItemId, _lifetime.Token);
            if (!Current()) return;
            _choices.AddRange(items.Select(item => new Choice(item, context)));
            _ready = true;
            Choices.Visibility = Visibility.Visible;
            Filter();
        }
        catch (Exception)
        {
            if (!Current()) return;
            MediaItemCardActions.Localize(EmptyText, text: Prefix + "loadFailed");
            LoadError.Visibility = EmptyText.Visibility = Visibility.Visible;
        }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            RefreshText();
        }
    }

    private void Filter()
    {
        if (!_ready || !Current()) return;
        var query = CollectionSearch.Text.Trim();
        _shown = _choices.Where(c => c.Item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        GroupsPanel.ItemsSource = _shown;
        CollectionsScroller.ChangeView(null, 0, null, true);
        CollectionsScroller.Visibility = Show(_shown.Count != 0);
        NoMatches.Visibility = Show(_choices.Count != 0 && _shown.Count == 0);
        var any = _choices.Count != 0;
        SearchRow.Visibility = Footnote.Visibility = Plus.Visibility = NewLabel.Visibility = InCollections.Visibility = Show(any);
        FirstCollection.Visibility = SmartLink.Visibility = Show(!any);
        CreateRow.BorderThickness = new Thickness(0, any ? 1 : 0, 0, 0);
        RefreshText();
    }

    private void RefreshText()
    {
        if (!Current()) return;
        DescriptionText.Text = ItemTitle;
        var args = new Dictionary<string, object?> { ["title"] = ItemTitle };
        AutomationProperties.SetHelpText(this, AppStrings.Get(Prefix + "description", args));
        FirstHelp.Text = AppStrings.Get(Prefix + "firstHelp", args);
        NoMatches.Text = AppStrings.Get(Prefix + "noMatches", new Dictionary<string, object?> { ["query"] = CollectionSearch.Text.Trim() });
        if (_ready && _choices.Count == 0) RenderSmartLink();
        foreach (var choice in _shown) if (choice.Box != null) Render(choice);
        RefreshActions();
    }

    private void RenderSmartLink()
    {
        SmartLink.Inlines.Clear();
        if (!AppStrings.TryGetTagged(Prefix + "wantSmart", null, out var text, out var spans) || text == null) return;
        foreach (var span in spans.Where(s => s.Name == "link"))
        {
            SmartLink.Inlines.Add(new Run { Text = text[..span.Start] });
            var link = new Hyperlink();
            link.Inlines.Add(new Run { Text = text.Substring(span.Start, span.Length) });
            link.Click += (_, _) => Navigate(new CollectionEditorNavigationArgs("smart"));
            SmartLink.Inlines.Add(link);
            SmartLink.Inlines.Add(new Run { Text = text[(span.Start + span.Length)..] });
            break;
        }
    }

    private void RefreshActions()
    {
        var busy = _creating || _choices.Any(c => c.Saving);
        CloseButtonText = AppStrings.Get(_ready && _choices.Count > 0 ? "common.done" : "common.cancel");
        CreateButton.IsEnabled = _ready && !_creating && !string.IsNullOrWhiteSpace(NewName.Text);
        CreateSpinner.Visibility = Show(_creating);
        CreateSpinner.IsActive = _creating;
        Recovery.Visibility = Show(_partial != null);
        RetryAdd.IsEnabled = _partial is { Saving: false };
        OpenIt.IsEnabled = !busy;
        var count = _choices.Count(c => c.Item.Contains == true);
        InCollections.Text = AppStrings.Get("web.collections.copy.inCollections",
            new Dictionary<string, object?> { ["count"] = count, ["count_text"] = count });
        PartialText.Visibility = Show(_partial != null);
        PartialText.Text = _partial != null
            ? AppStrings.Get("web.collections.copy.madeButNotAdded", new Dictionary<string, object?>
                { ["collection"] = _partial.Item.Name, ["title"] = ItemTitle })
            : "";
        StatusText.Visibility = Show(_problem != null);
        StatusText.Text = _problem?.Invoke() ?? "";
    }

    private void Form_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wrap = e.NewSize.Width < 320;
        Grid.SetRow(CreateButton, wrap ? 1 : 0);
        Grid.SetColumn(CreateButton, wrap ? 0 : 1);
    }

    private static T Part<T>(CheckBox box, string name) where T : FrameworkElement =>
        (T)((Grid)box.Content).FindName(name);

    private async void PrepareRow(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        var choice = _shown[args.Index];
        var box = (CheckBox)args.Element;
        box.Tag = choice;
        choice.Box = box;
        Part<TextBlock>(box, "RowTitle").Text = choice.Item.Name;
        AutomationProperties.SetName(box, choice.Item.Name);
        Part<Border>(box, "Shared").Visibility = Show(choice.Item.IsShared);
        Render(choice);
        box.Checked += Toggled;
        box.Unchecked += Toggled;
        var blur = Part<Image>(box, "Blur");
        blur.Source = null;
        Part<Image>(box, "Cover").Source = choice.Item.PosterUrl is { Length: > 0 } url
            ? new Converters.UrlToImageSourceConverter().Convert(url, typeof(ImageSource), 36d, "") as ImageSource : null;
        if (choice.Item.PosterThumbhash is { Length: > 0 } hash)
        {
            var image = await ThumbhashBitmaps.GetAsync(hash, false);
            if (!_retired && !_closed && ReferenceEquals(box.Tag, choice) && _client.IsCurrentIdentityContext(_owner)) blur.Source = image;
        }
    }

    private void ClearRow(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        var box = (CheckBox)args.Element;
        box.Checked -= Toggled;
        box.Unchecked -= Toggled;
        if (box.Tag is Choice choice && choice.Box == box) choice.Box = null;
        box.Tag = null;
    }

    private void Render(Choice choice)
    {
        if (choice.Box is not { } box) return;
        var item = choice.Item;
        box.IsChecked = item.Contains;
        var meta = AppStrings.Get("web.collections.copy.manualTitleCount", new Dictionary<string, object?>
            { ["count"] = item.ItemCount, ["count_text"] = item.ItemCount.ToString("N0", AppStrings.FormatCulture) });
        Part<TextBlock>(box, "Meta").Text = meta;
        Part<ProgressRing>(box, "Saving").IsActive = choice.Saving;
        Part<TextBlock>(box, "Flash").Text = !choice.Saving && _flash == choice
            ? AppStrings.Get(Prefix + (item.Contains == true ? "added" : "removed")) : "";
        AutomationProperties.SetHelpText(box, choice.Saving ? AppStrings.Get("web.collections.manual.saving") : meta);
    }

    private void Flash(Choice? choice)
    {
        _flashTimer.Stop();
        var old = _flash;
        _flash = choice;
        if (old != null) Render(old);
        if (choice != null) { Render(choice); _flashTimer.Start(); }
    }

    private async void Toggled(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        if (box.Tag is not Choice choice || box.IsChecked == choice.Item.Contains) return;
        if (choice.Saving || !_shown.Contains(choice)) { Render(choice); return; }
        await SaveAsync(choice, box.IsChecked == true);
    }

    private async Task SaveAsync(Choice choice, bool next)
    {
        if (choice.Saving || !Current()) return;
        choice.Saving = true;
        var item = choice.Item;
        var before = item.Contains == true;
        item.Contains = next;
        _problem = null;
        if (_flash == choice) Flash(null);
        Render(choice);
        RefreshActions();
        try
        {
            // A reconnect can revoke writability without changing the profile.
            // Only the original owner and a fresh manual row can authorize a retry.
            if (!_client.IsCurrentContext(choice.Context))
            {
                var context = _client.CaptureContext();
                var rows = await _api.GetMembershipsAsync(context, _mediaItemId, _lifetime.Token);
                if (!Current()) return;
                var fresh = rows.SingleOrDefault(c => c.Id == item.Id);
                if (fresh == null)
                {
                    item.Contains = before;
                    if (_partial == choice) _partial = null;
                    _problem = () => AppStrings.Get("web.catalog.page.collectionUnavailable");
                    return;
                }
                choice.Context = context;
                before = fresh.Contains == true;
                item.ItemCount = fresh.ItemCount;
            }
            if (before != next)
            {
                // Done cancels list reads. A dispatched change still settles under its original identity.
                await _api.SetMembershipAsync(choice.Context, item.Id, _mediaItemId, next, CancellationToken.None);
                if (!_client.IsCurrentIdentityContext(_owner)) { Current(); return; }
                item.ItemCount = Math.Max(0, item.ItemCount + (next ? 1 : -1));
            }
            if (_partial == choice) _partial = null;
            if (!_closed) Flash(choice);
            MembershipChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            item.Contains = before;
            _problem = () => ex is OperationCanceledException && !_client.IsCurrentContext(choice.Context) ? AppStrings.Get("error.precondition_failed") : MediaItemCardActions.Problem(ex);
        }
        finally
        {
            choice.Saving = false;
            if (Current()) { Render(choice); RefreshActions(); }
        }
    }

    private void Name_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        Create_Click(sender, e);
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NewName.Text.Trim();
        if (!_ready || _creating || name.Length == 0 || !Current()) return;
        _creating = true;
        _problem = null;
        RefreshActions();
        try
        {
            var context = _client.CaptureContext();
            var id = await _api.CreatePersonalManualAsync(context, name, CancellationToken.None);
            if (!_client.IsCurrentIdentityContext(_owner)) { Current(); return; }
            if (_closed)
            {
                await _api.SetMembershipAsync(context, id, _mediaItemId, true, CancellationToken.None);
                if (_client.IsCurrentIdentityContext(_owner)) MembershipChanged?.Invoke();
                return;
            }
            var created = new Choice(new Membership { Id = id, Name = name, CollectionType = "manual", Contains = false }, context);
            _choices.Insert(0, created);
            if (NewName.Text.Trim() == name) NewName.Text = "";
            CollectionSearch.Text = "";
            Filter();
            await SaveAsync(created, true);
            if (Current() && created.Item.Contains != true) _partial = created;
        }
        catch (Exception ex)
        {
            if (Current()) _problem = () => ex is ApiException problem ? ApiProblemText.Display(problem) : AppStrings.Get(Prefix + "createFailed");
        }
        finally
        {
            _creating = false;
            if (Current()) RefreshActions();
        }
    }

    private async void RetryAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_partial is { Saving: false } choice) await SaveAsync(choice, true);
    }

    private void OpenIt_Click(object sender, RoutedEventArgs e)
    {
        if (_partial != null) Navigate(new CollectionEditorNavigationArgs { CollectionId = _partial.Item.Id });
    }

    private void Navigate(CollectionEditorNavigationArgs target)
    {
        if (_creating || _choices.Any(c => c.Saving) || !Current()) return;
        Hide();
        App.Services.GetRequiredService<NavigationService>().Navigate<CollectionEditorPage>(target);
    }
}
