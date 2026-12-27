using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Live › Sources: choose an existing source and manage the channels it lists.</summary>
public sealed partial class AdminTvSourcesPage : Page, IAdminGutterScrollPage, IAdminPageSuspension
{
    private readonly AdminMonitorAuthority _authority = App.Services.GetRequiredService<AdminMonitorAuthority>();
    private readonly AdminTvSourceChannelsApi _api = App.Services.GetRequiredService<AdminTvSourceChannelsApi>();
    private readonly IAdminRealtimeChannel? _realtime = App.Services.GetService<AdminTvChannelsRealtime>()?.Channel;
    private readonly StackPanel _body = new() { Spacing = 16, Padding = new(0, 0, 0, 24) };
    private readonly TextBlock _title = Kit.Text(Text.T("nav.sources"), 24, medium: true);
    private readonly TextBlock _status = Kit.Polite(Kit.Text("", muted: true));
    private readonly Button _retry = Kit.Action(Text.T("common.retry"), "TvSourcesRetry");
    private readonly StackPanel _content = new() { Spacing = 8 };
    private MonitorAuthorityLease? _owner;
    private IDisposable? _subscription;
    private IAdminTvSourceChannels? _section;
    private string? _sourceId;
    private int _revision;
    private bool _active;

    FrameworkElement IAdminGutterScrollPage.ScrollContent => _body;

    public AdminTvSourcesPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Disabled;
        _title.LineHeight = 32;
        _retry.Click += (_, _) => Reload();
        Kit.Show(_retry, false);
        foreach (var item in new FrameworkElement[] { _title, _status, _retry, _content }) _body.Children.Add(item);
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = _body,
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.Parameter is not AdminRouteRequest { Route: AdminRoute.TvSources } request) return;
        _sourceId = request.Segments.FirstOrDefault();
        _active = true;
        _authority.AvailabilityChanged += OnAuthorityChanged;
        if (_realtime != null)
        {
            _realtime.EventReceived += OnRealtimeEvent;
            _subscription = _realtime.Subscribe("tv_admin", "tv");
        }
        Start();
    }

    private void Start()
    {
        if (!_active || _owner is { IsCurrent: true }) return;
        Clear();
        try { _owner = _authority.Capture(); }
        catch (MonitorAuthorityRetiredException) { return; }
        Reload();
    }

    private void OnAuthorityChanged() => DispatcherQueue.TryEnqueue(Start);

    private void OnRealtimeEvent(string channel, string name, JsonElement data)
    {
        if ((channel, name) is ("tv_admin", "tv.source_updated" or "tv.admin_lineup_changed") or ("tv", "tv.guide_changed" or "tv.collections_changed"))
            DispatcherQueue.TryEnqueue(() =>
            {
                _section?.LineupChanged();
                Reload();
            });
    }

    private void Reload()
    {
        if (_owner is { IsCurrent: true } owner) _ = ReadAsync(owner, ++_revision);
    }

    private async Task ReadAsync(MonitorAuthorityLease owner, int revision)
    {
        Kit.Show(_retry, false);
        Kit.Show(_status, false);
        try
        {
            var sources = await _api.SourcesAsync(owner);
            if (!owner.IsCurrent || revision != _revision) return;
            if (_sourceId is not { } id)
            {
                _content.Children.Clear();
                foreach (var source in sources)
                {
                    var key = source["id"]!.GetValue<string>();
                    var open = Kit.Action(source["name"]!.GetValue<string>(), "TvSource_" + key, height: 36);
                    open.Click += (_, _) => AdminShellPage.TryOpenHref("/admin/tv/sources/" + Uri.EscapeDataString(key));
                    _content.Children.Add(open);
                }
                if (sources.Count == 0) ShowStatus(Text.T("live.sources.empty"));
                return;
            }

            var record = sources.SingleOrDefault(source => source["id"]?.GetValue<string>() == id);
            if (record == null)
            {
                ClearSection();
                ShowStatus(Text.T("channels.switch.reason.sourceGone"));
                return;
            }
            var guides = await _api.GuideSourcesAsync(owner);
            if (!owner.IsCurrent || revision != _revision) return;
            _title.Text = record["name"]!.GetValue<string>();
            if (_section == null)
            {
                _section = App.Services.GetRequiredService<IAdminTvSourceChannelsFactory>().Create(new(owner, this, id, Reload));
                _content.Children.Add(_section.Root);
            }
            _section.Show(record, guides);
        }
        catch (Exception error)
        {
            if (!owner.IsCurrent || revision != _revision) return;
            if (AdminTvChannelsPresentation.IsNotInBuild(error))
            {
                ClearSection();
                ShowStatus(Text.T("channels.switch.reason.liveUnavailable"));
                return;
            }
            ShowStatus(Text.T("common.actionFailed"));
            Kit.Show(_retry, true);
        }
    }

    private void ShowStatus(string message)
    {
        _status.Text = message;
        Kit.Show(_status, true);
    }

    private void ClearSection()
    {
        _section?.Dispose();
        _section = null;
        _content.Children.Clear();
        _title.Text = Text.T("nav.sources");
    }

    private void Clear()
    {
        ClearSection();
        _owner?.Dispose();
        _owner = null;
        Kit.Show(_retry, false);
        Kit.Show(_status, false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        SuspendAdminPage();
        base.OnNavigatedFrom(args);
    }

    public void SuspendAdminPage()
    {
        _active = false;
        _authority.AvailabilityChanged -= OnAuthorityChanged;
        if (_realtime != null) _realtime.EventReceived -= OnRealtimeEvent;
        _subscription?.Dispose();
        _subscription = null;
        Clear();
    }
}
