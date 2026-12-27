using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using A = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The live Activity tab in Insights. Both layouts use the shared sessions store and command authority.
/// </summary>
public sealed partial class AdminActivityPage : UserControl
{
    /// <summary>Official container boundaries: 62rem, or 70rem with the Route column.</summary>
    public const double WideTableMinWidth = 992;
    public const double WideTableWithRouteMinWidth = 1120;
    private double CurrentTableMinWidth => ShowRoute ? WideTableWithRouteMinWidth : WideTableMinWidth;
    private AdminActivityLayout? _savedLayout;
    private AdminActivityLayout? _automaticLayout;
    public AdminActivityLayout Layout => _savedLayout ?? _automaticLayout ?? AdminActivityLayout.Table;
    private SettingsService? _settings;
    private Func<Task>? _refreshHost;

    private readonly ServerActivityStore? _store;
    private readonly AdminMonitorAuthority? _authority;
    private readonly AdminMonitorApi? _api;
    private readonly ToastService? _toasts;
    private readonly AdminActivityListState _list = new();
    private readonly AdminActivityIpLookup? _ipLookup;
    private readonly AdminLivePositionClock _livePositions;
    private readonly Dictionary<string, RowState> _rowStates = new(StringComparer.Ordinal);
    private readonly StackPanel _page = new() { Spacing = 16 };
    private readonly StackPanel _summaryHost = new() { Spacing = 4 };
    private StackPanel _realtimeHost = new();
    private readonly StackPanel _ipLookupHost = new();
    private readonly StackPanel _filterHost = new();
    private readonly StackPanel _tableHost = new();
    private readonly TextBox _searchBox = new();
    private readonly TextBox _ipBox = new();
    private ServerActivitySnapshot _snapshot = ServerActivitySnapshot.Empty;
    private MonitorAuthorityLease? _lease;
    private IDisposable? _reads;
    private bool _active;
    private bool _navigated;
    private ContentDialog? _messageDialog;
    private TextBox? _messageDraft;
    private string? _messageSessionId;
    private bool _refreshing;
    private bool _ipOpen;
    private bool _wasHidden;
    private double _tableWidth;
    private int _viewportBand = -1;
    private int _cardColumns = 1;
    private double ActivityViewportWidth => XamlRoot?.Size.Width ?? ActualWidth;

    public AdminActivityPage()
    {
        InitializeComponent();
        var time = TimeProvider.System;
        try
        {
            _store = App.Services.GetService<ServerActivityStore>();
            _authority = App.Services.GetService<AdminMonitorAuthority>();
            _api = App.Services.GetService<AdminMonitorApi>();
            _toasts = App.Services.GetService<ToastService>();
            _settings = App.Services.GetService<SettingsService>();
            _live = App.Services.GetService<AdminLiveViewersStore>();
            _savedLayout = AdminActivityLayoutRules.Parse(_settings?.Load().AdminActivityLayout);
            time = App.Services.GetService<TimeProvider>() ?? time;
        }
        catch (InvalidOperationException) { }
        _livePositions = new(time, () => IsLoaded && _active && _lease?.IsCurrent == true);
        if (_api != null)
        {
            _ipLookup = new AdminActivityIpLookup(_api);
            _ipLookup.Changed += () => DispatcherQueue?.TryEnqueue(RenderIpLookup);
        }
        Content = _page;
        _page.Children.Add(new Border { Child = _filterHost, CornerRadius = new(16), Background = A.Solid(A.Surface) });
        _filterHost.Margin = new(12);
        _page.Children.Add(_summaryHost);
        BuildLive();
        _page.Children.Add(_liveHost);
        _page.Children.Add(_tableHost);
        _tableHost.SizeChanged += (_, e) =>
        {
            var wasWide = IsWideTable;
            _tableWidth = e.NewSize.Width;
            var columns = Math.Max(1, (int)((_tableWidth + 12) / (336 + 12)));
            var cardsChanged = _cardColumns != columns;
            _cardColumns = columns;
            if (cardsChanged) ArrangeLiveCards();
            if (Layout == AdminActivityLayout.Cards ? cardsChanged : wasWide != IsWideTable) RenderTable();
        };
        SizeChanged += (_, _) =>
        {
            var width = ActivityViewportWidth;
            var band = width >= 1024 ? 2 : width >= 640 ? 1 : 0;
            _page.Spacing = 16;
            if (_viewportBand == band) return;
            _viewportBand = band;
            if (_searchHost != null && _filterRow != null) _searchHost.Width = SearchBoxWidth(width, _filterRow.ActualWidth);
            if (_active) RenderTable();
        };
        BuildFilterControls();
        Loaded += (_, _) => { if (_navigated) Activate(); _livePositions.Resume(); SyncLiveClock(); };
        Unloaded += (_, _) =>
        {
            _livePositions.Stop();
            _liveClock.Stop();
            DispatcherQueue.TryEnqueue(() => { if (!IsLoaded) Deactivate(clearVisuals: false); });
        };
    }

    /// <summary>Test seam: the rows currently rendered, in order.</summary>
    public IReadOnlyList<string> RenderedSessionIds { get; private set; } = [];
    public bool IsWideTable => _tableWidth >= CurrentTableMinWidth;

    internal void HostInInsights(Grid root, ScrollViewer scroll, Func<Task> refresh)
    {
        _refreshHost = refresh;
        _detailsSheet = new LogsDetailSheet(scroll, 576);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_detailsSheet, "AdminActivityCardDetails");
        _detailsSheet.Closed += OnCardDetailsClosed;
        root.Children.Add(_detailsSheet);
        _navigated = true;
        if (IsLoaded) Activate();
    }

    internal void ChooseLayout(AdminActivityLayout layout)
    {
        _savedLayout = layout;
        if (_settings != null)
        {
            var settings = _settings.Load();
            settings.AdminActivityLayout = layout.Wire();
            try { _settings.Save(settings); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        CloseCardDetails();
        RefreshListViews();
    }

    private void Activate()
    {
        if (_active) return;
        _active = true;
        if (_store != null) _store.Changed += OnStoreChanged;
        if (_authority != null) _authority.AvailabilityChanged += OnAvailabilityChanged;
        if (App.MainWindowInstance is { } window)
        {
            window.VisibilityChanged += OnWindowVisibilityChanged;
            window.Activated += OnWindowActivated;
        }
        Recapture();
        AttachLive();
        Render(_store?.Current ?? ServerActivitySnapshot.Empty);
    }

    internal void DetachFromInsights()
    {
        SuspendMonitor(clearVisuals: true);
        if (_detailsSheet?.Parent is Panel root) root.Children.Remove(_detailsSheet);
    }

    internal void SuspendMonitor(bool clearVisuals)
    {
        _navigated = false;
        Deactivate(clearVisuals);
    }

    private void Deactivate(bool clearVisuals)
    {
        if (!_active) return;
        _active = false;
        if (_store != null) _store.Changed -= OnStoreChanged;
        if (_authority != null) _authority.AvailabilityChanged -= OnAvailabilityChanged;
        if (App.MainWindowInstance is { } window)
        {
            window.VisibilityChanged -= OnWindowVisibilityChanged;
            window.Activated -= OnWindowActivated;
        }
        DetachLive();
        RetireLease(clearVisuals);
    }

    private void Recapture()
    {
        RetireLease();
        if (_authority?.IsAvailable != true) return;
        try { _lease = _authority.Capture(); }
        catch (OperationCanceledException) { return; }
        _reads = _store?.AcquireReads();
    }

    private void RetireLease(bool clearVisuals = true)
    {
        _livePositions.Stop();
        if (clearVisuals)
        {
            CloseCardDetails(restoreFocus: false);
            _messageDialog?.Hide();
            _ipDialog?.Hide();
            if (_messageDraft != null) _messageDraft.Text = "";
        }
        _messageDialog = null;
        _messageDraft = null;
        _messageSessionId = null;
        _ipDialog = null;
        _detailsSessionId = null;
        _detailsOpener = null;
        _openingButton = null;
        _snapshot = ServerActivitySnapshot.Empty;
        RetireLive(clearVisuals);
        _list.Search = "";
        _list.ClearFilters();
        _ipOpen = false;
        ShowRoute = false;
        if (clearVisuals)
        {
            _ipBox.Text = "";
            _searchBox.Text = "";
            _summaryHost.Children.Clear();
            _ipLookupHost.Children.Clear();
            _ipResultsHost.Children.Clear();
            _tableHost.Children.Clear();
            ((Border)_filterHost.Parent).Visibility = Visibility.Collapsed;
        }
        RenderedSessionIds = [];
        _reads?.Dispose();
        _reads = null;
        _lease?.Dispose();
        _lease = null;
        _ipLookup?.Reset();
        _rowStates.Clear();
        _refreshing = false;
    }

    private void OnAvailabilityChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (!_active) return;
        Recapture();
        Render(_store?.Current ?? ServerActivitySnapshot.Empty);
    });

    private void OnStoreChanged(ServerActivitySnapshot snapshot) => DispatcherQueue?.TryEnqueue(() =>
    {
        if (!_active) return;
        var current = _store?.Current ?? ServerActivitySnapshot.Empty;
        if (current.Epoch == _snapshot.Epoch && current.IsActingAdmin == _snapshot.IsActingAdmin &&
            current.SessionsLoaded == _snapshot.SessionsLoaded && current.SessionsHaveData == _snapshot.SessionsHaveData &&
            ReferenceEquals(current.Sessions, _snapshot.Sessions) && current.SessionsError == _snapshot.SessionsError &&
            current.Connection == _snapshot.Connection) return;
        Render(current);
    });

    /// <summary>Returning to a visible window after being hidden refreshes once, with the spinner.</summary>
    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (!args.Visible) { _wasHidden = true; return; }
        if (!_wasHidden || _refreshing) return;
        _wasHidden = false;
        _ = RequestRefreshAsync();
    }

    private Task RequestRefreshAsync() => _refreshHost?.Invoke() ?? RefreshAsync();

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_active && args.WindowActivationState != WindowActivationState.Deactivated) RefreshOpenConsoles();
    }

    internal async Task RefreshAsync()
    {
        if (_store == null || _refreshing || _lease is not { } lease) return;
        _refreshing = true;
        if (_snapshot.SessionsError != null) RenderTable();
        try { await Task.WhenAll(_store.RefreshSessionsAsync(), _live?.RefreshAsync() ?? Task.CompletedTask); }
        finally
        {
            if (ReferenceEquals(lease, _lease))
            {
                _refreshing = false;
                if (_snapshot.SessionsError != null) RenderTable();
            }
        }
    }

    // ── Rendering ────────────────────────────────────────────

    private void Render(ServerActivitySnapshot snapshot)
    {
        if (!_active || _lease?.IsCurrent != true || snapshot.Epoch != _lease.Epoch)
            snapshot = ServerActivitySnapshot.Empty;
        if (_messageDialog != null && !snapshot.Sessions.Any(s => s.SessionId == _messageSessionId && s.HasPlaybackControl))
        {
            _messageDialog.Hide();
            if (_messageDraft != null) _messageDraft.Text = "";
        }
        _snapshot = snapshot;
        if (_automaticLayout == null && snapshot.SessionsHaveData)
            _automaticLayout = AdminActivityLayoutRules.Resolve(null, snapshot.Sessions.Count);
        if (_detailsSessionId != null && snapshot.SessionsHaveData && !snapshot.Sessions.Any(s => s.SessionId == _detailsSessionId))
            CloseCardDetails(restoreFocus: false);
        ShowRoute = AdminActivityPresentation.SessionRoutesVary(snapshot.Sessions);
        // Forget per-row state for sessions that ended.
        foreach (var gone in _rowStates.Keys.Except(snapshot.Sessions.Select(s => s.SessionId)).ToArray())
            _rowStates.Remove(gone);
        if (!snapshot.IsActingAdmin || !snapshot.SessionsLoaded || HoldsForLive())
        {
            _liveHost.Visibility = Visibility.Collapsed;
            _summaryHost.Children.Clear();
            _summaryHost.Visibility = Visibility.Collapsed;
            _ipLookupHost.Children.Clear();
            _ipResultsHost.Children.Clear();
            ((Border)_filterHost.Parent).Visibility = Visibility.Collapsed;
            _tableHost.Children.Clear();
            _tableHost.Children.Add(A.Text(AdminText.T("web.admin.activity.page.loading"), 14, A.Muted));
            RenderedSessionIds = [];
            return;
        }
        ((Border)_filterHost.Parent).Visibility = Visibility.Visible;
        RenderIpLookup();
        RenderFilterRow();
        RenderFilterStatus();
        RenderLive();
        RenderTable();
    }

    private string? _announcedStatus;

    /// <summary>Number of times a status change was announced (a test seam; one per distinct status text, never per re-render).</summary>
    public int StatusAnnouncements { get; private set; }

    /// <summary>
    /// The official RealtimeStatus (e130f262d AdminActivity.tsx): one quiet line, a 6px dot (success live, warning connecting, destructive
    /// disconnected) and the state at 12px, px-1. Muted while live; warning and medium weight otherwise so it draws attention only when updates aren't live.
    /// The "Realtime" heading is its tooltip. The line is a polite live region (official <c>role="status"</c>). The header is rebuilt on every render, so a
    /// change is raised on the new element once it is loaded, and only when the status text differs from the last one shown; a re-render with the same
    /// text, and the first status the page shows, raise nothing. (Re-using one element across rebuilt headers crashed the host, so none is kept.)
    /// </summary>
    private FrameworkElement RealtimeStatus(AdminRealtimeConnectionState connection)
    {
        var live = connection == AdminRealtimeConnectionState.Live;
        var text = AdminText.T(connection switch
        {
            AdminRealtimeConnectionState.Live => "web.admin.activity.realtime.live",
            AdminRealtimeConnectionState.Connecting => "web.admin.activity.realtime.connecting",
            _ => "web.admin.activity.realtime.disconnected",
        });
        var label = A.Text(text, 12, live ? A.Muted : A.Warning, live ? FontWeights.Normal : FontWeights.Medium);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(label, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var dot = new Border
        {
            Width = 6, Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center,
            Background = A.Solid(connection switch
            {
                AdminRealtimeConnectionState.Live => A.ToneColor(ActivityTone.Success),
                AdminRealtimeConnectionState.Connecting => A.Warning,
                _ => A.Destructive,
            }),
        };
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, Children = { dot, label } };
        ToolTipService.SetToolTip(status, AdminText.T("web.admin.activity.realtime.heading"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(status, AdminText.T("web.admin.activity.realtime.heading") + ": " + text);
        var changed = _announcedStatus != null && _announcedStatus != text;
        _announcedStatus = text;
        if (changed)
        {
            StatusAnnouncements++;
            RoutedEventHandler? raise = null;
            raise = (_, _) =>
            {
                label.Loaded -= raise;
                if (Microsoft.UI.Xaml.Automation.Peers.AutomationPeer.ListenerExists(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged))
                    Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(label)
                        ?.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged);
            };
            label.Loaded += raise;
        }
        return status;
    }

    // ── IP Lookup ────────────────────────────────────────────

    private ContentDialog? _ipDialog;
    private Button? _ipSubmit;
    private readonly StackPanel _ipResultsHost = new() { Spacing = 8 };

    private async Task ShowIpLookupAsync()
    {
        if (_ipDialog != null || _lease?.IsCurrent != true || XamlRoot == null) return;
        _ipOpen = true;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = AdminText.T("web.admin.activity.ipLookup.heading"), CloseButtonText = AdminText.T("web.ui.close"), Content = _ipLookupHost };
        dialog.Resources["ContentDialogMaxWidth"] = 672d;
        _ipDialog = dialog;
        RenderIpLookup();
        try { await dialog.ShowAsync(); }
        finally
        {
            dialog.Content = null;
            if (ReferenceEquals(_ipDialog, dialog))
            {
                _ipDialog = null; _ipOpen = false; _ipBox.Text = ""; _ipLookup?.Reset(); _ipLookupHost.Children.Clear();
                _ipResultsHost.Children.Clear();
            }
        }
    }

    private void RenderIpLookup()
    {
        if (!_ipOpen) return;
        if (_ipLookupHost.Children.Count == 0)
        {
            var form = new LogsWrapPanel { Spacing = 8 };
            if (_ipBox.Parent is Panel parent) parent.Children.Remove(_ipBox);
            form.Children.Add(_ipBox);
            _ipSubmit = A.Outline(AdminText.T("web.admin.activity.ipLookup.submit"), "search");
            _ipSubmit.Click += (_, _) => RunIpLookup(_ipBox.Text);
            form.Children.Add(_ipSubmit);
            if (_ipResultsHost.Parent is Panel previous) previous.Children.Remove(_ipResultsHost);
            _ipLookupHost.Spacing = 16;
            _ipLookupHost.Children.Add(form);
            _ipLookupHost.Children.Add(_ipResultsHost);
        }
        RenderIpSubmitState();
        _ipResultsHost.Children.Clear();
        if (_ipLookup is { ActiveIp.Length: > 0 } lookup) _ipResultsHost.Children.Add(IpResults(lookup));
    }

    private void BuildFilterControls()
    {
        _ipBox.PlaceholderText = AdminText.T("web.admin.activity.ipLookup.placeholder");
        _ipBox.FontFamily = A.Mono;
        _ipBox.MaxWidth = 320;
        _ipBox.MinWidth = 240;
        _ipBox.TextChanged += (_, _) => { if (_ipOpen) RenderIpSubmitState(); };
        _ipBox.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            RunIpLookup(_ipBox.Text);
        };

        _searchBox.PlaceholderText = AdminText.T("web.admin.activity.filter.placeholder");
        _searchBox.FontSize = 13;
        _searchBox.Height = 32;
        _searchBox.Padding = new Thickness(36, 5, 30, 5);
        _searchBox.TextChanged += (_, _) =>
        {
            _list.Search = _searchBox.Text;
            if (!_active || !_snapshot.SessionsLoaded) return;
            RefreshListViews();
        };
        RenderFilterRow();
    }

    private void RenderIpSubmitState()
    {
        if (_ipSubmit != null) _ipSubmit.IsEnabled = _ipBox.Text.Trim().Length > 0;
    }

    private void RunIpLookup(string ip)
    {
        var trimmed = ip.Trim();
        if (trimmed.Length == 0 || _ipLookup == null || _lease is not { } lease) return;
        _ipBox.Text = trimmed;
        _ = _ipLookup.StartAsync(lease, trimmed);
        if (_ipDialog == null) _ = ShowIpLookupAsync();
        else RenderIpLookup();
    }

    private UIElement IpResults(AdminActivityIpLookup lookup)
    {
        var host = new StackPanel { Margin = new Thickness(16, 0, 16, 16), Spacing = 8 };
        Button Reload()
        {
            var reload = A.Outline(AdminText.T("web.admin.activity.ipLookup.reload"));
            reload.Click += (_, _) => { if (_lease is { } lease) _ = lookup.RestartAsync(lease); };
            return reload;
        }
        switch (lookup.View)
        {
            case AdminIpLookupView.Searching:
                host.Children.Add(A.Text(AdminText.T("web.admin.activity.ipLookup.searching"), 14, A.Muted));
                return host;
            case AdminIpLookupView.LoadError:
                host.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { A.Text(AdminText.T("web.admin.activity.ipLookup.loadError"), 14, A.Foreground), Reload() } });
                return host;
            case AdminIpLookupView.Empty:
                host.Children.Add(A.Text(AdminText.T("web.admin.activity.ipLookup.empty", new { ip = lookup.ActiveIp }), 14, A.Muted, trim: false));
                return host;
        }
        var table = new Grid { ColumnSpacing = 16, RowSpacing = 0 };
        foreach (var width in new[] { 1.4, 1.0, 1.0, 0.6 })
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        void Cell(UIElement element, int row, int column)
        {
            Grid.SetRow((FrameworkElement)element, row);
            Grid.SetColumn((FrameworkElement)element, column);
            table.Children.Add(element);
        }
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var headers = new[] { "user", "firstSeen", "lastSeen", "requests" };
        for (var i = 0; i < headers.Length; i++)
        {
            var head = A.Text(AdminText.T($"web.admin.activity.ipLookup.column.{headers[i]}"), 12, A.Muted, FontWeights.Medium);
            head.Margin = new Thickness(0, 8, 0, 8);
            if (i == 3) head.HorizontalAlignment = HorizontalAlignment.Right;
            Cell(head, 0, i);
        }
        var rows = lookup.Rows;
        for (var r = 0; r < rows.Count; r++)
        {
            var entry = rows[r];
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // e130f262d: the account is a primary, medium-weight link to /admin/users/{id} that underlines on hover; a link whenever the Users page is registered here.
            var userName = string.IsNullOrEmpty(entry.Username) ? AdminText.T("web.admin.activity.userFallback", new { id = entry.UserId }) : entry.Username;
            FrameworkElement user = A.Text(userName, 14, A.PrimaryText, FontWeights.Medium);
            var userHref = "/admin/users/" + Uri.EscapeDataString(entry.UserId);
            if (AdminShellPage.CanOpenHref(userHref))
            {
                var link = A.LinkButton((TextBlock)user, userName, A.PrimaryText);
                link.Click += (_, _) => { _ipDialog?.Hide(); AdminShellPage.TryOpenHref(userHref); };
                user = link;
            }
            user.Margin = new Thickness(0, 8, 0, 8);
            user.HorizontalAlignment = HorizontalAlignment.Left;
            Cell(user, r + 1, 0);
            Cell(A.Text(FormatDateTime(entry.FirstSeen), 14, A.Foreground), r + 1, 1);
            Cell(A.Text(FormatDateTime(entry.LastSeen), 14, A.Foreground), r + 1, 2);
            var count = A.Text(AdminText.FormatNumber(entry.RequestCount), 14, A.Foreground);
            count.HorizontalAlignment = HorizontalAlignment.Right;
            Cell(count, r + 1, 3);
        }
        host.Children.Add(table);
        if (lookup.HasError)
            host.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { A.Text(AdminText.T("web.admin.activity.ipLookup.loadMoreError"), 14, A.Foreground), Reload() } });
        if (lookup.HasNextPage)
        {
            var more = A.Outline(AdminText.T("web.admin.activity.ipLookup.loadMore"));
            more.IsEnabled = !lookup.IsFetchingNextPage;
            more.Click += (_, _) => { if (_lease is { } lease) _ = lookup.LoadMoreAsync(lease); };
            host.Children.Add(more);
        }
        return host;
    }

    internal static string FormatDateTime(string value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? SiloPlayer.Helpers.DateTimeDisplay.FormatDateTime(parsed)
            : value;

    // ── Summary strip ────────────────────────────────────────

    /// <summary>Official <c>w-full sm:w-80</c> (AdminActivity.tsx:502): the whole row below the 640px breakpoint, 320 from there up.</summary>
    internal static double SearchBoxWidth(double viewportWidth, double rowWidth) => viewportWidth < 640 && rowWidth > 0 ? rowWidth : 320;

    private LogsWrapPanel? _filterRow;
    private Grid? _searchHost;
    private Button? _clearSearch;

    private void RenderFilterRow()
    {
        if (_filterRow == null)
        {
            _filterRow = new LogsWrapPanel { Spacing = 8, RowSpacing = 8 };
            _searchHost = new Grid { Width = SearchBoxWidth(ActivityViewportWidth, _filterRow.ActualWidth) };
            _searchHost.Children.Add(_searchBox);
            var icon = A.Icon("search", 14, A.Muted); icon.HorizontalAlignment = HorizontalAlignment.Left; icon.Margin = new Thickness(12, 0, 0, 0); _searchHost.Children.Add(icon);
            _clearSearch = A.Plain(A.Icon("x", 14, A.Muted), AdminText.T("web.admin.activity.filter.clear"), new Thickness(4));
            _clearSearch.HorizontalAlignment = HorizontalAlignment.Right; _clearSearch.Margin = new Thickness(0, 0, 6, 0);
            _clearSearch.Click += (_, _) => _searchBox.Text = ""; _searchHost.Children.Add(_clearSearch);
            _filterRow.Children.Add(_searchHost); _filterHost.Children.Insert(0, _filterRow);
            _filterRow.SizeChanged += (_, e) =>
            {
                _searchHost.MaxWidth = e.NewSize.Width;
                _searchHost.Width = SearchBoxWidth(ActivityViewportWidth, e.NewSize.Width);
            };
        }
        _clearSearch!.Visibility = _list.Search.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        while (_filterRow.Children.Count > 1) _filterRow.Children.RemoveAt(_filterRow.Children.Count - 1);
        // Segmented groups, one per filter (e130f262d SEGMENTED_GROUP_CLASS / segmentClass): a 1px border-coloured gap between h-[30px] segments.
        var methodSegments = new List<(UIElement Content, string Name, bool Selected, string? Tip, Action Click)>();
        foreach (var method in AdminActivityListState.MethodCounts(_snapshot.Sessions, _liveSnapshot.Entries))
        {
            var selected = _list.MethodFilter == method.Meta.Key;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = A.Solid(A.ToneColor(method.Meta.Tone)), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(SegmentLabel(method.Meta.Label, selected));
            row.Children.Add(A.Text(AdminText.FormatNumber(method.Count), 12, A.Muted));
            var key = method.Meta.Key;
            methodSegments.Add((row, AdminText.T("web.admin.activity.summary.methodFilter", new { method = method.Meta.Label, count = method.Count }), selected, method.Meta.Description,
                () => { _list.ToggleMethod(key); RefreshListViews(); }));
        }
        if (methodSegments.Count > 0)
        {
            var group = SegmentedGroup(methodSegments);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(group, AdminText.T("web.admin.activity.summary.methodHeading"));
            _filterRow.Children.Add(group);
        }
        var typeSegments = new List<(UIElement Content, string Name, bool Selected, string? Tip, Action Click)>();
        var types = new List<(string Type, string Text)> { ("movie", AdminText.T("web.admin.activity.filter.movies")), ("episode", AdminText.T("web.admin.activity.filter.series")) };
        // While somebody watches a live channel, and while it is on: the last of them leaving does not leave a filter with no button.
        if (_liveSnapshot.Entries.Count > 0 || _list.TypeFilter == AdminActivityListState.LiveType) types.Add((AdminActivityListState.LiveType, AdminLiveActivityText.T("activity.title")));
        foreach (var (type, text) in types)
        {
            var selected = _list.TypeFilter == type; var captured = type;
            typeSegments.Add((SegmentLabel(text, selected), text, selected, null, () => { _list.ToggleType(captured); RefreshListViews(); }));
        }
        _filterRow.Children.Add(SegmentedGroup(typeSegments));
        // Stays while it is on, so the last Silo Direct stream ending does not leave a filter with no button.
        var direct = AdminActivityListState.SiloDirectCount(_snapshot.Sessions);
        if (direct > 0 || _list.SiloDirectOnly)
        {
            var name = AdminText.T("web.player.routeBadge.siloDirect"); var selected = _list.SiloDirectOnly;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(SegmentLabel(name, selected)); content.Children.Add(A.Text(AdminText.FormatNumber(direct), 12, A.Muted));
            // Named with its count, as the method filters are.
            var spoken = AdminText.T("web.admin.activity.summary.methodFilter", new { method = name, count = direct });
            var group = SegmentedGroup([(content, spoken, selected, AdminText.T("web.player.routeBadge.siloDirectTitle"), () => { _list.ToggleSiloDirect(); RefreshListViews(); })]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(group, "AdminActivitySiloDirect");
            _filterRow.Children.Add(group);
        }
        var nodes = AdminActivityListState.RouteNodeCounts(_snapshot.Sessions);
        if (nodes.Count > 1) _filterRow.Children.Add(NodeFilterMenu(nodes));
        if (_list.ActiveFilterCount > 0)
        {
            var clearContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            clearContent.Children.Add(A.Icon("x", 12, A.Muted));
            clearContent.Children.Add(A.Text(AdminText.T("web.admin.activity.filter.clear"), 12, A.Muted));
            var clear = A.Plain(clearContent, AdminText.T("web.admin.activity.filter.clear"), new Thickness(4));
            clear.Click += (_, _) => { _list.ClearFilters(); RefreshListViews(); }; _filterRow.Children.Add(clear);
        }
        var trailing = new LogsWrapPanel { Spacing = 8, RowSpacing = 8 };
        _realtimeHost = new StackPanel { Height = 32, Padding = new(0, 8, 0, 0) };
        if (_snapshot.SessionsLoaded) _realtimeHost.Children.Add(RealtimeStatus(_snapshot.Connection));
        trailing.Children.Add(_realtimeHost);
        var toggle = SegmentedGroup(new[] { AdminActivityLayout.Table, AdminActivityLayout.Cards }.Select(layout =>
        {
            var text = AdminText.T("web.admin.activity.view." + layout.Wire());
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(A.Icon(layout == AdminActivityLayout.Table ? "rows-3" : "layout-grid", 14, A.Muted));
            content.Children.Add(SegmentLabel(text, layout == Layout));
            return ((UIElement)content, text, layout == Layout, (string?)null, (Action)(() => ChooseLayout(layout)));
        }).ToArray());
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, AdminText.T("web.admin.activity.view.label"));
        // The choice is the library list's. A server without live channels keeps it in place whatever it lists.
        if (!_liveSnapshot.On || _snapshot.Sessions.Count > 0) trailing.Children.Add(toggle);
        var lookup = A.Outline(AdminText.T("web.admin.activity.ipLookup.heading"), "globe");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(lookup, AdminText.T("web.admin.activity.ipLookup.heading"));
        lookup.Click += (_, _) => _ = ShowIpLookupAsync();
        trailing.Children.Add(lookup);
        _filterRow.Children.Add(trailing);
        _filterRow.TrailingActions = trailing;
    }

    private static TextBlock SegmentLabel(string text, bool selected) => A.Text(text, 12, selected ? A.Foreground : A.Muted, FontWeights.Medium);

    /// <summary>
    /// One filter's segmented group: <c>border-border bg-border rounded-md border</c> around h-[30px] px-2.5 segments separated by a 1px gap. The active segment is
    /// <c>bg-primary/10</c> over the border colour with foreground text; the others are bg-surface, muted, and lift to the secondary surface on hover.
    /// </summary>
    private static Border SegmentedGroup(IReadOnlyList<(UIElement Content, string Name, bool Selected, string? Tip, Action Click)> segments)
    {
        // One line (official: inline-flex) whenever the filter row has room for the whole group; LogsWrapPanel no longer wraps on a scaled
        // display's rounding. Only a row narrower than the group wraps the strip, so no segment is clipped at the row's edge.
        var strip = new LogsWrapPanel { Spacing = 1, RowSpacing = 1 };
        for (var index = 0; index < segments.Count; index++)
        {
            var (content, name, selected, tip, click) = segments[index];
            var rest = selected ? A.Solid(A.Mix(A.Border, A.Primary, 0.10)) : A.Solid(A.Surface);
            var button = A.Plain(content, name, new Thickness(10, 0, 10, 0));
            button.Height = 30; button.Background = rest; button.BorderThickness = new Thickness(0);
            button.CornerRadius = new CornerRadius(index == 0 ? 5 : 0, index == segments.Count - 1 ? 5 : 0, index == segments.Count - 1 ? 5 : 0, index == 0 ? 5 : 0);
            var hover = A.Solid(A.ColorOf("SecondaryBackgroundColor", A.Surface));
            button.PointerEntered += (_, _) => { if (!selected) button.Background = hover; };
            button.PointerExited += (_, _) => button.Background = rest;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? "pressed" : "");
            if (tip != null) ToolTipService.SetToolTip(button, tip);
            button.Click += (_, _) => click();
            strip.Children.Add(button);
        }
        return new Border { BorderBrush = A.Solid(A.Border), Background = A.Solid(A.Border), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = strip };
    }

    /// <summary>
    /// The node filter menu (e130f262d NodeFilterMenu): an h-8 trigger reading "Node" or the chosen node's kind and name with a chevron, and a menu of
    /// checkbox items grouped by kind (proxy, transcode, server, legacy), each group headed by its kind and ordered by count, with the count at the item's end.
    /// </summary>
    private Button NodeFilterMenu(IReadOnlyList<ActivityRouteNodeCount> nodes)
    {
        var selected = nodes.FirstOrDefault(item => item.Node.Key == _list.NodeFilter);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (selected != null)
        {
            content.Children.Add(A.Text(selected.Node.Label, 12, A.Muted, FontWeights.Medium));
            var name = A.Text(selected.Node.Name, 12, A.Foreground, FontWeights.Medium); name.MaxWidth = 240; content.Children.Add(name);
        }
        else content.Children.Add(A.Text(AdminText.T("web.admin.activity.route.node"), 12, A.Muted, FontWeights.Medium));
        var chevron = A.Icon("chevron-down", 14, A.Muted); chevron.Opacity = 0.6; content.Children.Add(chevron);
        var trigger = A.Plain(content, selected != null ? selected.Node.Label + " " + selected.Node.Name : AdminText.T("web.admin.activity.route.node"), new Thickness(10, 0, 10, 0));
        trigger.Height = 32; trigger.CornerRadius = new CornerRadius(6); trigger.BorderThickness = new Thickness(1);
        trigger.BorderBrush = selected != null ? A.Solid(A.Primary, 0.40) : A.Solid(A.Border);
        trigger.Background = selected != null ? A.Solid(A.Mix(A.Surface, A.Primary, 0.10)) : A.Solid(A.Surface);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(trigger, selected != null ? "filtered" : "");
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        menu.MenuFlyoutPresenterStyle = new Style(typeof(MenuFlyoutPresenter)) { Setters = { new Setter(MinWidthProperty, 224d) } };
        var first = true;
        foreach (var kind in new[] { ActivityRouteKind.Proxy, ActivityRouteKind.Transcode, ActivityRouteKind.Server, ActivityRouteKind.Legacy })
        {
            var group = nodes.Where(item => item.Node.Kind == kind).OrderByDescending(item => item.Count).ToArray();
            if (group.Length == 0) continue;
            if (!first) menu.Items.Add(new MenuFlyoutSeparator());
            first = false;
            menu.Items.Add(new MenuFlyoutItem { Text = group[0].Node.Label, IsEnabled = false, FontSize = 11, FontWeight = FontWeights.Medium });
            foreach (var item in group)
            {
                var option = new ToggleMenuFlyoutItem
                {
                    Text = item.Node.Name, IsChecked = _list.NodeFilter == item.Node.Key, FontSize = 13,
                    KeyboardAcceleratorTextOverride = AdminText.FormatNumber(item.Count),
                };
                var key = item.Node.Key;
                option.Click += (_, _) => { _list.ToggleNode(key); RefreshListViews(); };
                menu.Items.Add(option);
            }
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(menu, AdminText.T("web.admin.activity.summary.byNode"));
        trigger.Flyout = menu;
        return trigger;
    }

    private void RenderFilterStatus()
    {
        _summaryHost.Children.Clear();
        _summaryHost.Visibility = Visibility.Collapsed;
        if (!_snapshot.SessionsHaveData) return;
        var library = _snapshot.Sessions;
        var live = _liveSnapshot;
        // Everybody who plays something is known: both lists were read, and neither is an older one.
        var complete = live.Complete && !(live.On && _snapshot.SessionsError != null);
        if (library.Count > 0 || complete && !live.On)
        {
            var summary = AdminActivityPresentation.ActivitySummary(library);
            if (library.Count > 0 && (live.Entries.Count > 0 || !complete)) summary = AdminLiveActivityText.T("web.admin.activity.summary.library") + " · " + summary;
            _summaryHost.Children.Add(A.Text(summary, 13, A.Muted, trim: false));
        }
        if (_list.ShowsFilterStatus && complete)
            _summaryHost.Children.Add(A.Text(AdminActivityListState.ShowingText(_list.Apply(library).Count + _list.ApplyLive(live.Entries).Count, library.Count + live.Entries.Count), 12, A.Muted, trim: false));
        if (_summaryHost.Children.Count > 0) _summaryHost.Visibility = Visibility.Visible;
    }

    private void RefreshListViews()
    {
        RenderFilterRow();
        RenderFilterStatus();
        RenderLive();
        RenderTable();
    }
}
