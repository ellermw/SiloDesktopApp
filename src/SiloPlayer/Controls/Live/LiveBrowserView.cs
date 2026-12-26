using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using Windows.System;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// Live TV: what the profile's channels show now (WebUI <c>pages/tv/LiveTV.tsx</c>). A header with the time, the zone and the
/// search; the filters; and under them one of the views (<see cref="ILiveView"/>). The Live page holds it, and the player stands
/// it beside the picture (docked), where picking a channel takes the place of the one on.
/// </summary>
internal sealed partial class LiveBrowserView : UserControl, IDisposable
{
    // Minutes are what the page counts in; the last ones of a program count by the second on their own.
    private static readonly TimeSpan ClockStep = TimeSpan.FromSeconds(20);

    private readonly TvReadCoordinator _reads;
    private readonly LivePageSettings _pageSettings;
    private readonly SettingsService _settings;
    private readonly SiloApiClient _client;
    private readonly LivePageHost _host;
    private string? _dockedChannelId;
    private readonly DispatcherTimer _clock = new() { Interval = ClockStep };
    private readonly ScrollViewer _page;
    private readonly StackPanel _column = new() { Spacing = 12 };
    private readonly Border _viewHost = new() { Margin = new(0, 4, 0, 0) };
    private readonly Border _noticeHost = new() { VerticalAlignment = VerticalAlignment.Bottom, Margin = new(16, 0, 16, 24) };
    private readonly LiveContext _context;
    private LiveViewModel _model;
    private ILiveView _view;
    private string? _timeFormat;
    private string _shownFilter = "";
    private bool _active, _disposed;

    internal LiveBrowserView(LiveBrowse browse, string? dockedChannelId = null)
    {
        _reads = App.Services.GetRequiredService<TvReadCoordinator>();
        _pageSettings = App.Services.GetRequiredService<LivePageSettings>();
        _settings = App.Services.GetRequiredService<SettingsService>();
        _client = App.Services.GetRequiredService<SiloApiClient>();
        _host = App.Services.GetRequiredService<LivePageHost>();
        _dockedChannelId = dockedChannelId;
        IsTabStop = false;
        _context = new()
        {
            Time = new(TvTimeZones.DeviceZone, null), Clock = _reads.Clock, Watch = Watch, Details = item => _view!.OpenDetails(item), ToggleFavorite = ToggleFavorite,
        };
        BuildHeader();
        BuildFilters();
        _column.Children.Add(_header);
        _column.Children.Add(_filters);
        _column.Children.Add(_viewHost);
        _page = new ScrollViewer { Content = _column, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        SmoothWheelScrolling.Attach(_page);
        ArtworkViewport.For(_page, ArtworkMotionPolicy.GridDeferSpeed);
        Content = new Grid { Children = { _page, _noticeHost } };
        (_model, _view) = Make(browse);

        _clock.Tick += (_, _) => Tick();
        SizeChanged += (_, args) => Fit(args.NewSize.Width);
        AppLocalization.Register(this, () =>
        {
            AppLocalization.ApplyDirection(this);
            TellTime(force: true);
            Redraw();
        });
        // The window can be on a screen of another scale by now.
        Loaded += (_, _) => AskForArtwork();
    }

    /// <summary>Where the page is, as an address the way back carries.</summary>
    internal string Browse => _model.Browse.ToString();
    internal string? ProfileId => _model.ProfileId;
    internal ScrollViewer PageScroller => _page;

    private void Post(Action action) => DispatcherQueue.TryEnqueue(() => action());

    private (LiveViewModel, ILiveView) Make(LiveBrowse browse)
    {
        var profile = _client.CaptureIdentityContext().ProfileId;
        _context.ProfileId = profile;
        _context.TextScale = App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1;
        var model = new LiveViewModel(_reads, _pageSettings, _settings, Post, _client.BaseUrl, profile, _host.KnownSettings, _dockedChannelId);
        model.Open(browse);
        // The one view there is. The Full Guide is made here for LiveView.Guide.
        ILiveView view = new OnNowView(_context, model, _reads, Post, OpenTitle);
        model.Changed += Draw;
        _viewHost.Child = view.Element;
        _noticeHost.Child = view.Notice;
        return (model, view);
    }

    /// <summary>Another profile, or another size of text: everything is made again, for whoever is here now.</summary>
    private void Remake(LiveBrowse browse)
    {
        var active = _active;
        Deactivate();
        _model.Changed -= Draw;
        _view.Dispose();
        _model.Dispose();
        (_model, _view) = Make(browse);
        if (active) Activate();
        else Draw();
    }

    /// <summary>The picture the page is docked beside is another channel's now.</summary>
    internal void SetDockedChannel(string channelId)
    {
        _dockedChannelId = channelId;
        _model.Dock(channelId);
    }

    /// <summary>Goes to an address on this page.</summary>
    internal void Open(LiveBrowse browse) => _model.Open(browse);

    /// <summary>The page is on screen: it reads, and follows the clock.</summary>
    internal void Activate()
    {
        if (_active || _disposed) return;
        if (_client.CaptureIdentityContext().ProfileId != _model.ProfileId)
        {
            Remake(LiveBrowse.Everything);
            Activate();
            return;
        }
        if ((App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1) != _context.TextScale) Remake(_model.Browse);
        _active = true;
        AskForArtwork();
        _reads.ViewerChanged += OnViewerChanged;
        _reads.WindowShownChanged += OnMoment;
        _reads.Clock.Changed += OnMoment;
        _context.Now = _reads.Clock.Now;
        TellTime(force: false);
        _model.Activate();
        _view.Activate();
        _clock.Start();
        Draw();
        _view.Tick();
    }

    /// <summary>Nobody sees the page: it stops. What it shows stays drawn for the way back.</summary>
    internal void Deactivate()
    {
        if (!_active) return;
        _active = false;
        _reads.ViewerChanged -= OnViewerChanged;
        _reads.WindowShownChanged -= OnMoment;
        _reads.Clock.Changed -= OnMoment;
        _clock.Stop();
        _dialogClose?.Invoke();
        _view.Deactivate();
        _model.Deactivate();
    }

    private void OnViewerChanged() => Post(() =>
    {
        if (_active && _client.CaptureIdentityContext().ProfileId is var profile && profile != _model.ProfileId) Remake(LiveBrowse.Everything);
        // The same profile under another sign-in: what was read is gone, and is read again.
        else if (_active) Remake(_model.Browse);
    });

    private void OnMoment() => Post(() => { if (_active && _reads.WindowShown) Tick(); });

    private void Tick()
    {
        if (!_reads.WindowShown) return;
        _context.Now = _reads.Clock.Now;
        DrawClock();
        _view.Tick();
    }

    /// <summary>The words for times: for the zone, the 12 or 24 hours, and the language of the moment.</summary>
    private void TellTime(bool force)
    {
        var format = _settings.Load().UiTimeFormat;
        if (!force && _timeFormat == format && _context.Time.ZoneId == _model.Zone) return;
        _timeFormat = format;
        _context.Time = new(_model.Zone, format);
        _context.Version++;
        if (!force) _view.Redraw();
    }

    private void Redraw()
    {
        _context.Version++;
        Draw();
        _view.Redraw();
    }

    private void Draw()
    {
        if (_model.Settings is { } settings) _host.Keep(_model.ProfileId, settings);
        TellTime(force: false);
        DrawHeader();
        DrawFilters();
        var filter = _model.Browse.Filter.Key;
        if (filter != _shownFilter)
        {
            // Another set of channels starts from its head.
            _shownFilter = filter;
            if (_page.VerticalOffset > 0) _page.ChangeView(null, 0, null, true);
        }
        _view.Show(_model);
    }

    private void Fit(double width)
    {
        if (width <= 0) return;
        var viewport = _dockedChannelId == null ? WebUiViewport.Width(this, width) : width;
        var gutter = PageHeaderMetrics.Gutter(viewport);
        var top = viewport >= 1024 ? 32 : 16;
        _column.Padding = new(gutter, top, gutter, top + 24);
        FitHeader(width - 2 * gutter, viewport);
        FitFilters(width - 2 * gutter);
    }

    /// <summary>How large On Now draws artwork, in device pixels, for the server to give that size.</summary>
    private void AskForArtwork()
    {
        // Asked before the page is in the window, for its very first read.
        var scale = (XamlRoot ?? App.MainWindowInstance?.Content?.XamlRoot)?.RasterizationScale ?? 1;
        // As many cards of 232 and more stand in a row as fit: few pages draw one wider than this.
        const double card = 360;
        _reads.OnNowArtwork = new((int)Math.Ceiling(card * scale), (int)Math.Ceiling(card * 9 / 16 / 1.5 * scale), 300);
    }

    // ---- what the channels' controls do -----------------------------------------------------------------------

    private async void Watch(TvChannel channel)
    {
        if (App.Services.GetService<ILiveChannelPlayer>() is not { } player) return;
        try { await player.OpenAsync(new(channel.Id, _model.ProfileId, Browse, Replace: _dockedChannelId != null)); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            LocalLog.AppendException("errors.txt", error, "live_open_channel");
            var name = LiveProgramText.ChannelName(channel);
            App.Services.GetRequiredService<ToastService>().Error(LiveStrings.Failure(error, LiveStrings.Get("tv.live.switchFailed", $"Couldn\u2019t switch to {name}", ("channel", name))));
        }
    }

    private async void ToggleFavorite(TvChannel channel)
    {
        try { await _reads.SetFavoriteAsync(channel.Id, !channel.Favorite); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            App.Services.GetRequiredService<ToastService>().Error(LiveStrings.Failure(error, LiveStrings.Get("web.tv.favorite.saveFailed", "Couldn\u2019t update favorites.")));
        }
    }

    private void OpenTitle(string id) => App.Services.GetRequiredService<NavigationService>().Navigate<ItemDetailPage>(new ItemDetailNavigationArgs(id));

    // ---- keys pressed beside the page, while it is docked ------------------------------------------------------

    /// <summary>Page Up and Down scroll the channels, and digits go to the search. True when the key was taken.</summary>
    internal bool TryHandleKey(int virtualKey)
    {
        var key = (VirtualKey)virtualKey;
        if (key is VirtualKey.PageUp or VirtualKey.PageDown)
        {
            var step = Math.Max(120, _page.ViewportHeight * .9);
            _page.ChangeView(null, Math.Clamp(_page.VerticalOffset + (key == VirtualKey.PageDown ? step : -step), 0, _page.ScrollableHeight), null, !SystemMotion.AnimationsEnabled);
            return true;
        }
        var digit = key switch
        {
            >= VirtualKey.Number0 and <= VirtualKey.Number9 => key - VirtualKey.Number0,
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => key - VirtualKey.NumberPad0,
            _ => -1,
        };
        if (digit < 0) return false;
        _search.Text += digit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _search.SelectionStart = _search.Text.Length;
        _search.Focus(FocusState.Keyboard);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Deactivate();
        _disposed = true;
        _model.Changed -= Draw;
        _view.Dispose();
        _model.Dispose();
    }
}

/// <summary>What stands at the head of a row and what stands at its end, on one line where both fit and on two where they do not.</summary>
internal sealed class LiveSplitRow : Panel
{
    internal double Gap { get; init; } = 8;
    private bool _stacked;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        var (head, end) = (Children[0], Children[1]);
        head.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        end.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _stacked = head.DesiredSize.Width + Gap + end.DesiredSize.Width > availableSize.Width + LayoutTolerance.Fit;
        if (_stacked)
        {
            head.Measure(new(availableSize.Width, double.PositiveInfinity));
            end.Measure(new(availableSize.Width, double.PositiveInfinity));
        }
        return new(double.IsInfinity(availableSize.Width) ? head.DesiredSize.Width + Gap + end.DesiredSize.Width : availableSize.Width,
            _stacked ? head.DesiredSize.Height + Gap + end.DesiredSize.Height : Math.Max(head.DesiredSize.Height, end.DesiredSize.Height));
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        var (head, end) = (Children[0].DesiredSize, Children[1].DesiredSize);
        var line = Math.Max(head.Height, end.Height);
        Children[0].Arrange(_stacked ? new(0, 0, finalSize.Width, head.Height) : new(0, (line - head.Height) / 2, head.Width, head.Height));
        Children[1].Arrange(_stacked ? new(0, head.Height + Gap, finalSize.Width, end.Height) : new(Math.Max(0, finalSize.Width - end.Width), (line - end.Height) / 2, end.Width, end.Height));
        return finalSize;
    }
}
