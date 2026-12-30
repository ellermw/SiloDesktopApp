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
    private readonly Border _viewHost = new();
    private readonly Border _noticeHost = new() { VerticalAlignment = VerticalAlignment.Bottom, Margin = new(16, 0, 16, 24) };
    private readonly LiveContext _context;
    private readonly LiveBrowse _openingBrowse;
    private LiveViewModel _model;
    private ILiveView _view;
    private LiveView _shownView;
    private string? _timeFormat;
    private string _shownFilter = "";
    private bool _active, _disposed;

    internal LiveBrowserView(LiveBrowse browse, string? dockedChannelId = null, LiveDockEntry? entry = null)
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
            ShowInGuide = (channel, at) => _model!.ShowInGuide(channel.Id, at),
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
        (_model, _view) = Make(browse, entry);
        _openingBrowse = _model.Browse;

        _clock.Tick += (_, _) => Tick();
        SizeChanged += (_, args) => Fit(args.NewSize.Width);
        // What stands over the guide decides how much of the window is left for it.
        _header.SizeChanged += (_, _) => FillPage();
        _filters.SizeChanged += (_, _) => FillPage();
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
    internal LiveBrowse CurrentBrowse => _model.Browse;
    internal string Browse => CurrentBrowse.ToString();
    internal LiveDockVisit CaptureVisit() => new(Browse, _model.Choices);
    internal string? ProfileId => _model.ProfileId;
    internal ScrollViewer PageScroller => _page;
    internal LiveView View => _model.View;
    /// <summary>The page went from one view to the other: the guide takes the sidebar's room.</summary>
    internal event Action? ViewSwitched;

    private void Post(Action action) => DispatcherQueue.TryEnqueue(() => action());

    private (LiveViewModel, ILiveView) Make(LiveBrowse browse, LiveDockEntry? entry = null, bool exact = false)
    {
        var profile = _client.CaptureIdentityContext().ProfileId;
        _context.ProfileId = profile;
        _context.TextScale = App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1;
        var model = new LiveViewModel(_reads, _pageSettings, _settings, Post, _client.BaseUrl, profile, _host.KnownSettings, _dockedChannelId);
        // A rebuild keeps the current selection (even All), but takes preferences from the new model.
        model.Open(browse, entry?.TakeChoices(), exact: exact || entry != null);
        // The guide's artwork is asked for before its first read.
        AskForArtwork();
        var view = MakeView(model);
        model.Changed += Draw;
        return (model, view);
    }

    private ILiveView MakeView(LiveViewModel model)
    {
        _shownView = model.View;
        ILiveView view = _shownView == LiveView.Guide ? new GuideView(_context, model, _reads, Post, OpenTitle) : new OnNowView(_context, model, _reads, Post, OpenTitle);
        _viewHost.Margin = new(0, view.FillsPage ? 0 : 4, 0, 0);
        // Any height until the window's is known: one that scrolls has none of its own.
        _viewHost.Height = view.FillsPage ? 480 : double.NaN;
        // The page's text was sized as it opened: a view that takes the place of another is sized as it comes.
        void Sized(object sender, RoutedEventArgs args)
        {
            view.Element.Loaded -= Sized;
            LiveUi.Read(view.Element);
        }
        view.Element.Loaded += Sized;
        _viewHost.Child = view.Element;
        _noticeHost.Child = view.Notice;
        return view;
    }

    /// <summary>The other view takes this one's place, or a guide opened long ago another guide's.</summary>
    private void SwitchView()
    {
        if (_active) _view.Deactivate();
        _view.Dispose();
        var switched = _shownView != _model.View;
        _view = MakeView(_model);
        if (ActualWidth > 0) Fit(ActualWidth);
        if (_active) _view.Activate();
        if (switched) ViewSwitched?.Invoke();
    }

    /// <summary>Another profile, or another size of text: everything is made again, for whoever is here now.</summary>
    private void Remake(LiveBrowse? current = null)
    {
        var active = _active;
        Deactivate();
        _model.Changed -= Draw;
        _view.Dispose();
        _model.Dispose();
        (_model, _view) = Make(current ?? LiveBrowse.Everything, exact: current != null);
        if (ActualWidth > 0) Fit(ActualWidth);
        if (active) Activate();
        else Draw();
    }

    /// <summary>The picture the page is docked beside is another channel's now.</summary>
    internal void SetDockedChannel(string channelId, LiveBrowse? restore = null)
    {
        _dockedChannelId = channelId;
        // Only replace an untouched guide. Address edits replace the immutable Browse even if the
        // viewer returns to the same address; navigation in the grid need not change it at all.
        if (restore != null && ReferenceEquals(_model.Browse, _openingBrowse) && _view is GuideView { Model.HasNavigated: false }) Remake(restore);
        else _model.Dock(channelId);
    }

    /// <summary>Goes to an address on this page.</summary>
    internal void Open(LiveBrowse browse, LiveDockEntry? entry = null) => _model.Open(browse, entry?.TakeChoices(), exact: entry != null);

    internal Task CatchUpAfterReconnectAsync() => _model.CatchUpAfterReconnectAsync();

    /// <summary>The page is on screen: it reads, and follows the clock.</summary>
    internal void Activate()
    {
        if (_active || _disposed) return;
        if (!_model.IsCurrent())
        {
            Remake();
            Activate();
            return;
        }
        if ((App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1) != _context.TextScale) Remake(_model.Browse);
        if (_view is GuideView { IsOutdated: true }) SwitchView();
        AskForArtwork();
        _reads.ViewerChanged += OnViewerChanged;
        _reads.WindowShownChanged += OnMoment;
        _reads.Clock.Changed += OnMoment;
        _context.Now = _reads.Clock.Now;
        TellTime(force: false);
        // Reloading the dock's choices can synchronously replace the view. Activate only the resulting view.
        _model.Activate();
        _active = true;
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
        if (_active && _client.CaptureIdentityContext().ProfileId is var profile && profile != _model.ProfileId) Remake();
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
        if (_shownView != _model.View) SwitchView();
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
        var tall = XamlRoot?.Size.Height ?? ActualHeight;
        var low = _view.FillsPage && tall < 501 && viewport >= 568;
        if (low) top = 8;
        _column.Padding = new(gutter, top, gutter, _view.FillsPage ? top : top + 24);
        _column.Spacing = low ? 4 : 12;
        FitHeader(width - 2 * gutter, viewport, low);
        FitFilters(width - 2 * gutter);
        _view.Fit(width - 2 * gutter, viewport, tall);
        FillPage();
    }

    /// <summary>
    /// Gives the guide what is left of the window under the page's controls, so that it scrolls and the page does not. A window too
    /// low for it scrolls the page.
    /// </summary>
    private void FillPage()
    {
        if (!_view.FillsPage || ActualHeight <= 0 || _header.ActualHeight <= 0) return;
        var over = _column.Padding.Top + _header.ActualHeight + _column.Spacing + (_filters.Visibility == Visibility.Visible ? _filters.ActualHeight + _column.Spacing : 0);
        var height = Math.Max(_view.LeastHeight, Math.Floor(ActualHeight - over - _column.Padding.Bottom));
        if (_viewHost.Height != height) _viewHost.Height = height;
    }

    /// <summary>How large the views draw artwork, in device pixels, for the server to give that size.</summary>
    private void AskForArtwork()
    {
        // Asked before the page is in the window, for its very first read.
        var scale = (XamlRoot ?? App.MainWindowInstance?.Content?.XamlRoot)?.RasterizationScale ?? 1;
        // As many cards of 232 and more stand in a row as fit: few pages draw one wider than this.
        const double card = 360;
        _reads.OnNowArtwork = new((int)Math.Ceiling(card * scale), (int)Math.Ceiling(card * 9 / 16 / 1.5 * scale), 300);
        // The guide draws its programs' pictures in the details beside it.
        _reads.GuideArtwork = new((int)Math.Ceiling(420 * scale), (int)Math.Ceiling(160 * scale), 360);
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

    private async void OpenTitle(string id)
    {
        if (_disposed || !_model.IsCurrent()) return;
        // The full-size stage covers the frame, even if it already holds this title. The shell bar does not.
        if (_dockedChannelId != null && App.Services.GetService<PlayerService>() is { IsLiveTv: true, IsLiveDocked: false } player)
        {
            try { await player.CloseAsync(); }
            catch (Exception error)
            {
                LocalLog.AppendException("errors.txt", error, "live_open_title");
                return;
            }
            if (!_model.IsCurrent() || player.State != PlayerState.Idle) return;
        }
        App.Services.GetRequiredService<NavigationService>().Navigate<ItemDetailPage>(new ItemDetailNavigationArgs(id));
    }

    // ---- keys pressed beside the page, while it is docked ------------------------------------------------------

    /// <summary>Page Up and Down scroll the channels, and digits go to the search. True when the key was taken.</summary>
    internal bool TryHandleKey(int virtualKey)
    {
        var key = (VirtualKey)virtualKey;
        if (key is VirtualKey.PageUp or VirtualKey.PageDown)
        {
            if (_view.FillsPage) return _view.Page(key == VirtualKey.PageDown ? 1 : -1);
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
        // It starts a search anew: the ones after it are typed into the box, which has the focus by then.
        _search.Text = digit.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

/// <summary>
/// The page's filters on as many lines as they need: what is first stands at the head, the others at the end of its line, and
/// what does not fit there goes on at the head of the next. Each line is centered on its own height.
/// </summary>
internal sealed class LiveFilterRow : Panel
{
    private const double Gap = 8;
    private readonly List<(int Start, int End, double Width, double Height)> _lines = [];

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        _lines.Clear();
        var (start, width, height) = (0, 0d, 0d);
        for (var at = 0; at < Children.Count; at++)
        {
            var child = Children[at];
            child.Measure(new(availableSize.Width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (size.Width <= 0) continue;
            var next = width > 0 ? width + Gap + size.Width : size.Width;
            if (width > 0 && next > availableSize.Width + LayoutTolerance.Fit)
            {
                _lines.Add((start, at, width, height));
                (start, next, height) = (at, size.Width, 0);
            }
            (width, height) = (next, Math.Max(height, size.Height));
        }
        if (width > 0) _lines.Add((start, Children.Count, width, height));
        return new(double.IsInfinity(availableSize.Width) ? _lines.Select(line => line.Width).DefaultIfEmpty().Max() : availableSize.Width,
            _lines.Sum(line => line.Height) + Gap * Math.Max(0, _lines.Count - 1));
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        var y = 0d;
        foreach (var (start, end, width, height) in _lines)
        {
            var x = 0d;
            for (var at = start; at < end; at++)
            {
                var size = Children[at].DesiredSize;
                if (size.Width <= 0)
                {
                    Children[at].Arrange(new(0, y, 0, 0));
                    continue;
                }
                Children[at].Arrange(new(x, y + (height - size.Height) / 2, size.Width, size.Height));
                x += size.Width + Gap;
                if (at == 0) x += Math.Max(0, finalSize.Width - width);
            }
            y += height + Gap;
        }
        return finalSize;
    }
}
