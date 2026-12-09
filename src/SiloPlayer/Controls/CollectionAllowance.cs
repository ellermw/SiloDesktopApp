using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// One page visit's answer to "may the acting profile allow collections for limited profiles", and the dialog that does it
/// (official #5951, <c>useAllowServerCollectionDialog</c> / <c>useAllowCollectionDialog</c>). The reads (household and capability)
/// happen only for the household's primary profile, when a card or menu asks and again if that visit's request context changes.
/// A server that does not report <c>server_collections</c> is not offered server collection allowances.
/// </summary>
internal sealed class CollectionAllowance : IDisposable
{
    private TitleAllowanceSession _owner;
    private readonly FrameworkElement _host;
    private readonly SiloApiClient _client;
    private readonly Func<bool> _visitCurrent;
    private Task? _load;
    private bool _wanted, _watchingContext, _loaded, _dialogOpen, _disposed;

    internal CollectionAllowance(FrameworkElement host, Func<bool> navigationCurrent)
    {
        _host = host;
        _client = App.Services.GetRequiredService<SiloApiClient>();
        var auth = App.Services.GetRequiredService<AuthService>();
        var generation = auth.SessionGeneration;
        var identity = _client.CaptureIdentityContext();
        _visitCurrent = () => !_disposed && host.IsLoaded && navigationCurrent()
            && auth.SessionGeneration == generation && _client.IsCurrentIdentityContext(identity);
        _owner = AllowanceDialogOwner.Capture(_visitCurrent);
        IsPrimary = _owner.IsPrimary;
        host.Loaded += HostLoaded;
        host.Unloaded += HostUnloaded;
    }

    public event Action? Changed;
    internal bool IsPrimary { get; }
    /// <summary>A visible server collection can be allowed live (the household has a limited profile and the server says so).</summary>
    internal bool OffersServer => _loaded && _owner.IsCurrent && _owner.ServerCollectionsAvailable;
    /// <summary>Personal collections can be allowed (the household has a limited profile and the server keeps allowances).</summary>
    internal bool OffersPersonal => _loaded && _owner.IsCurrent && _owner.Available;

    internal void Request()
    {
        _wanted = true;
        if (!IsPrimary || !_visitCurrent()) return;
        if (!_watchingContext)
        {
            _client.ContextInvalidated += ContextInvalidated;
            _watchingContext = true;
        }
        _ = PrepareAsync();
    }

    private void HostLoaded(object sender, RoutedEventArgs args) { if (_wanted) Request(); }
    private void HostUnloaded(object sender, RoutedEventArgs args) => StopWatchingContext();

    private void StopWatchingContext()
    {
        if (!_watchingContext) return;
        _client.ContextInvalidated -= ContextInvalidated;
        _watchingContext = false;
    }

    public void Dispose()
    {
        _disposed = true;
        StopWatchingContext();
        _host.Loaded -= HostLoaded;
        _host.Unloaded -= HostUnloaded;
    }

    private void ContextInvalidated() => _host.DispatcherQueue?.TryEnqueue(() =>
    {
        if (!_watchingContext || _owner.IsCurrent) return;
        if (_visitCurrent()) _ = PrepareAsync();
        else Changed?.Invoke();
    });

    private Task PrepareAsync()
    {
        if (!IsPrimary || !_visitCurrent()) return Task.CompletedTask;
        if (!_owner.IsCurrent)
        {
            // Refresh the visit's offer, not the authority of a dialog already open.
            _owner = AllowanceDialogOwner.Capture(_visitCurrent);
            _loaded = false;
            _load = null;
            Changed?.Invoke();
        }
        if (!_owner.IsCurrent || _loaded) return Task.CompletedTask;
        return _load is { IsCompleted: false } ? _load : (_load = LoadAsync(_owner));
    }

    private async Task LoadAsync(TitleAllowanceSession owner)
    {
        try
        {
            await owner.LoadAsync();
            if (!ReferenceEquals(_owner, owner) || !owner.IsCurrent) return;
            _loaded = true;
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch
        {
            // As in the WebUI, a failed read offers nothing; the next card or menu asks again.
        }
    }

    internal Task OpenServerAsync(string id, string name)
        => ShowAsync(() => OffersServer, () => Task.FromResult(AllowCollectionTarget.Server(id, name)));

    internal Task OpenPersonalAsync(Func<Task<Collection>> readCollection)
        => ShowAsync(() => OffersPersonal, async () => AllowCollectionTarget.Personal(await readCollection()));

    private async Task ShowAsync(Func<bool> offered, Func<Task<AllowCollectionTarget>> readTarget)
    {
        if (_dialogOpen || !_visitCurrent() || _host.XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            var load = PrepareAsync();
            var owner = _owner;
            await load;
            if (!owner.IsCurrent || !ReferenceEquals(_owner, owner) || !offered()) return;
            var target = await readTarget();
            if (!owner.IsCurrent || _host.XamlRoot is not { } root) return;
            if (!target.IsServer && target.CreatorProfileId != owner.Owner.ProfileId) return;
            await new AllowCollectionDialog(owner, target) { XamlRoot = root }.ShowAsync();
        }
        finally { _dialogOpen = false; }
    }

    internal async Task RunAsync(Func<Task> open)
    {
        try { await open(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (_owner.IsCurrent) App.Services.GetRequiredService<ToastService>().Error(error, CollectionText.Problem(error));
        }
    }

    /// <summary>The Allow for… entry every surface shows, with its help line and shield icon.</summary>
    internal static MenuFlyoutItem MenuEntry()
    {
        var item = new MenuFlyoutItem { Text = CollectionText.Get("web.collections.actions.allowFor", "Allow for…") };
        item.Icon = WebUiIcon.Navigation("shield-check", 16, (Brush)Application.Current.Resources["SecondaryTextBrush"]);
        var help = CollectionText.Get("web.collections.actions.allowForHelp", "Let limited profiles watch these titles above their limit");
        CollectionActionMenuPresentation.Configure(item, help);
        AutomationProperties.SetHelpText(item, help);
        return item;
    }

    /// <summary>
    /// The poster-corner ⋯ menu of a collection card (<c>CollectionAllowMenu</c>): revealed on hover or focus, with the one
    /// Allow for… entry. It is added hidden and shows only once the visit knows the acting profile may allow
    /// (<paramref name="offered"/>), so a profile or server that cannot sees an unchanged card. Returns null for a profile that is not primary.
    /// </summary>
    internal Button? AddCardMenu(Panel layer, FrameworkElement card, string name, Func<bool> offered, Func<Task> open)
    {
        if (!IsPrimary) return null;
        var more = new Button
        {
            Content = WebUiIcon.Create("ellipsis", 16, new SolidColorBrush(Microsoft.UI.Colors.White)), Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0)), HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8), Visibility = Visibility.Collapsed,
        };
        more.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(179, 0, 0, 0));
        AutomationProperties.SetName(more, CollectionText.Get("web.collections.admin.moreFor", "More for " + name, ("name", name)));
        var menu = CollectionText.Direct(new MenuFlyout());
        CollectionActionMenuPresentation.Configure(menu);
        var entry = MenuEntry();
        entry.Click += async (_, _) => await RunAsync(open);
        menu.Items.Add(entry);
        more.Flyout = menu;
        layer.Children.Add(more);

        var over = false; var menuOpen = false;
        void Update()
        {
            var available = offered();
            more.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            if (!available && menuOpen) menu.Hide();
            var revealed = over || more.FocusState != FocusState.Unfocused || menuOpen;
            more.Opacity = revealed ? 1 : 0; more.IsHitTestVisible = revealed;
        }
        // A card too narrow for the pin and this chip side by side shrinks the chip, as the WebUI's POSTER_CHIP_SIZE does.
        card.SizeChanged += (_, _) =>
        {
            var narrow = card.ActualWidth is > 0 and < 96;
            more.Width = more.Height = narrow ? 24 : 32; more.Margin = new Thickness(narrow ? 4 : 8);
        };
        card.PointerEntered += (_, _) => { over = true; Update(); };
        card.PointerExited += (_, _) => { over = false; Update(); };
        card.GotFocus += (_, _) => Update(); card.LostFocus += (_, _) => Update();
        menu.Opened += (_, _) => { menuOpen = true; more.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(204, 0, 0, 0)); Update(); };
        menu.Closed += (_, _) => { menuOpen = false; more.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0)); Update(); };
        void OnChanged() => card.DispatcherQueue?.TryEnqueue(Update);
        void WatchOffer() { Changed -= OnChanged; Changed += OnChanged; Update(); Request(); }
        card.Loaded += (_, _) => WatchOffer();
        card.Unloaded += (_, _) => Changed -= OnChanged;
        // A card built after the answer arrived is already offered.
        WatchOffer();
        return more;
    }
}
