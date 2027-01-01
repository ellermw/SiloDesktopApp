using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using PageUi = SiloPlayer.Views.Admin.Tv.AdminTvChannelPageUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The page of one channel, <c>/admin/live/channels/new</c> and <c>/:id</c> (official WebUI <c>pages/admin-tv/AdminTvChannelEditor.tsx</c> and
/// <c>LiveChannelEditor.tsx</c> at cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565).
/// <para>
/// <see cref="AdminTvChannelPageController"/> holds what is read, typed and saved. The page has a form of a virtual or of a live channel, made once with
/// placeholders where something is still to come, and draws what the controller says into it, once a turn.
/// </para>
/// </summary>
public sealed partial class AdminTvChannelPage : Page, IAdminGutterScrollPage, IAdminNavigationGuard, IAdminPageSuspension, IAdminTvChannelPageHost
{
    private const string ListHref = "/admin/live/channels", New = "new";
    /// <summary>What stands beside the channel is waited for this long after it, so that nothing of it moves the form.</summary>
    private static readonly TimeSpan RevealAfter = TimeSpan.FromMilliseconds(700);

    /// <summary>What the placeholders of a channel need room for, for as long as the same administrator is signed in.</summary>
    private static readonly Dictionary<string, AdminTvChannelPageExpected> Known = new(StringComparer.Ordinal);
    private static long KnownEpoch;

    private readonly AdminTvChannelPageApi _api;
    private readonly AdminMonitorAuthority _authority;
    private readonly IAdminTvScheduleSectionFactory? _schedules;
    private readonly Grid _root = new();
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    // The shell puts its restart notice into the body: what the page shows has a place of its own in it.
    private readonly StackPanel _body = new() { Padding = new(0, 0, 0, AdminTvChannelPageSaveBar.Room) };
    private readonly Grid _slot = new();
    private readonly StackPanel _unavailable = new() { Spacing = 24, Padding = new(0, 64, 0, 64), Visibility = Visibility.Collapsed };
    private readonly Grid _unavailableIcon = new() { HorizontalAlignment = HorizontalAlignment.Center, Opacity = .5 };
    private readonly TextBlock _unavailableTitle = Kit.Text("", 24), _unavailableText = Kit.Text("", muted: true);
    private readonly Button _retry, _all;
    private readonly TextBlock _loading = Kit.Polite(new TextBlock { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
    private readonly AdminTvChannelPageTouch _touch = new();
    private readonly AdminTvChannelPageSaveBar _saveBar;
    private readonly DispatcherQueueTimer _reveal;
    private readonly AdminLeaveGuard _leave;

    private AdminTvChannelPageController? _controller;
    private AdminTvChannelPageForm? _form;
    private AdminTvLogos? _logos;
    private AdminRouteRequest _request = new(AdminRoute.TvChannelEditor) { Segments = [New] };
    private AdminRouteRequest? _moved;
    private Func<string, bool> _canOpen = _ => false;
    private ContentDialog? _discarding;
    private AdminTvChannelPageState? _drawnState;
    private string? _title;
    private double _window;
    private bool _navigated, _active, _queued, _waited, _started, _discarded;

    FrameworkElement IAdminGutterScrollPage.ScrollContent => _body;
    AdminTvLogos? IAdminTvChannelPageHost.Logos => _logos;

    /// <summary>The channel as it is held, for tests and fixtures.</summary>
    public AdminTvChannelPageController? Controller => _controller;
    /// <summary>The placeholders are gone.</summary>
    public bool IsDrawn => _form?.IsDrawn == true || _unavailable.Visibility == Visibility.Visible;

    /// <summary>Opens the picker of the computer; a fixture puts an image in its place.</summary>
    internal static Func<AdminTvChannelImage, CancellationToken, Task<AdminTvPickedImage?>> PickImage { get; set; } = PickImageAsync;

    public AdminTvChannelPage() : this(App.Services.GetRequiredService<AdminTvChannelPageApi>(), App.Services.GetRequiredService<AdminMonitorAuthority>()) { }

    public AdminTvChannelPage(AdminTvChannelPageApi api, AdminMonitorAuthority authority)
    {
        InitializeComponent();
        (_api, _authority, _schedules) = (api, authority, App.Services.GetService<IAdminTvScheduleSectionFactory>());
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminTvChannelPage");
        _leave = new(() => _controller?.Owner, () => !_discarded && _controller?.IsDirty == true, () =>
        {
            _controller?.CancelImagePick();
            _discarded = true;
        });
        _reveal = DispatcherQueue.CreateTimer();
        _reveal.Interval = RevealAfter;
        _reveal.IsRepeating = false;
        _reveal.Tick += (_, _) => { _waited = true; Queue(); };

        _unavailableTitle.FontWeight = FontWeights.SemiBold;
        _unavailableTitle.LineHeight = 32;
        AutomationProperties.SetHeadingLevel(_unavailableTitle, AutomationHeadingLevel.Level1);
        Kit.Named(_unavailableTitle, "TvChannelPageUnavailable");
        _unavailableText.MaxWidth = 448;
        AutomationProperties.SetLiveSetting(_unavailableText, AutomationLiveSetting.Assertive);
        foreach (var text in new[] { _unavailableTitle, _unavailableText })
        {
            text.TextAlignment = TextAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
        }
        _retry = _touch.Add(Kit.Action(Text.T("common.tryAgain"), "TvChannelPageRetry", style: "AccentButtonStyle", height: 36));
        _retry.Click += (_, _) => { if (_controller is { } controller) _ = controller.RetryLoadAsync(); };
        _all = _touch.Add(Kit.Action(Text.T("channels.all"), "TvChannelPageAll", height: 36));
        _all.Click += (_, _) => Go(ListHref);
        foreach (var button in new[] { _retry, _all }) button.HorizontalAlignment = HorizontalAlignment.Center;
        _unavailable.Children.Add(_unavailableIcon);
        _unavailable.Children.Add(new StackPanel { Spacing = 8, Children = { _unavailableTitle, _unavailableText } });
        _unavailable.Children.Add(_retry);
        _unavailable.Children.Add(_all);

        _saveBar = new(Discard, () => { if (_controller is { } controller) _ = controller.SaveAsync(); }, _touch);
        _body.Children.Add(_slot);
        _body.Children.Add(_unavailable);
        _scroll.Content = _body;
        _root.Children.Add(_scroll);
        _root.Children.Add(_saveBar.Root);
        _root.Children.Add(_loading);
        Content = _root;

        _body.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) Fit(); };
        _body.RegisterPropertyChangedCallback(MarginProperty, (_, _) => Fit());
        Loaded += (_, _) => { Fit(); if (_navigated) Activate(); Queue(); };
        Unloaded += (_, _) => { if (!IsLoaded) Deactivate(); };
    }

    /// <summary>What the list knows of a channel before its page is opened.</summary>
    internal static void Expect(AdminTvListChannel channel, IReadOnlyList<AdminTvListCollection>? offered)
    {
        var known = Recall(App.Services.GetRequiredService<AdminMonitorAuthority>());
        known[channel.Id] = AdminTvChannelPageExpected.Of(channel, offered, known.GetValueOrDefault(channel.Id));
    }

    private static Dictionary<string, AdminTvChannelPageExpected> Recall(AdminMonitorAuthority authority)
    {
        var epoch = authority.Epoch;
        if (epoch != KnownEpoch) Known.Clear();
        KnownEpoch = epoch;
        return Known;
    }

    private string? ChannelId => _request.Segment(0) is { } id && id != New ? id : null;

    // --- Coming and going -----------------------------------------------------------

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is AdminRouteRequest { Route: AdminRoute.TvChannelEditor } request) _request = request;
        _navigated = true;
        Activate();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        _navigated = false;
        Deactivate();
        base.OnNavigatedFrom(args);
    }

    /// <summary>The whole Admin area is left: every request and question ends, and nothing goes on from here.</summary>
    public void SuspendAdminPage()
    {
        _navigated = false;
        Deactivate();
    }

    private void Activate()
    {
        if (_active || !_navigated || !_authority.IsAvailable) return;
        _active = true;
        _logos = new();
        _canOpen = AdminShellPage.CreateHrefProbe();
        var controller = _controller = new(_api, _authority);
        controller.CreateSchedule = Schedule;
        controller.Changed += OnChanged;
        controller.Retired += OnRetired;
        controller.Toast += Say;
        controller.Moved += OnMoved;
        controller.FocusAsked += OnFocusAsked;
        if (App.MainWindowInstance is { } window)
        {
            window.VisibilityChanged += OnWindowVisibilityChanged;
            controller.Shown = window.Visible;
            // The page is not in the window yet: it is laid out for it from the start all the same.
            if (_window <= 0) _window = window.Bounds.Width;
        }
        Start(controller);
    }

    private void Start(AdminTvChannelPageController controller)
    {
        _reveal.Stop();
        (_waited, _started, _discarded, _moved, _drawnState, _title) = (false, false, false, null, null, null);
        Make(ChannelId is { } id ? Recall(_authority).GetValueOrDefault(id) : null);
        Kit.Show(_slot, true);
        Kit.Show(_unavailable, false);
        try { controller.Open(ChannelId); }
        catch (MonitorAuthorityRetiredException) { } // The shell leaves with the authority.
        // A new channel has nothing to wait for: it is on screen with the page.
        Draw();
    }

    /// <summary>Puts a form with its placeholders in the page.</summary>
    private void Make(AdminTvChannelPageExpected? expected)
    {
        if (_controller is not { } controller) return;
        expected ??= new();
        _form = expected.IsLive ? new AdminTvChannelPageLive(this, controller, expected)
            : new AdminTvChannelPageVirtual(this, controller, expected, ChannelId == null, _schedules != null);
        if (_window > 0) _form.Fit(_window);
        _slot.Children.Clear();
        _slot.Children.Add(_form.Root);
    }

    private IAdminTvScheduleDraft? Schedule(AdminTvScheduleStart start) => _schedules == null ? null
        : new AdminTvChannelPageSchedule(_schedules.Create(new(start.Owner, start.ChannelId, start.StoredRule, start.Airing, start.ChannelId == null ? _request.Get("preset") : null)));

    private void Deactivate()
    {
        if (!_active) return;
        _active = false;
        _reveal.Stop();
        CloseDialog();
        if (App.MainWindowInstance is { } window) window.VisibilityChanged -= OnWindowVisibilityChanged;
        if (_controller is { } controller)
        {
            controller.Changed -= OnChanged;
            controller.Retired -= OnRetired;
            controller.Toast -= Say;
            controller.Moved -= OnMoved;
            controller.FocusAsked -= OnFocusAsked;
            _controller = null;
            controller.Suspend();
            controller.Dispose();
        }
        _logos?.Dispose();
        _logos = null;
        // Nothing that was read or typed stays in a page that is left.
        _form = null;
        _slot.Children.Clear();
        Kit.Show(_saveBar.Root, false);
    }

    private void OnRetired()
    {
        if (!_active || _controller is not { } controller) return;
        CloseDialog();
        if (_authority.IsAvailable) Start(controller);
        else Make(new(_form?.IsLive == true));
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (_controller != null) _controller.Shown = args.Visible;
    }

    // --- Leaving ------------------------------------------------------------------------

    /// <summary>A save, a reload or a delete is on its way: leaving would cut it off, so the page stays until it is answered, without a question.</summary>
    private bool Stays => _controller is { Owner: { IsCurrent: true } } controller && (controller.IsBusy || controller.IsDeleting);

    public bool RequiresLeaveConfirmation => Stays || _leave.RequiresConfirmation;

    public Task<bool> CanLeaveAsync() => Stays ? Task.FromResult(false)
        : _leave.CanLeaveAsync(owner => AdminSettingsUi.ConfirmDiscardAsync(this, owner, () => _dialog?.Dialog ?? _discarding, dialog => _discarding = dialog));

    /// <summary>The bar's second button: Discard, or Cancel, which leaves the page of a channel that is not created.</summary>
    private void Discard()
    {
        if (_controller is not { } controller) return;
        if (controller.IsNew) Go(ListHref);
        else controller.Discard();
    }

    // --- Going elsewhere ---------------------------------------------------------------

    bool IAdminTvChannelPageHost.CanOpen(string href) => _canOpen(href);
    void IAdminTvChannelPageHost.Open(string href) => Go(href);
    void IAdminTvChannelPageHost.Redraw() => Queue();

    private void Go(string href)
    {
        if (_active) AdminShellPage.TryOpenHref(href);
    }

    /// <summary>Goes on to the list from a channel that is gone: Back does not lead to it again.</summary>
    private void LeaveDeleted()
    {
        var (frame, left) = (Frame, _request);
        AdminShellPage.TryOpenHref(ListHref);
        if (frame == null || ReferenceEquals(frame.Content, this)) return;
        var stack = frame.BackStack;
        if (stack.Count > 0 && stack[stack.Count - 1].Parameter is AdminRouteRequest last && last.Route == left.Route && last.Segments.SequenceEqual(left.Segments)) stack.RemoveAt(stack.Count - 1);
    }

    /// <summary>The channel that was created here has an address of its own. The page goes on as it is.</summary>
    private void OnMoved(string id)
    {
        _request = _moved = new(AdminRoute.TvChannelEditor) { Segments = [id] };
        if (_controller is { } controller) KeepAddress(controller);
        Queue();
    }

    private void Say(AdminTvListToast toast)
    {
        if (App.Services.GetService<ToastService>() is not { } toasts) return;
        switch (toast.Kind)
        {
            case AdminTvToastKind.Error: toasts.Error(toast.Message); break;
            case AdminTvToastKind.Warning: toasts.Warning(toast.Message); break;
            default: toasts.Success(toast.Message); break;
        }
    }

    // --- Drawing -------------------------------------------------------------------------

    private void OnChanged()
    {
        // Something is typed after "Discard" was answered and the page stayed: it is asked about again.
        _discarded = false;
        Queue();
    }

    /// <summary>Changes that come together are drawn together, once, on the next turn.</summary>
    private void Queue()
    {
        if (_queued || !_active) return;
        _queued = DispatcherQueue.TryEnqueue(() =>
        {
            _queued = false;
            Draw();
        });
    }

    private void Draw()
    {
        try { DrawAll(); }
        // Neither a dispatcher callback nor a navigation must throw into WinUI's message loop.
        catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv channel page draw"); }
    }

    private void DrawAll()
    {
        if (!_active || _controller is not { } controller) return;
        var state = controller.State;
        var was = _drawnState;
        _drawnState = state;
        // Another try starts from the placeholders again.
        if (state == AdminTvChannelPageState.Loading && was is AdminTvChannelPageState.Failed or AdminTvChannelPageState.NotFound) Make(new(_form?.IsLive == true));
        var unavailable = state is AdminTvChannelPageState.NotFound or AdminTvChannelPageState.Failed;
        Kit.Show(_slot, !unavailable);
        Kit.Show(_unavailable, unavailable);
        AdminSettingsUi.UpdateLiveText(_loading, state == AdminTvChannelPageState.Loading ? Text.T("channels.loadingOne") : "");
        if (unavailable) DrawUnavailable(controller);
        if (state != AdminTvChannelPageState.Ready)
        {
            Kit.Show(_saveBar.Root, false);
            SyncDialog();
            return;
        }
        // As it is stored, not as it is typed.
        if (controller.Channel is { } channel && !controller.IsDirty) Recall(_authority)[channel.Id] = AdminTvChannelPageExpected.Of(controller, channel);
        if (_form?.IsLive != controller.IsLive) Make(controller.Channel is { } read ? Recall(_authority).GetValueOrDefault(read.Id) ?? new(controller.IsLive) : new());
        if (_form is not { } form) return;
        if (!form.IsDrawn)
        {
            if (!controller.IsNew && !controller.IsSettled && !_waited)
            {
                if (!_reveal.IsRunning) _reveal.Start();
                return;
            }
            _reveal.Stop();
            form.Reveal();
        }
        else form.Draw();
        _saveBar.Draw(controller);
        KeepAddress(controller);
        SyncDialog();
        if (controller is { IsDeleted: true, IsDeleting: false } && _dialog == null) { LeaveDeleted(); return; }
        if (_started || !IsLoaded) return;
        _started = true;
        if (controller.IsNew && form is AdminTvChannelPageVirtual made) MoveFocus(made.Start);
    }

    private void DrawUnavailable(AdminTvChannelPageController controller)
    {
        var missing = controller.State == AdminTvChannelPageState.NotFound;
        Kit.SetText(_unavailableTitle, Text.T(missing ? "channels.notFoundTitle" : "channels.loadFailedTitle"));
        AdminSettingsUi.UpdateLiveText(_unavailableText, missing ? Text.T("channels.notFoundDescription") : controller.LoadError);
        _unavailableIcon.Children.Clear();
        _unavailableIcon.Children.Add(Kit.Decorative(PageUi.Icon(missing ? "search-x" : "circle-alert", 40, Kit.Muted)));
        Kit.Show(_retry, !missing);
        Kit.Show(_all, missing);
    }

    private void KeepAddress(AdminTvChannelPageController controller)
    {
        // The shell knows the page once it is on screen.
        if (_moved is { } moved && AdminShellPage.TryReplace(this, moved))
        {
            (_moved, _request) = (null, moved);
            // It has given the window the title of the route again.
            _title = null;
        }
        if (_title == controller.Title || !IsLoaded) return;
        _title = controller.Title;
        App.MainWindowInstance?.SetDynamicTitle(_title);
    }

    private void Fit()
    {
        var window = XamlRoot?.Size.Width is > 0 and var width ? width : _body.ActualWidth;
        if (window <= 0) return;
        _window = window;
        _touch.Fit(window);
        _form?.Fit(window);
        _saveBar.Fit(_body.Margin, window);
        Queue();
    }

    // --- The keyboard -----------------------------------------------------------------------

    private void OnFocusAsked(AdminTvChannelFocus where) => MoveFocus(() => _form?.Find(where));

    /// <summary>Moves the keyboard once what was asked for is drawn, and puts it in the middle of the page, clear of the bar.</summary>
    private void MoveFocus(Func<Control?> target) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (!_active || _form is not { IsDrawn: true } || target() is not { } control) return;
        // A section that was only just opened has no places in it yet.
        control.UpdateLayout();
        control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5 });
        control.Focus(FocusState.Keyboard);
    });
}
