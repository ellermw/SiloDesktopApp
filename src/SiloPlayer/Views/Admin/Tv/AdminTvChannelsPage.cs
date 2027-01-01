using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Live › Channels (official WebUI <c>pages/admin-tv/AdminTvChannels.tsx</c> at cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565): the lineup in a table the
/// server filters, orders and pages, what is chosen of it and what is done with it, moving and numbering, and the ways to add channels.
/// <para>
/// <see cref="AdminTvChannelsController"/> holds all of it. The page draws what it says into views that stay: another page of the list, what is on
/// now and news from the server change the views in place.
/// </para>
/// </summary>
public sealed partial class AdminTvChannelsPage : Page, IAdminGutterScrollPage, IAdminPageSuspension
{
    /// <summary>What decides the layout is waited for this long after the list itself, so that it is all there when the page is drawn.</summary>
    private static readonly TimeSpan RevealAfter = TimeSpan.FromMilliseconds(700);

    private readonly AdminTvChannelsApi _api;
    private readonly AdminMonitorAuthority _authority;
    private readonly IAdminRealtimeChannel? _realtime;
    private readonly Grid _root = new();
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly StackPanel _body = new() { Spacing = 16, Padding = new(0, 0, 0, 24) };
    private readonly TextBlock _subtitle = AdminTvChannelsUi.Text("", 14, muted: true);
    private readonly StackPanel _headerActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _preview, _add;
    private readonly StackPanel _notices = new() { Spacing = 16 };
    private readonly Border _offNotice, _liveOffNotice, _failingNotice, _notice, _warnings;
    private readonly StackPanel _failingSources = new() { Spacing = 4 }, _warningLines = new() { Spacing = 4 };
    private readonly TextBlock _failingText = AdminTvChannelsUi.Text(""), _noticeText = AdminTvChannelsUi.Text(""), _error = AdminTvChannelsUi.Text("");
    private readonly StackPanel _list = new() { Spacing = 16 };
    /// <summary>It has its line, between the bar and the list, from the start: a server that says something here moves nothing.</summary>
    private readonly TextBlock _lastSwitch = AdminTvChannelsUi.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _announcer = new() { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly DispatcherQueueTimer _reveal;

    private AdminTvChannelsController? _controller;
    private AdminTvLogos? _logos;
    private Func<string, bool> _canOpen = _ => false;
    private IDisposable? _realtimeLease;
    private AdminRouteRequest _request = new(AdminRoute.TvChannels);
    private AdminTvListChange _changes;
    private bool _navigated, _active, _queued, _revealed;
    private string _failingKey = "", _warningsKey = "";

    FrameworkElement IAdminGutterScrollPage.ScrollContent => _body;

    /// <summary>The list as it is held, for tests and fixtures.</summary>
    public AdminTvChannelsController? Controller => _controller;
    /// <summary>The placeholders are gone and every row of the page of channels is drawn.</summary>
    public bool IsDrawn => _revealed && _rowsMissing == 0;

    public AdminTvChannelsPage() : this(App.Services.GetRequiredService<AdminTvChannelsApi>(), App.Services.GetRequiredService<AdminMonitorAuthority>(),
        App.Services.GetService<AdminTvChannelsRealtime>()?.Channel) { }

    public AdminTvChannelsPage(AdminTvChannelsApi api, AdminMonitorAuthority authority, IAdminRealtimeChannel? realtime = null)
    {
        InitializeComponent();
        (_api, _authority, _realtime) = (api, authority, realtime);
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminTvChannelsPage");
        _reveal = DispatcherQueue.CreateTimer();
        _reveal.Interval = RevealAfter;
        _reveal.IsRepeating = false;
        _reveal.Tick += (_, _) => { if (_active) Reveal(); };

        _preview = AdminTvChannelsUi.Action(Text.T("setup.guide"), "TvChannelsGuidePreview", "calendar-days", height: 36);
        AdminTvChannelsUi.SetTip(_preview, Text.T("setup.guideHelp"));
        _preview.Click += (_, _) => App.Services.GetService<ILivePage>()?.Open("view=grid", null);
        _add = AdminTvChannelsUi.Action(Text.T("setup.add"), "TvChannelsAdd", "plus", "AccentButtonStyle", 36);
        _add.Click += (_, _) => AskSetup(SetupStep.Choose);
        _headerActions.Children.Add(_preview);
        _headerActions.Children.Add(_add);
        _body.Children.Add(BuildHeader());

        // --- What is said about the lineup as a whole
        _offNotice = AdminTvChannelsUi.Subtle(SettingsNotice("channels.offNotice", "TvChannelsOffNotice"));
        _liveOffNotice = AdminTvChannelsUi.Subtle(SettingsNotice("live.off.live", "TvChannelsLiveOffNotice"));
        _failingNotice = AdminTvChannelsUi.Warning("circle-alert", new StackPanel { Spacing = 4, Children = { _failingText, _failingSources } });
        _error.Foreground = Ui.Solid(Ui.Destructive);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        AdminTvChannelsUi.Named(_error, "TvChannelsError");
        _notice = AdminTvChannelsUi.Subtle(AdminTvChannelsUi.Polite(AdminTvChannelsUi.Named(_noticeText, "TvChannelsNotice")));
        _warnings = AdminTvChannelsUi.Warning("triangle-alert", _warningLines);
        foreach (var notice in new FrameworkElement[] { _offNotice, _liveOffNotice, _failingNotice, _error, _notice, _warnings }) _notices.Children.Add(notice);
        _body.Children.Add(_notices);

        BuildEmpty();
        _body.Children.Add(_empty);
        BuildPlacing();
        BuildFilters();
        BuildBar();
        BuildRows();
        _arrangeHelp = AdminTvChannelsUi.Subtle(AdminTvChannelsUi.Text(Text.T("channels.arrange.help")));
        AdminTvChannelsUi.Named(_lastSwitch, "TvChannelsLastSwitch");
        _lastSwitch.Height = 16;
        _lastSwitch.Margin = new(0, -8, 0, -8);
        foreach (var part in new FrameworkElement[] { _placingSpace, _filters, _barPlace, _arrangeHelp, _lastSwitch, _failed, _none, _tablePanel, _pager, _foot }) _list.Children.Add(part);
        _body.Children.Add(_list);

        _scroll.Content = _body;
        _root.Children.Add(_scroll);
        _root.Children.Add(_placingBar);
        _root.Children.Add(_dragLayer);
        AutomationProperties.SetLiveSetting(_announcer, AutomationLiveSetting.Assertive);
        _root.Children.Add(_announcer);
        Content = _root;

        _body.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) ApplyWidth(args.NewSize.Width); PlacePlacingBar(); };
        _scroll.ViewChanged += (_, _) => PlacePlacingBar();
        KeyDown += OnKeyDown;
        Loaded += (_, _) => { if (_navigated) Activate(); };
        Unloaded += (_, _) => { if (!IsLoaded) Deactivate(); };
        ShowPlaceholders();
    }

    private FrameworkElement BuildHeader()
    {
        // The line under the title changes once the lineup is counted. It has the room of the longer text from the start, so that the header keeps
        // its height and its actions their place.
        var fallback = Text.T("channels.subtitle");
        var header = new LogsPageHeader(Text.T("channels.title"), fallback, _headerActions) { Margin = new(0, 0, 0, 16) };
        header.LimitSubtitleToMeasure();
        var titles = (StackPanel)header.Children[0];
        var sizer = (TextBlock)titles.Children[1];
        sizer.Opacity = 0;
        AdminTvChannelsUi.Decorative(sizer);
        titles.Children.RemoveAt(1);
        _subtitle.Text = fallback;
        _subtitle.LineHeight = sizer.LineHeight;
        _subtitle.VerticalAlignment = VerticalAlignment.Top;
        titles.Children.Add(new Grid { Children = { sizer, AdminTvChannelsUi.Named(_subtitle, "TvChannelsSubtitle") }, HorizontalAlignment = HorizontalAlignment.Left });
        return header;
    }

    /// <summary>A sentence with a link to the Live settings, or without one while that page does not exist.</summary>
    private TextBlock SettingsNotice(string key, string id)
    {
        var text = AdminTvChannelsUi.Polite(AdminTvChannelsUi.Named(AdminTvChannelsUi.Text(""), id));
        const string settings = "/admin/settings/live-tv";
        foreach (var (part, tag) in Text.Rich(key, ("label", Text.Label)))
        {
            if (tag == null || !AdminShellPage.CanOpenHref(settings)) { text.Inlines.Add(new Run { Text = part }); continue; }
            var link = new Hyperlink { Foreground = AdminTvChannelsUi.Ink, UnderlineStyle = UnderlineStyle.Single };
            link.Inlines.Add(new Run { Text = part });
            link.Click += (_, _) => Open(settings);
            text.Inlines.Add(link);
        }
        return text;
    }

    // --- Coming and going -----------------------------------------------------------

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is AdminRouteRequest { Route: AdminRoute.TvChannels } request) _request = request;
        _navigated = true;
        Activate();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        _navigated = false;
        Deactivate();
        base.OnNavigatedFrom(args);
    }

    /// <summary>The whole Admin area is left: every read, question and drag ends, and nothing goes on from here.</summary>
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
        _canOpen = Remembered(AdminShellPage.CreateHrefProbe());
        var controller = _controller = new(_api, _authority);
        controller.Changed += OnChanged;
        controller.Retired += OnRetired;
        controller.Toast += toast => Say(controller, toast);
        if (App.MainWindowInstance is { } window)
        {
            window.VisibilityChanged += OnWindowVisibilityChanged;
            controller.Shown = window.Visible;
        }
        if (_realtime != null)
        {
            _realtime.EventReceived += OnRealtimeEvent;
            _realtimeLease = _realtime.Subscribe("tv_admin", "tv");
        }
        ShowPlaceholders();
        var (choice, sort) = AdminTvChannelChoice.FromRoute(_request);
        try { controller.Open(choice, sort); }
        catch (MonitorAuthorityRetiredException) { } // The shell leaves with the authority.
        OnChanged(AdminTvListChange.All);
    }

    private void Deactivate()
    {
        if (!_active) return;
        _active = false;
        _reveal.Stop();
        CancelDrag();
        CloseSetup();
        CloseDialog();
        _menu?.Hide();
        _groupFlyout.Hide();
        if (App.MainWindowInstance is { } window) window.VisibilityChanged -= OnWindowVisibilityChanged;
        if (_realtime != null) _realtime.EventReceived -= OnRealtimeEvent;
        _realtimeLease?.Dispose();
        _realtimeLease = null;
        if (_controller is { } controller)
        {
            controller.Changed -= OnChanged;
            controller.Retired -= OnRetired;
            // Its toasts still answer: Undo of a numbering works after the page is left.
            controller.Suspend();
            controller.Dispose();
            _controller = null;
        }
        _logos?.Dispose();
        _logos = null;
        ShowPlaceholders();
    }

    private void OnRetired()
    {
        if (!_active || _controller is not { } controller) return;
        CancelDrag();
        CloseSetup();
        ShowPlaceholders();
        if (!_authority.IsAvailable) return;
        try { controller.Open(); }
        catch (MonitorAuthorityRetiredException) { }
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (_controller != null) _controller.Shown = args.Visible;
    }

    private void OnRealtimeEvent(string channel, string name, JsonElement data)
    {
        if ((channel, name) is not ("tv_admin", "tv.admin_lineup_changed" or "tv.source_updated")
            and not ("tv", "tv.guide_changed" or "tv.collections_changed")) return;
        DispatcherQueue.TryEnqueue(() => { if (_active) _controller?.LineupChanged(); });
    }

    // --- Going elsewhere ---------------------------------------------------------------

    /// <summary>The pages there are do not change while this one is shown: each address is looked up once, not once a row.</summary>
    private static Func<string, bool> Remembered(Func<string, bool> probe)
    {
        // Whether a record's page exists does not depend on which record it is.
        var known = new Dictionary<string, bool>(StringComparer.Ordinal);
        return href =>
        {
            var parts = href.Split('/');
            var key = parts.Length == 5 && parts[4] != "new" ? string.Join('/', parts, 0, 4) + "/" : href;
            if (!known.TryGetValue(key, out var opens)) known[key] = opens = probe(href);
            return opens;
        };
    }

    public bool CanOpen(string href) => _canOpen(href);

    public void Open(string href)
    {
        if (!_active) return;
        // What the row knows of the channel gives its page placeholders of the right size.
        if (_controller?.Rows.FirstOrDefault(row => AdminTvChannelRow.ChannelHref(row) == href) is { } channel) AdminTvChannelPage.Expect(channel, _controller.Collections);
        AdminShellPage.TryOpenHref(href);
    }

    private void Say(AdminTvChannelsController from, AdminTvListToast toast)
    {
        if (App.Services.GetService<ToastService>() is not { } toasts) return;
        var action = toast.Action;
        if (toast.ShowsShared) action = () =>
        {
            // On the list still: it starts over there. Gone from it: its page opens on them.
            if (_active && ReferenceEquals(from, _controller)) from.StartOver(AdminTvChannelState.Shared);
            else AdminShellPage.TryOpenHref("/admin/live/channels?show=shared");
            return Task.CompletedTask;
        };
        switch (toast.Kind)
        {
            case AdminTvToastKind.Error: toasts.Error(toast.Message); break;
            case AdminTvToastKind.Warning when toast.ActionLabel != null && action != null: toasts.Warning(toast.Message, toast.ActionLabel, action, toast.DurationMs ?? 4000); break;
            case AdminTvToastKind.Warning: toasts.Warning(toast.Message); break;
            case var _ when toast.ActionLabel != null && action != null: toasts.Success(toast.Message, toast.ActionLabel, action, toast.DurationMs ?? 4000); break;
            default: toasts.Success(toast.Message); break;
        }
    }

    // --- Drawing -------------------------------------------------------------------------

    /// <summary>Changes that come together are drawn together.</summary>
    private void OnChanged(AdminTvListChange change)
    {
        _changes |= change;
        if (_queued) return;
        _queued = DispatcherQueue.TryEnqueue(() =>
        {
            _queued = false;
            try { Draw(); }
            // A dispatcher callback must not throw into WinUI's message loop.
            catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv channels draw"); }
        });
    }

    private void Draw()
    {
        var changes = _changes;
        _changes = AdminTvListChange.None;
        if (!_active || _controller is not { } controller) return;
        if (!_revealed)
        {
            if (controller.Failed || !controller.IsOpening) Reveal(draw: false);
            else if (!controller.IsFirstLoad && !_reveal.IsRunning) _reveal.Start();
        }
        KeepAddress(controller);
        DrawHeader(controller);
        DrawFilters(controller);
        if ((changes & AdminTvListChange.Groups) != 0) DrawGroups(controller);
        if (!_revealed) return;
        DrawNotices(controller);
        var isEmpty = controller is { Counts.Total: 0, Failed: false };
        AdminTvChannelsUi.Show(_empty, isEmpty);
        AdminTvChannelsUi.Show(_list, !isEmpty);
        if (isEmpty) DrawEmpty();
        else
        {
            DrawPlacing(controller);
            DrawBar(controller);
            AdminTvChannelsUi.Show(_arrangeHelp, controller is { Arranging: true, Placing: null });
            AdminTvChannelsUi.Show(_lastSwitch, controller.Placing == null);
            SayLastSwitch(controller.LastSwitch is { } last ? Presentation.LastSwitchText(last) : "");
            DrawRows(controller);
            DrawPager(controller);
        }
        SyncDialog();
    }

    /// <summary>The page as it is before anything is read: the filters' and the rows' places, where they will be.</summary>
    private void ShowPlaceholders()
    {
        _reveal.Stop();
        _revealed = false;
        AdminTvChannelsUi.Show(_notices, false);
        AdminTvChannelsUi.Show(_empty, false);
        AdminTvChannelsUi.Show(_list, true);
        foreach (var part in new FrameworkElement[] { _arrangeHelp, _failed, _none, _pager, _foot, _placingSpace, _placingBar }) AdminTvChannelsUi.Show(part, false);
        AdminTvChannelsUi.Show(_lastSwitch, true);
        SayLastSwitch("");
        CoverFilters(true);
        HoldBar();
        ClearRows();
        AdminTvChannelsUi.SetText(_subtitle, Text.T("channels.subtitle"));
    }

    private void SayLastSwitch(string text)
    {
        AdminTvChannelsUi.SetText(_lastSwitch, text);
        AdminTvChannelsUi.SetTip(_lastSwitch, text.Length > 0 ? text : null);
    }

    private void Reveal() => Reveal(draw: true);

    private void Reveal(bool draw)
    {
        _reveal.Stop();
        if (_revealed) return;
        _revealed = true;
        CoverFilters(false);
        if (draw) OnChanged(AdminTvListChange.All);
    }

    /// <summary>Keeps the choices in the page's address, so that Back from a channel shows the same list. A list borrowed to pick a place is not kept.</summary>
    private void KeepAddress(AdminTvChannelsController controller)
    {
        if (controller.Placing != null || controller.Owner == null) return;
        var request = controller.Choice.ToRoute(_request, controller.Sort);
        if (!request.Equals(_request) && AdminShellPage.TryReplace(this, request)) _request = request;
    }

    private void DrawHeader(AdminTvChannelsController controller)
    {
        AdminTvChannelsUi.SetText(_subtitle, Presentation.Subtitle(controller.Counts, controller.NextNumber));
        // The preview has its place until the feature is known to be off.
        var enabled = controller.Settings?.Enabled;
        var shows = enabled != false && App.Services.GetService<ILivePage>() != null;
        AdminTvChannelsUi.Show(_preview, shows);
        _preview.Opacity = enabled == true ? 1 : 0;
        _preview.IsEnabled = enabled == true;
        _add.IsEnabled = !controller.Working;
    }

    private void DrawNotices(AdminTvChannelsController controller)
    {
        var settings = controller.Settings;
        AdminTvChannelsUi.Show(_offNotice, settings is { Enabled: false });
        AdminTvChannelsUi.Show(_liveOffNotice, settings is { Enabled: true, LiveEnabled: false } && controller.Rows.Any(row => row.Live != null));

        var failing = controller.FailingSources;
        AdminTvChannelsUi.Show(_failingNotice, failing.Count > 0);
        var key = string.Join('\n', failing.Select(source => source.Id + "\t" + source.Name));
        if (key != _failingKey)
        {
            _failingKey = key;
            AdminSettingsUi.UpdateLiveText(_failingText, Text.Counted("live.failing.notice", failing.Count));
            _failingSources.Children.Clear();
            var links = new LogsWrapPanel { Spacing = 16, RowSpacing = 4 };
            foreach (var source in failing)
            {
                var href = "/admin/live/sources/" + Uri.EscapeDataString(source.Id);
                var name = AdminTvChannelsUi.Text(source.Name, medium: true);
                name.TextReadingOrder = TextReadingOrder.DetectFromContent;
                links.Children.Add(AdminTvChannelsUi.Link(name, "TvChannelsFailing_" + source.Id, CanOpen(href) ? () => Open(href) : null));
            }
            _failingSources.Children.Add(links);
        }

        AdminTvChannelsUi.Show(_error, !string.IsNullOrEmpty(controller.Error));
        AdminSettingsUi.UpdateLiveText(_error, controller.Error ?? "");
        AdminTvChannelsUi.Show(_notice, !string.IsNullOrEmpty(controller.Notice));
        AdminSettingsUi.UpdateLiveText(_noticeText, controller.Notice ?? "");

        AdminTvChannelsUi.Show(_warnings, controller.Warnings.Count > 0);
        key = string.Join('\n', controller.Warnings);
        if (key != _warningsKey)
        {
            _warningsKey = key;
            _warningLines.Children.Clear();
            foreach (var warning in controller.Warnings) _warningLines.Children.Add(AdminTvChannelsUi.Text(warning));
        }
        AdminTvChannelsUi.Show(_notices, _notices.Children.Any(notice => notice.Visibility == Visibility.Visible));
    }

    private void ApplyWidth(double width)
    {
        LayOutFilters(width);
        LayOutPlacing(width);
        LayOutEmpty(width);
        LayOutBar(width);
    }

    /// <summary>Tells a screen reader where a dragged row is.</summary>
    private void Announce(string text) => AdminSettingsUi.UpdateLiveText(_announcer, text);

    private void OnKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape || args.Handled) return;
        if (_drag != null) CancelDrag(announce: true);
        else if (_controller is { Placing: not null } controller) controller.StopPlacing();
        else return;
        args.Handled = true;
    }
}
