using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// One page visit's answer to "may the acting profile allow collections for limited profiles", and the dialog that does it
/// (official #5951, <c>useAllowServerCollectionDialog</c> / <c>useAllowCollectionDialog</c>). The reads (household and capability)
/// happen only for the household's primary profile, once per visit, and only when a card or menu asks; a profile that is not
/// primary, or a server that does not report <c>server_collections</c>, is offered nothing and sent nothing further.
/// </summary>
internal sealed class CollectionAllowance
{
    private readonly TitleAllowanceSession _owner;
    private readonly FrameworkElement _host;
    private bool _wanted, _loading, _loaded, _dialogOpen;

    internal CollectionAllowance(FrameworkElement host, Func<bool> navigationCurrent)
    {
        _host = host;
        _owner = AllowanceDialogOwner.Capture(() => host.IsLoaded && navigationCurrent());
        host.Loaded += (_, _) => { if (_wanted) Request(); };
    }

    public event Action? Changed;
    internal bool IsPrimary => _owner.IsPrimary;
    /// <summary>A visible server collection can be allowed live (the household has a limited profile and the server says so).</summary>
    internal bool OffersServer { get; private set; }
    /// <summary>Personal collections can be allowed (the household has a limited profile and the server keeps allowances).</summary>
    internal bool OffersPersonal { get; private set; }

    /// <summary>Starts the reads once. Nothing is read for a profile that is not primary.</summary>
    internal void Request()
    {
        _wanted = true;
        if (_loading || _loaded || !_owner.IsPrimary || !_owner.IsCurrent) return;
        _loading = true;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var available = await _owner.LoadAsync();
            if (!_owner.IsCurrent) return;
            OffersPersonal = available;
            OffersServer = available && _owner.ServerCollectionsAvailable;
            _loaded = true;
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch
        {
            // As in the WebUI, a failed read offers nothing; the next card or menu asks again.
        }
        finally { _loading = false; }
    }

    internal Task OpenServerAsync(string id, string name)
        => ShowAsync(AllowCollectionTarget.Server(id, name), () => OffersServer);

    internal Task OpenPersonalAsync(Collection collection)
        => ShowAsync(AllowCollectionTarget.Personal(collection), () => OffersPersonal);

    private async Task ShowAsync(AllowCollectionTarget target, Func<bool> offered)
    {
        if (_dialogOpen || !_owner.IsCurrent || !offered() || _host.XamlRoot == null) return;
        _dialogOpen = true;
        try { await new AllowCollectionDialog(_owner, target) { XamlRoot = _host.XamlRoot }.ShowAsync(); }
        finally { _dialogOpen = false; }
    }

    /// <summary>An entry's action: nothing once the surface stopped offering it, and a failed read is told, not thrown from an event handler.</summary>
    internal async Task RunAsync(Func<bool> offered, Func<Task> open)
    {
        if (!offered()) return;
        try { await open(); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (_owner.IsCurrent)
        {
            App.Services.GetRequiredService<ToastService>().Error(error, CollectionText.Problem(error));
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
        if (!_owner.IsPrimary) return null;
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
        entry.Click += async (_, _) => await RunAsync(offered, open);
        menu.Items.Add(entry);
        more.Flyout = menu;
        layer.Children.Add(more);

        var over = false; var menuOpen = false;
        void Update()
        {
            more.Visibility = offered() ? Visibility.Visible : Visibility.Collapsed;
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
        Changed += OnChanged;
        card.Unloaded += (_, _) => Changed -= OnChanged;
        // A card built after the answer arrived is already offered.
        Update(); Request();
        return more;
    }
}
