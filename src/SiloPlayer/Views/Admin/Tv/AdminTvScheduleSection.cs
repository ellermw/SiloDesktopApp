using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// What a virtual channel plays and how, under a live preview of both (official WebUI <c>pages/admin-tv/ChannelPlaysPanel.tsx</c> at
/// cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565). The channel's page hosts it and saves; <see cref="AdminTvScheduleController"/> holds the draft.
/// <para>The views are made once and draw what the controller says into themselves, once a turn however much changed in it.</para>
/// </summary>
internal sealed class AdminTvScheduleSection : IAdminTvScheduleSection
{
    /// <summary>What a control that is reached by keyboard keeps clear of: the preview over it, and the page's save bar under it.</summary>
    private const double ClearOver = 208, ClearUnder = 112;
    private const double Gap = 20;

    private readonly AdminTvScheduleController _section;
    private readonly LivePageSettings? _zones;
    private readonly AdminTvLogos _logos = new();
    private readonly CancellationTokenSource _life = new();
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    private readonly StackPanel _root = new() { Spacing = Gap };
    private readonly AdminTvScheduleTouch _touch = new();
    private readonly AdminTvSchedulePane _pane;
    private readonly AdminTvSchedulePanel _what, _how;
    private readonly AdminTvScheduleVersions _versions;
    private readonly AdminTvScheduleSources _sources;
    private readonly AdminTvScheduleRules _rules;
    private readonly AdminTvScheduleEpisodes _episodes;
    private readonly AdminTvScheduleOrder _order;
    private readonly Border _episodesPart;
    private readonly Border _resave;
    // Everything but the preview is off while a save runs: its answer replaces the inputs.
    private readonly ContentControl _inputs;
    private readonly AdminTvSchedulePin _pin;
    private string? _timeFormat;
    private bool _drawing, _drawingPane, _started, _disposed;

    internal AdminTvScheduleSection(AdminTvScheduleApi api, AdminTvScheduleContext context)
    {
        _zones = App.Services.GetService<LivePageSettings>();
        _section = new(api, context.Owner, context.ChannelId, context.StoredRule, context.Airing, context.Preset, Times());
        _pane = new(_section.Preview, _touch, () => _disposed ? null : _logos);
        _versions = new(_section, _touch);
        _sources = new(_section, _touch);
        _rules = new(_section, api, context.Owner, _touch);
        _episodes = new(_section, _touch);
        _order = new(_section, _touch);

        Border Part(FrameworkElement content) => new() { Child = content, BorderBrush = AdminMonitorLine, BorderThickness = new(0, 1, 0, 0), Padding = new(0, 16, 0, 0) };
        _episodesPart = Part(_episodes.Root);
        _what = new("TvScheduleWhat", new StackPanel
        {
            Spacing = 16, Children = { AdminTvScheduleUi.Heading(Text.T("builder.what.title"), 16, AutomationHeadingLevel.Level2), _versions.Root, Over(_sources.Root), Part(_rules.Root), _episodesPart },
        });
        _how = new("TvScheduleHow", _order.Root);
        _inputs = new()
        {
            IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = Gap, Children = { Over(_what), _how } },
        };
        _resave = Kit.Named(Kit.Warning("triangle-alert", Kit.Text(Text.T("builder.plays.needsResave"))), "TvScheduleNeedsResave");
        _root.Children.Add(_resave);
        _root.Children.Add(Over(_pane.Root));
        _root.Children.Add(_inputs);
        _pin = new(_root, _pane.Root);

        _section.Changed += OnChanged;
        _section.Drawn += QueueDraw;
        _section.Preview.Changed += QueuePane;
        _root.Loaded += (_, _) => { Fit(); Start(); };
        _root.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) Fit(); };
        _inputs.BringIntoViewRequested += KeepClear;
        if (App.MainWindowInstance is { } window) Fit(window.Bounds.Width);
        Draw();
    }

    private static Brush AdminMonitorLine => Controls.AdminMonitorUi.Solid(Controls.AdminMonitorUi.Border, .7);

    /// <summary>What hangs out of it, or is moved over the others, is drawn over those that follow.</summary>
    private static T Over<T>(T element) where T : UIElement
    {
        Canvas.SetZIndex(element, 1);
        return element;
    }

    // --- The seam ------------------------------------------------------------------------------------------------------

    public FrameworkElement Root => _root;
    public event Action? Changed;
    public bool Dirty => _section.Dirty;
    public bool Touched => _section.Touched;
    public bool SelectsNothing => _section.SelectsNothing;
    public Task? PendingLibraries => _section.PendingLibraries;
    public bool AllLibrariesGone => _section.AllLibrariesGone;
    public bool OrderUnavailable => _section.OrderUnavailable;
    public JsonObject? WriteBody() => _section.WriteBody();
    public string FormatTime(DateTimeOffset at) => _section.Preview.Times.Time(at);
    public void Adopt(string channelId, JsonObject? storedRule, bool airing) => _section.Adopt(channelId, storedRule, airing);
    public void Discard() => _section.Discard();
    public void ShowRefusals(IReadOnlyDictionary<string, string> refusals) => _section.ShowRefusals(refusals);

    public AdminTvScheduleRebase Rebase(JsonObject? latestRule, bool airing)
    {
        var carried = _section.Rebase(latestRule, airing);
        return new(carried.Updated, carried.Kept, carried.Overwrites);
    }

    public void ShowChannel(AdminTvScheduleChannel channel)
    {
        if (_disposed) return;
        _pane.Lane.ShowChannel(channel);
        _section.SetGuideMin(channel.GuideMinSeconds);
        Start();
    }

    public void SetBusy(bool busy)
    {
        _section.SetBusy(busy);
        if (busy) _rules.Close();
        _inputs.IsEnabled = !busy;
    }

    public bool FocusStart()
    {
        // What the preset put in place is there to take focus.
        Draw();
        return _section.StartsAt switch
        {
            AdminTvPresetFocus.Series or AdminTvPresetFocus.Collections => Focus(_sources.Focus),
            AdminTvPresetFocus.Libraries => Focus(_rules.FocusLibraries),
            AdminTvPresetFocus.Rule => Focus(_rules.FocusRule),
            _ => false,
        };
    }

    public void FocusSources() => Focus(_sources.Focus);
    public void FocusLibraries() => Focus(_rules.FocusLibraries);

    /// <summary>A control that has only just come can take focus once it is laid out.</summary>
    private bool Focus(Func<bool> focus)
    {
        if (!focus()) _queue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (!_disposed) focus(); });
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _section.Changed -= OnChanged;
        _section.Drawn -= QueueDraw;
        _section.Preview.Changed -= QueuePane;
        _sources.Close();
        _rules.Close();
        _pin.Dispose();
        _life.Cancel();
        _life.Dispose();
        _section.Dispose();
        _logos.Dispose();
    }

    // --- Starting ------------------------------------------------------------------------------------------------------

    private void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        _section.Start();
        Draw();
        if (_zones is { Known: null } zones) _ = ReadZoneAsync(zones);
    }

    /// <summary>The viewer's own zone and way of writing times, as the guide has them.</summary>
    private LiveTimeText Times()
    {
        try { _timeFormat ??= App.Services.GetService<SettingsService>()?.Load().UiTimeFormat; }
        catch (Exception) { }
        return new((_zones?.Known ?? LivePageSettingsValues.None).Zone, _timeFormat);
    }

    private async Task ReadZoneAsync(LivePageSettings zones)
    {
        try { await zones.GetAsync(_life.Token); }
        // Without it the times are of this PC's zone.
        catch (Exception) { return; }
        var times = Times();
        if (!_disposed && times.ZoneId != _section.Preview.Times.ZoneId) _section.Preview.Times = times;
    }

    // --- Drawing -------------------------------------------------------------------------------------------------------

    private void OnChanged() => Changed?.Invoke();

    private void QueueDraw()
    {
        if (_drawing || _disposed) return;
        _drawing = _queue.TryEnqueue(() =>
        {
            _drawing = false;
            Guarded(Draw);
        });
    }

    /// <summary>The preview changes with every key that is typed: it is drawn by itself.</summary>
    private void QueuePane()
    {
        if (_drawingPane || _disposed) return;
        _drawingPane = _queue.TryEnqueue(() =>
        {
            _drawingPane = false;
            Guarded(_pane.Draw);
        });
    }

    private void Guarded(Action draw)
    {
        if (_disposed) return;
        try { draw(); }
        // A dispatcher callback must not throw into WinUI's message loop.
        catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv channel schedule draw"); }
    }

    private void Draw()
    {
        if (_disposed) return;
        Kit.Show(_resave, _section.NeedsResave);
        _versions.Draw();
        _sources.Draw();
        _rules.Draw();
        Kit.Show(_episodesPart, _section.ShowsEpisodes);
        _episodes.Draw();
        _order.Show();
        _pane.Draw();
    }

    private void Fit()
    {
        if (_root.XamlRoot?.Size.Width is > 0 and var width) Fit(width);
    }

    private void Fit(double window)
    {
        _touch.Fit(window);
        _what.Fit(window);
        _how.Fit(window);
        _sources.Fit(window);
        _episodes.Fit(window);
        _order.Fit(window);
        _pane.Fit(window);
    }

    private void KeepClear(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        // Asked for in a place of its own, such as the middle, it is clear already.
        if (!double.IsNaN(args.VerticalAlignmentRatio) || !_pin.IsOn) return;
        var over = Math.Max(ClearOver, _pane.Root.ActualHeight + 2 * AdminTvSchedulePin.Top);
        var place = args.TargetRect;
        args.TargetRect = new(place.X, place.Y - over, place.Width, place.Height + over + ClearUnder);
    }
}

/// <summary>
/// Keeps the preview in view while what is under it scrolls (CSS <c>position: sticky</c>), as far as the section goes. The compositor moves it against the
/// scroll in the same frame: nothing trembles, and nothing is done here for a frame.
/// </summary>
internal sealed class AdminTvSchedulePin : IDisposable
{
    /// <summary>How far from the top of the view it stays.</summary>
    internal const double Top = 8;

    private readonly FrameworkElement _section, _held;
    private ScrollViewer? _scroller;
    private FrameworkElement? _content;
    private CompositionPropertySet? _scroll, _place;
    private ExpressionAnimation? _stay;
    private (double Top, double Most) _placed = (double.NaN, double.NaN);

    /// <summary>The window has the height for it.</summary>
    internal bool IsOn { get; private set; }

    internal AdminTvSchedulePin(FrameworkElement section, FrameworkElement held)
    {
        (_section, _held) = (section, held);
        section.Loaded += OnLoaded;
        section.Unloaded += OnUnloaded;
        section.SizeChanged += OnResized;
        held.SizeChanged += OnResized;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_scroller != null) return;
        for (var at = VisualTreeHelper.GetParent(_section); at != null && _scroller == null; at = VisualTreeHelper.GetParent(at)) _scroller = at as ScrollViewer;
        if (_scroller?.Content is not FrameworkElement content) { _scroller = null; return; }
        _content = content;
        // What stands over the section moves it.
        content.SizeChanged += OnResized;
        _scroller.SizeChanged += OnResized;
        _scroll = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(_scroller);
        var compositor = _scroll.Compositor;
        _place = compositor.CreatePropertySet();
        _place.InsertScalar("Top", 0);
        _place.InsertScalar("Most", 0);
        _placed = (double.NaN, double.NaN);
        _stay = compositor.CreateExpressionAnimation("Vector3(0, Clamp(-scroll.Translation.Y - place.Top, 0, place.Most), 0)");
        _stay.SetReferenceParameter("scroll", _scroll);
        _stay.SetReferenceParameter("place", _place);
        _stay.Target = "Translation";
        _held.StartAnimation(_stay);
        Place();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) { if (!_section.IsLoaded) Release(); }

    private void OnResized(object sender, SizeChangedEventArgs args) => Place();

    private void Place()
    {
        if (_scroller is not { } scroller || _content is not { } content || _place is not { } place) return;
        double top;
        try { top = content.Margin.Top + _section.TransformToVisual(content).TransformPoint(default).Y; }
        // The section is on its way out of the page.
        catch (ArgumentException) { return; }
        // Where it stands in the section by the layout, without what it was moved by.
        var within = _held.ActualOffset.Y;
        IsOn = (scroller.XamlRoot?.Size.Height ?? 0) > AdminTvScheduleUi.Tall;
        var next = (Top: top + within - Top, Most: IsOn ? Math.Max(0, _section.ActualHeight - within - _held.ActualHeight) : 0);
        if (next == _placed) return;
        _placed = next;
        place.InsertScalar("Top", (float)next.Top);
        place.InsertScalar("Most", (float)next.Most);
    }

    private void Release()
    {
        if (_scroller == null) return;
        if (_content != null) _content.SizeChanged -= OnResized;
        _scroller.SizeChanged -= OnResized;
        if (_stay != null) _held.StopAnimation(_stay);
        _held.Translation = default;
        (_scroller, _content, _scroll, _place, _stay) = (null, null, null, null, null);
    }

    public void Dispose()
    {
        _section.Loaded -= OnLoaded;
        _section.Unloaded -= OnUnloaded;
        _section.SizeChanged -= OnResized;
        _held.SizeChanged -= OnResized;
        Release();
    }
}
