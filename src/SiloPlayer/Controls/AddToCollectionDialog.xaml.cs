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
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
    private readonly ImeCompositionState _nameIme;
    private readonly string _mediaItemId;
    private readonly string? _itemTitle;
    private readonly SiloApiClient _client = App.Services.GetRequiredService<SiloApiClient>();
    private readonly CollectionsApi _api = App.Services.GetRequiredService<CollectionsApi>();
    private readonly ApiIdentityContext _owner;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Choice> _choices = [];
    private List<Choice> _shown = [];
    private bool _ready, _creating, _revalidating, _retired, _closed;
    private readonly Dictionary<string, Func<string>> _failures = [];
    private XamlRoot? _root;
    private Choice? _partial;
    private Func<string>? _problem;
    private readonly DispatcherTimer _flashTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Choice? _flash;
    private sealed class Choice(Membership data, ApiRequestContext context)
    {
        internal Membership Item = data;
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
        _nameIme = ImeCompositionGuard.Attach(NewName);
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
        Closing += (_, args) =>
        {
            // Done, Escape and Hide must all leave rollback and retry visible.
            if (HasPendingChanges && Current()) args.Cancel = true;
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
        _failures.Clear();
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

    private bool HasPendingChanges => _creating || _choices.Any(c => c.Saving);
    private bool CanEdit => _ready && !_creating && !_revalidating;

    private void RefreshActions()
    {
        var busy = HasPendingChanges && !_retired;
        CloseButtonText = AppStrings.Get(busy ? "web.collections.manual.saving" : _ready && _choices.Count > 0 ? "common.done" : "common.cancel");
        CreateButton.IsEnabled = CanEdit && !string.IsNullOrWhiteSpace(NewName.Text);
        foreach (var choice in _shown) if (choice.Box != null) choice.Box.IsEnabled = CanEdit;
        CreateSpinner.Visibility = Show(_creating);
        CreateSpinner.IsActive = _creating;
        Recovery.Visibility = Show(_partial != null);
        RetryAdd.IsEnabled = CanEdit && _partial is { Saving: false };
        OpenIt.IsEnabled = !busy;
        var count = _choices.Count(c => c.Item.Contains == true);
        InCollections.Text = AppStrings.Get("web.collections.copy.inCollections",
            new Dictionary<string, object?> { ["count"] = count, ["count_text"] = count });
        PartialText.Visibility = Show(_partial != null);
        PartialText.Text = _partial != null
            ? AppStrings.Get("web.collections.copy.madeButNotAdded", new Dictionary<string, object?>
                { ["collection"] = _partial.Item.Name, ["title"] = ItemTitle })
            : "";
        var messages = _failures.Values.Select(message => message());
        if (_problem != null) messages = messages.Prepend(_problem());
        StatusText.Text = string.Join(Environment.NewLine, messages);
        StatusText.Visibility = Show(StatusText.Text.Length > 0);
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
        box.IsEnabled = CanEdit;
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
        Part<TextBlock>(box, "RowTitle").Text = item.Name;
        AutomationProperties.SetName(box, item.Name);
        Part<Border>(box, "Shared").Visibility = Show(item.IsShared);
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
        if (!CanEdit || choice.Saving || !_shown.Contains(choice)) { Render(choice); return; }
        await SaveAsync(choice, box.IsChecked == true);
    }

    private async Task<bool> RevalidateAsync(Choice target, CancellationToken ct)
    {
        // Freeze new edits during the projection read. Never overwrite a concurrent save
        // with a snapshot taken before it settled.
        _revalidating = true;
        RefreshActions();
        try
        {
            var pending = _choices.Where(c => c != target && c.Saving).ToHashSet();
            var context = _client.CaptureContext();
            var rows = await _api.GetMembershipsAsync(context, _mediaItemId, ct);
            if (!Current()) return false;
            if (!_client.IsCurrentContext(context)) throw new OperationCanceledException(ct);
            var remaining = rows.ToDictionary(row => row.Id);
            var refilter = false;
            var confirmed = false;
            foreach (var choice in _choices.ToArray())
            {
                var old = choice.Item;
                remaining.Remove(old.Id, out var fresh);
                if (pending.Contains(choice)) continue;
                if (fresh == null)
                {
                    if (choice == target || _failures.ContainsKey(old.Id))
                        _failures[old.Id] = () => old.Name + ": " + AppStrings.Get("web.catalog.page.collectionUnavailable");
                    if (choice == _partial) _partial = null;
                    _choices.Remove(choice);
                    refilter = true;
                    continue;
                }
                var changed = old.Name != fresh.Name || old.IsShared != fresh.IsShared;
                refilter |= changed || old.PosterUrl != fresh.PosterUrl || old.PosterThumbhash != fresh.PosterThumbhash;
                choice.Item = fresh;
                choice.Context = context;
                if (old.Contains != fresh.Contains) _failures.Remove(old.Id);
                if (choice == _partial && fresh.Contains == true) _partial = null;
                if (choice != target) continue;
                confirmed = !changed;
                if (changed)
                    _failures[old.Id] = () => choice.Item.Name + (choice.Item.IsShared ? " (" + AppStrings.Get("web.collections.tags.shared") + ")" : "")
                        + ": " + AppStrings.Get("error.precondition_failed");
            }
            _choices.AddRange(remaining.Values.Select(row => new Choice(row, context)));
            if (refilter || remaining.Count > 0) Filter();
            else RefreshText();
            return confirmed;
        }
        finally
        {
            _revalidating = false;
            if (Current()) RefreshActions();
        }
    }

    private async Task SaveAsync(Choice choice, bool next, CancellationToken ct = default)
    {
        if (choice.Saving || !Current()) return;
        // One deadline covers the entire fallback scan, append-position reads and mutation.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SaveTimeout);
        choice.Saving = true;
        var item = choice.Item;
        var before = item.Contains == true;
        item.Contains = next;
        _failures.Remove(item.Id);
        if (_flash == choice) Flash(null);
        Render(choice);
        RefreshActions();
        try
        {
            // A reconnect can revoke writability without changing the profile.
            // Only the original owner and a fresh manual row can authorize a retry.
            if (!_client.IsCurrentContext(choice.Context))
            {
                if (!await RevalidateAsync(choice, deadline.Token)) return;
                item = choice.Item;
                before = item.Contains == true;
                item.Contains = next;
                Render(choice);
                RefreshActions();
            }
            if (before != next)
            {
                await _api.SetMembershipAsync(choice.Context, item.Id, _mediaItemId, next, deadline.Token);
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
            var contextChanged = ex is OperationCanceledException && !deadline.IsCancellationRequested && !_client.IsCurrentContext(choice.Context);
            _failures[item.Id] = () => choice.Item.Name + ": " + (contextChanged
                ? AppStrings.Get("error.precondition_failed") : MediaItemCardActions.Problem(ex));
        }
        finally
        {
            choice.Saving = false;
            if (Current()) { Render(choice); RefreshActions(); }
        }
    }

    private void Name_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (_nameIme.ShouldIgnore(e) || e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        Create_Click(sender, e);
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NewName.Text.Trim();
        if (!CanEdit || name.Length == 0 || !Current()) return;
        using var deadline = new CancellationTokenSource(SaveTimeout);
        _creating = true;
        _problem = null;
        RefreshActions();
        try
        {
            var context = _client.CaptureContext();
            var id = await _api.CreatePersonalManualAsync(context, name, deadline.Token);
            if (!Current()) return;
            var created = new Choice(new Membership { Id = id, Name = name, CollectionType = "manual", Contains = false }, context);
            _choices.Insert(0, created);
            if (NewName.Text.Trim() == name) NewName.Text = "";
            CollectionSearch.Text = "";
            Filter();
            await SaveAsync(created, true, deadline.Token);
            if (Current() && _choices.Contains(created) && created.Item.Contains != true) _partial = created;
        }
        catch (Exception ex)
        {
            if (Current()) _problem = () => name + ": " + (ex is ApiException problem ? ApiProblemText.Display(problem) : AppStrings.Get(Prefix + "createFailed"));
        }
        finally
        {
            _creating = false;
            if (Current()) RefreshActions();
        }
    }

    private async void RetryAdd_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit && _partial is { Saving: false } choice) await SaveAsync(choice, true);
    }

    private void OpenIt_Click(object sender, RoutedEventArgs e)
    {
        if (_partial != null) Navigate(new CollectionEditorNavigationArgs { CollectionId = _partial.Item.Id });
    }

    private void Navigate(CollectionEditorNavigationArgs target)
    {
        if (HasPendingChanges || !Current()) return;
        Hide();
        App.Services.GetRequiredService<NavigationService>().Navigate<CollectionEditorPage>(target);
    }
}
