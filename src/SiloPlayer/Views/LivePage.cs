using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

/// <param name="Browse">The address to open at; null for a plain visit.</param>
/// <param name="ProfileId">The profile the address was made for: another one starts from its own choices.</param>
public sealed record LivePageArgs(string? Browse, string? ProfileId)
{
    internal LiveDockEntry? Dock { get; init; }
}

/// <summary>
/// Live TV (WebUI <c>pages/tv/LiveTV.tsx</c>). The page is retained: a return shows it as it was left, at the same place, and
/// reads again only what is out of date. Where the profile has no live TV it says so instead.
/// </summary>
public sealed partial class LivePage : Page
{
    private readonly LiveTvCapabilityStore _capability;
    private readonly SiloApiClient _client;
    private readonly Grid _root = new();
    private LiveBrowserView? _browser;
    private FrameworkElement? _unavailable;
    private CancellationTokenSource? _asking;
    private LivePageArgs? _entry;
    private LiveBrowse _opening = LiveBrowse.Everything;
    private LiveDockEntry? _openingDock;
    private bool _navigated, _failed, _shown = true;

    public LivePage()
    {
        InitializeComponent();
        _capability = App.Services.GetRequiredService<LiveTvCapabilityStore>();
        _client = App.Services.GetRequiredService<SiloApiClient>();
        NavigationCacheMode = NavigationCacheMode.Required;
        Background = LiveUi.Resource("AppBackgroundBrush");
        Content = _root;
        AppLocalization.Register(this, () =>
        {
            AppLocalization.ApplyDirection(this);
            if (_unavailable != null) ShowUnavailable(_failed);
        });
    }

    /// <summary>Whether anybody can see the page: a picture that fills the window covers it. While covered it reads nothing.</summary>
    internal void SetShown(bool shown)
    {
        if (_shown == shown) return;
        _shown = shown;
        Follow();
    }

    /// <summary>The Full Guide is shown: it takes the sidebar's room, as a title's page does.</summary>
    internal bool WantsRoom => _browser is { View: LiveView.Guide } && _capability.IsAvailable;
    /// <summary><see cref="WantsRoom"/> may have changed while the page is open.</summary>
    internal event Action? RoomChanged;

    /// <summary>Whether a visit opens on the Full Guide. Asked as the page is gone to, before it is drawn: it is not drawn wide and then moved.</summary>
    internal bool OpensOnGuide(NavigationEventArgs e)
    {
        if (!_capability.IsAvailable) return false;
        if (_browser != null && e.NavigationMode == NavigationMode.Back) return WantsRoom;
        var profile = _client.CaptureIdentityContext().ProfileId;
        var args = e.Parameter as LivePageArgs;
        var asked = args?.Browse == null || args.ProfileId != null && args.ProfileId != profile ? null : LiveBrowse.Parse(args.Browse).View;
        return (asked ?? LiveGuidePreferences.Get(App.Services.GetRequiredService<SettingsService>().Load(), _client.BaseUrl, profile).View) == LiveView.Guide;
    }

    internal Task CatchUpAfterReconnectAsync() => _browser?.CatchUpAfterReconnectAsync() ?? Task.CompletedTask;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _navigated = true;
        _capability.Changed += OnCapability;
        var args = e.Parameter as LivePageArgs;
        var owned = args == null || (args.ProfileId == null && args.Dock == null) || args.ProfileId == _client.CaptureIdentityContext().ProfileId;
        _openingDock = owned ? args?.Dock : null;
        var browse = owned ? _openingDock?.CurrentBrowse ?? LiveBrowse.Parse(args?.Browse) : LiveBrowse.Everything;
        if (_browser != null)
        {
            // Back shows the page as it was left. A new visit, or a way back to another entry, goes where it says: a plain one
            // to what the profile left the page on, without the search and the type, which are passing choices.
            var back = e.NavigationMode is NavigationMode.Back or NavigationMode.Forward && Equals(args, _entry);
            if (!back) _browser.Open(browse, _openingDock);
        }
        _entry = args;
        _opening = browse;
        Follow();
        if (!_capability.IsAvailable) _ = AskAsync(fresh: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // A refresh continues the same visit, even if capabilities haven't allowed its first browser to open yet.
        if (_entry?.Dock is { } dock && !App.Services.GetRequiredService<NavigationService>().IsRefreshingCurrentEntry)
            dock.DiscardChoices();
        if (_openingDock != null && _browser != null && _browser.ProfileId == _entry?.ProfileId)
            _openingDock.CurrentBrowse = _browser.CurrentBrowse;
        _navigated = false;
        _asking?.Cancel();
        _asking = null;
        _capability.Changed -= OnCapability;
        Follow();
        base.OnNavigatedFrom(e);
    }

    // Raised on any thread.
    private void OnCapability() => DispatcherQueue.TryEnqueue(() => { if (_navigated) Follow(); });

    /// <summary>Shows the page while the profile has live TV, or that it has not, and runs it while somebody sees it.</summary>
    private void Follow()
    {
        if (!_navigated)
        {
            _browser?.Deactivate();
            return;
        }
        if (_capability.IsAvailable)
        {
            if (_browser == null)
            {
                _browser = new LiveBrowserView(_opening, entry: _openingDock);
                _browser.ViewSwitched += () => RoomChanged?.Invoke();
            }
            if (!_root.Children.Contains(_browser))
            {
                _root.Children.Clear();
                _unavailable = null;
                _root.Children.Add(_browser);
                RoomChanged?.Invoke();
            }
            if (_shown) _browser.Activate();
            else _browser.Deactivate();
            return;
        }
        _browser?.Deactivate();
        // Not known yet: nothing is said until it is.
        if (_capability.Current != null) ShowUnavailable(failed: false);
    }

    private async Task AskAsync(bool fresh)
    {
        _asking?.Cancel();
        var asking = _asking = new CancellationTokenSource();
        var owner = _client.CaptureIdentityContext();
        var access = _client.CaptureContext().AccessGeneration;
        try
        {
            if (fresh) await _capability.GetFreshAsync(asking.Token);
            else await _capability.GetAsync(asking.Token);
        }
        catch (Exception)
        {
            if (!asking.IsCancellationRequested && _navigated && _client.IsCurrentIdentityContext(owner)
                && access == _client.CaptureContext().AccessGeneration && !_capability.IsAvailable) ShowUnavailable(failed: true);
            return;
        }
        if (!asking.IsCancellationRequested && _navigated) Follow();
    }

    private void ShowUnavailable(bool failed)
    {
        _failed = failed;
        var navigation = App.Services.GetRequiredService<NavigationService>();
        var live = LiveStrings.Get("web.tv.title", "Live");
        var icon = LiveIcon.Create(failed ? "circle-alert" : "search-x", 40, LiveUi.Resource("SecondaryTextBrush"));
        (icon.Opacity, icon.HorizontalAlignment) = (.5, HorizontalAlignment.Center);
        var title = LiveUi.Text(24, FontWeights.SemiBold, lineHeight: 32, lines: 3);
        title.Text = LiveStrings.Get("web.tv.unavailable.title", $"{live} isn\u2019t available", ("label", live));
        var body = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20, lines: 5);
        body.Text = LiveStrings.Get("web.tv.unavailable.body", "It is turned off on this server, or this profile has no channels.");
        (title.TextAlignment, body.TextAlignment, body.MaxWidth) = (TextAlignment.Center, TextAlignment.Center, 448);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        void Add(string text, bool first, Action press)
        {
            var button = new Button { Content = text, Style = LiveUi.StyleOf(first ? "AccentButtonStyle" : "OutlineButtonStyle") };
            button.Click += (_, _) => press();
            actions.Children.Add(button);
        }
        if (failed) Add(LiveStrings.Get("common.tryAgain", "Try again"), true, () => _ = AskAsync(fresh: true));
        if (navigation.CanGoBack) Add(LiveStrings.Get("common.back", "Back"), !failed, navigation.GoBack);
        Add(LiveStrings.Get("web.shell.pageUnavailable.goHome", "Go home"), actions.Children.Count == 0, () => navigation.Navigate<HomePage>());
        RoomChanged?.Invoke();
        _unavailable = new StackPanel { Spacing = 24, Padding = new(24), VerticalAlignment = VerticalAlignment.Center, Children = { icon, new StackPanel { Spacing = 8, Children = { title, body } }, actions } };
        _root.Children.Clear();
        _root.Children.Add(_unavailable);
    }
}
