using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Live › Channel collections, the list and the page of one, <c>/admin/live/collections</c> and <c>/:id</c> (official WebUI
/// <c>pages/admin-tv/AdminTvCollections.tsx</c> and <c>AdminTvCollectionDetail.tsx</c> at cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565).
/// <para>
/// <see cref="AdminTvCollectionsController"/> and <see cref="AdminTvCollectionEditorController"/> hold what is read, chosen and saved. The page makes the
/// views of the one it is opened for once, with placeholders where something is still to come, and draws what the model says into them once a turn.
/// </para>
/// </summary>
public sealed partial class AdminTvCollectionsPage : Page, IAdminGutterScrollPage, IAdminNavigationGuard, IAdminPageSuspension
{
    private readonly AdminTvCollectionsStore _store;
    private readonly AdminMonitorAuthority _authority;
    private readonly IAdminRealtimeChannel? _realtime;
    private readonly Grid _root = new();
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    // The shell puts its restart notice into the body: what the page shows has a place of its own in it.
    private readonly StackPanel _body = new();
    private readonly StackPanel _content = new() { Spacing = 24 };
    private readonly TextBlock _announcer = new() { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly AdminTvCollectionTouch _touch = new();
    private readonly AdminLeaveGuard _leave;

    private AdminTvCollectionsController? _list;
    private AdminTvCollectionEditorController? _editor;
    private AdminTvLogos? _logos;
    private IDisposable? _realtimeLease;
    private Func<string, bool> _canOpen = _ => false;
    private AdminRouteRequest _request = new(AdminRoute.TvCollections);
    private ContentDialog? _discarding;
    private double _window;
    private bool _navigated, _active, _queued, _discarded;

    FrameworkElement IAdminGutterScrollPage.ScrollContent => _body;

    /// <summary>What the page holds, for tests and fixtures; the one it is not opened for is null.</summary>
    public AdminTvCollectionsController? List => _list;
    public AdminTvCollectionEditorController? Editor => _editor;
    /// <summary>The placeholders are gone.</summary>
    public bool IsDrawn { get; private set; }

    public AdminTvCollectionsPage() : this(App.Services.GetRequiredService<AdminTvCollectionsStore>(), App.Services.GetRequiredService<AdminMonitorAuthority>(),
        App.Services.GetService<AdminTvChannelsRealtime>()?.Channel) { }

    public AdminTvCollectionsPage(AdminTvCollectionsStore store, AdminMonitorAuthority authority, IAdminRealtimeChannel? realtime = null)
    {
        InitializeComponent();
        (_store, _authority, _realtime) = (store, authority, realtime);
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminTvCollectionsPage");
        _leave = new(() => _editor?.Owner, () => !_discarded && _editor?.RequiresLeaveConfirmation == true, () => _discarded = true);

        _body.Children.Add(_content);
        _scroll.Content = _body;
        SmoothWheelScrolling.Attach(_scroll);
        _root.Children.Add(_scroll);
        AutomationProperties.SetLiveSetting(_announcer, AutomationLiveSetting.Assertive);
        _root.Children.Add(_announcer);
        Content = _root;

        _body.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) Fit(); };
        _body.RegisterPropertyChangedCallback(MarginProperty, (_, _) => Fit());
        // A page that is high enough for what stays at its top may not be so in a lower window.
        SizeChanged += (_, args) => { if (args.NewSize.Height != args.PreviousSize.Height) Fit(); };
        Loaded += (_, _) => { if (_navigated) Activate(); Fit(); };
        Unloaded += (_, _) => { if (!IsLoaded) Deactivate(); };
    }

    private string? CollectionId => _request.Segment(0);

    // --- Coming and going -----------------------------------------------------------

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is AdminRouteRequest { Route: AdminRoute.TvCollections } request) _request = request;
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

    private AdminTvCollectionsModel? Model => _editor ?? (AdminTvCollectionsModel?)_list;

    private void Activate()
    {
        if (_active || !_navigated || !_authority.IsAvailable) return;
        _active = true;
        _logos = new();
        _canOpen = AdminShellPage.CreateHrefProbe();
        // The page is not in the window yet: it is laid out for it from the start all the same.
        _window = Frame?.XamlRoot?.Size.Width is > 0 and var width ? width : _window > 0 ? _window : App.MainWindowInstance?.Bounds.Width ?? AdminTvCollectionsUi.Wide;
        _touch.Fit(_window);
        if (CollectionId == null)
        {
            _list = new(_store);
            _list.Created += OnCreated;
            BuildList();
        }
        else
        {
            _editor = new(_store);
            _editor.FocusAsked += OnFocusAsked;
            _editor.Announced += Announce;
            BuildEditor();
        }
        var model = Model!;
        model.Changed += OnChanged;
        model.Retired += OnRetired;
        model.Toast += Say;
        if (App.MainWindowInstance is { } shown)
        {
            shown.VisibilityChanged += OnWindowVisibilityChanged;
            model.Shown = shown.Visible;
        }
        if (_realtime != null)
        {
            _realtime.EventReceived += OnRealtimeEvent;
            _realtimeLease = _realtime.Subscribe("tv_admin", "tv");
        }
        Start();
    }

    private void Start()
    {
        (_discarded, IsDrawn, _title) = (false, false, null);
        try
        {
            if (_editor != null) _editor.Open(CollectionId!);
            else _list?.Open();
        }
        catch (MonitorAuthorityRetiredException) { } // The shell leaves with the authority.
        Fit();
        // What the list kept, or the placeholders, are on screen with the page.
        Draw();
    }

    private void Deactivate()
    {
        if (!_active) return;
        _active = false;
        EndCollectionMove();
        CancelDrag();
        _menu?.Hide();
        CloseDialog();
        if (App.MainWindowInstance is { } window) window.VisibilityChanged -= OnWindowVisibilityChanged;
        if (_realtime != null) _realtime.EventReceived -= OnRealtimeEvent;
        _realtimeLease?.Dispose();
        _realtimeLease = null;
        if (Model is { } model)
        {
            model.Changed -= OnChanged;
            model.Retired -= OnRetired;
            model.Toast -= Say;
            if (_list != null) _list.Created -= OnCreated;
            if (_editor != null)
            {
                _editor.FocusAsked -= OnFocusAsked;
                _editor.Announced -= Announce;
            }
            (_list, _editor) = (null, null);
            model.Suspend();
            model.Dispose();
        }
        _logos?.Dispose();
        _logos = null;
        IsDrawn = false;
        // Nothing that was read or typed stays in a page that is left.
        ClearViews();
    }

    /// <summary>Takes every view out of the page, so that it is made again from its placeholders.</summary>
    private void ClearViews()
    {
        _content.Children.Clear();
        if (_saveBar != null) _root.Children.Remove(_saveBar.Root);
        if (_pinned != null) _root.Children.Remove(_pinned.Root);
        _root.Children.Remove(_dragLayer);
        (_saveBar, _pinned) = (null, null);
    }

    private void OnRetired()
    {
        if (!_active) return;
        EndCollectionMove();
        CancelDrag();
        _menu?.Hide();
        CloseDialog();
        ClearViews();
        if (_editor != null) BuildEditor();
        else BuildList();
        if (_authority.IsAvailable) Start();
        else IsDrawn = false;
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (Model is { } model) model.Shown = args.Visible;
    }

    private void OnRealtimeEvent(string channel, string name, JsonElement data)
    {
        if ((channel, name) is not ("tv_admin", "tv.admin_lineup_changed" or "tv.source_updated")
            and not ("tv", "tv.guide_changed" or "tv.collections_changed")) return;
        DispatcherQueue.TryEnqueue(() => { if (_active) Model?.LineupChanged(); });
    }

    // --- Leaving ------------------------------------------------------------------------

    /// <summary>A save, a reload or a delete is on its way: leaving would cut it off, so the page stays until it is answered, without a question.</summary>
    private bool Stays => _editor is { Owner: { IsCurrent: true } } editor && (editor.IsBusy || editor.IsDeleting)
        || _list is { Owner: { IsCurrent: true }, Creating.IsWorking: true } or { Owner.IsCurrent: true, WritingOrder: true };

    public bool RequiresLeaveConfirmation => Stays || _leave.RequiresConfirmation;

    public Task<bool> CanLeaveAsync() => Stays ? Task.FromResult(false)
        : _leave.CanLeaveAsync(owner => AdminSettingsUi.ConfirmDiscardAsync(this, owner, () => _dialog?.Dialog ?? _discarding, dialog => _discarding = dialog));

    private void Go(string href)
    {
        if (_active) AdminShellPage.TryOpenHref(href);
    }

    private bool CanOpen(string href) => _canOpen(href);

    // The dialog that made it is gone first.
    private void OnCreated(string id) => DispatcherQueue.TryEnqueue(() => Go(AdminTvCollectionLinks.Collection(id)));

    /// <summary>Goes on to the list from a collection that is gone: Back does not lead to it again.</summary>
    private void LeaveDeleted()
    {
        var (frame, left) = (Frame, _request);
        Go(AdminTvCollectionLinks.List);
        if (frame == null || ReferenceEquals(frame.Content, this)) return;
        var stack = frame.BackStack;
        if (stack.Count > 0 && stack[stack.Count - 1].Parameter is AdminRouteRequest last && last.Route == left.Route && last.Segments.SequenceEqual(left.Segments)) stack.RemoveAt(stack.Count - 1);
    }

    private static void Say(AdminTvListToast toast)
    {
        if (App.Services.GetService<ToastService>() is not { } toasts) return;
        switch (toast.Kind)
        {
            case AdminTvToastKind.Error: toasts.Error(toast.Message); break;
            case AdminTvToastKind.Warning: toasts.Warning(toast.Message); break;
            default: toasts.Success(toast.Message); break;
        }
    }

    /// <summary>Tells a screen reader what happened to a row.</summary>
    private void Announce(string text) => AdminSettingsUi.UpdateLiveText(_announcer, text);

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
        if (!_active) return;
        try
        {
            if (_editor is { } editor) DrawEditor(editor);
            else if (_list is { } list) DrawList(list);
            SyncDialog();
        }
        // Neither a dispatcher callback nor a navigation must throw into WinUI's message loop.
        catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv collections draw"); }
    }

    private void Fit()
    {
        var window = XamlRoot?.Size.Width is > 0 and var width ? width : _window;
        if (window <= 0 || !_active) return;
        _window = window;
        _touch.Fit(window);
        if (_editor != null) FitEditor(window);
        else FitList(window);
        Queue();
    }

    /// <summary>Runs once what was asked for is drawn.</summary>
    private void AfterDraw(Action then) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (_active) then(); });
}
