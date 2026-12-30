using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Services.PlaybackMenus;
using SiloPlayer.Views.Admin;
using Windows.Foundation;
using Windows.Graphics;
using VirtualKey = Windows.System.VirtualKey;

namespace SiloPlayer.Services.Companion;

/// <summary>What the controls take of the video: their height and the end of the top bar in pixels, and whether the transport floats over the picture.</summary>
internal readonly record struct CompanionMetrics(int ControlsHeight, int TopEnd, bool FloatingTransport);

/// <summary>
/// The Watch Companion panel (official CompanionPanel): a side panel beside the picture, a bottom sheet on a narrow player and a
/// side drawer on a short landscape one. It is a window of the video that takes the keyboard when it is opened or clicked and
/// stays open while the video is used. It draws <see cref="WatchCompanionSession.View"/> and decides nothing.
/// </summary>
internal sealed class PlaybackCompanionPanel : CompanionSurface
{
    internal const double PanelWidth = 372, SideInset = 12, TopInset = 72, MinimumBottom = 96;
    internal const double NarrowWidth = 640, ShortHeight = 512;

    private readonly Action<bool> _close;
    private readonly ContentControl _root;
    private readonly Border _frame;
    private readonly Border _handle;
    private readonly Grid _header, _railRow;
    private readonly TextBlock _title;
    private readonly Button _closeButton;
    private readonly CompanionTabRail _rail;
    // Where the rail is. Its own Parent is null until the window is first laid out.
    private Grid _railHost;
    private readonly Dictionary<CompanionTab, CompanionTabView> _tabs;
    private CompanionTab? _shownTab;
    private bool _railInHeader;
    private long _language = -1;

    /// <param name="close">The viewer closes the panel; true from the keyboard.</param>
    /// <param name="activity">The pointer moves over the panel.</param>
    internal PlaybackCompanionPanel(MpvVideoWindow owner, WatchCompanionSession session, Action<bool> close, Action<WatchAnswerSource> playElsewhere, Action activity)
        : this(owner, session, close, playElsewhere, activity, new ContentControl
        {
            RequestedTheme = ElementTheme.Dark, IsTabStop = true, UseSystemFocusVisuals = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        }) { }

    private PlaybackCompanionPanel(MpvVideoWindow owner, WatchCompanionSession session, Action<bool> close, Action<WatchAnswerSource> playElsewhere, Action activity, ContentControl root)
        : base(owner, root, WatchCompanionText.Title, activates: true)
    {
        _close = close; _root = root;
        _tabs = new()
        {
            [CompanionTab.Previously] = new PreviouslyTabView(session), [CompanionTab.SoFar] = new SoFarTabView(session),
            [CompanionTab.JustSaid] = new JustSaidTabView(session), [CompanionTab.Ask] = new AskTabView(session, playElsewhere),
        };

        _title = new TextBlock
        {
            FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = PlaybackMenuStyle.Paper, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        AutomationProperties.SetHeadingLevel(_title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        _closeButton = CompanionParts.IconButton("x", WatchCompanionText.CloseButton, () => close(false));
        _header = new Grid { ColumnSpacing = 12, Padding = new Thickness(16, 10, 8, 6) };
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.Children.Add(_title);
        Grid.SetColumn(_closeButton, 1);
        _header.Children.Add(_closeButton);

        var body = new Grid();
        foreach (var tab in _tabs.Values) body.Children.Add(tab);
        _rail = new CompanionTabRail(session.SelectTab);
        _railRow = new Grid { Margin = new Thickness(12, 8, 12, 4) };
        _railRow.Children.Add(_rail);
        _railHost = _railRow;
        _handle = new Border { Width = 40, Height = 5, CornerRadius = new CornerRadius(2.5), Background = PlaybackMenuStyle.Rgb(71, 255, 255, 255), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };

        var panel = new Grid();
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) panel.RowDefinitions.Add(new RowDefinition { Height = height });
        FrameworkElement[] rows = [_handle, _header, body, _railRow];
        for (var row = 0; row < rows.Length; row++) { Grid.SetRow(rows[row], row); panel.Children.Add(rows[row]); }
        // Solid, not glass: the system's glass turns plain whenever another window is active, and this one stays open then.
        _frame = new Border
        {
            Background = PlaybackMenuStyle.Panel, BorderBrush = PlaybackMenuStyle.Hairline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(PlaybackMenuStyle.PanelRadius),
            Padding = new Thickness(0, 5, 0, 5), Child = panel,
        };
        root.Content = _frame;
        root.PreviewKeyDown += OnKeyDown;
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, _) => activity()), true);
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            owner.SetTouchInput(args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch);
            activity();
        }), true);
        Relabel();
    }

    internal CompanionMetrics Metrics { get; set; }
    internal FrameworkElement Root => _root;

    private void Relabel()
    {
        _language = SiloPlayer.Core.Localization.AppStrings.Current.Generation;
        // The words follow the interface language; the panel keeps its side of the video, where its button is.
        AppLocalization.ApplyDirection(_root);
        AutomationProperties.SetName(_root, WatchCompanionText.Title);
        AutomationProperties.SetName(_closeButton, WatchCompanionText.CloseButton);
    }

    internal void Apply(WatchCompanionView view)
    {
        if (_language != SiloPlayer.Core.Localization.AppStrings.Current.Generation) Relabel();
        var tabs = view.Tabs.InOrder();
        _rail.Set(tabs, view.ActiveTab);
        PlaceRail(tabs.Count > 1);
        CompanionParts.SetText(_title, WatchCompanionText.Tab(view.ActiveTab));
        var active = _tabs[view.ActiveTab];
        if (_shownTab != view.ActiveTab)
        {
            var focusInside = _shownTab is { } left && CompanionParts.HasFocus(_tabs[left]);
            if (_shownTab is { } old) { CompanionParts.Show(_tabs[old], false); _tabs[old].Reset(); }
            _shownTab = view.ActiveTab;
            active.Apply(view);
            CompanionParts.Show(active, true);
            if (focusInside) _root.Focus(FocusState.Programmatic);
        }
        else active.Apply(view);
    }

    /// <summary>The panel opens: on the keyboard's side it starts at the panel itself, as the official one does.</summary>
    internal void Open(bool activate)
    {
        Show(activate);
        if (activate) _root.Focus(FocusState.Programmatic);
    }

    /// <summary>The panel closes. The next time, each tab opens as it did the first time.</summary>
    internal void Leave()
    {
        Hide();
        if (_shownTab is not { } tab) return;
        CompanionParts.Show(_tabs[tab], false);
        _tabs[tab].Reset();
        _shownTab = null;
    }

    // A window that closes does not unload its rows: what moves on them is stopped before it goes.
    protected override void OnNativeClosed()
    {
        Leave();
        _close(false);
    }

    public override void Dispose()
    {
        Leave();
        base.Dispose();
    }

    protected override void OnLaidOut()
    {
        App.Services?.GetService<AccessibilityService>()?.ApplySavedToNew(_root);
        if (IsForeground && !CompanionParts.HasFocus(_root)) _root.Focus(FocusState.Programmatic);
    }

    internal override void Place()
    {
        if (!TryGetVideo(out var video, out var scale)) return;
        var (bounds, corners) = Bounds(new Size(video.Width / scale, video.Height / scale), Metrics.ControlsHeight / scale, Metrics.FloatingTransport || Owner.UsesTouchInput);
        int width = (int)Math.Round(bounds.Width * scale), height = (int)Math.Round(bounds.Height * scale);
        Move(new RectInt32(video.X + (int)Math.Round(bounds.X * scale), video.Y + (int)Math.Round(bounds.Y * scale), width, height));
        var radius = corners == CompanionCorners.All ? PlaybackMenuStyle.PanelRadius : 20;
        Outline(width, height, (int)Math.Round(radius * scale), corners);
        var rightToLeft = _root.FlowDirection == FlowDirection.RightToLeft;
        _frame.CornerRadius = corners switch
        {
            // The outline is on the picture's side, which a mirrored panel calls its right.
            CompanionCorners.Start => rightToLeft ? new CornerRadius(0, radius, radius, 0) : new CornerRadius(radius, 0, 0, radius),
            CompanionCorners.Top => new CornerRadius(radius, radius, 0, 0),
            _ => new CornerRadius(radius),
        };
        CompanionParts.Show(_handle, corners == CompanionCorners.Top);
        _railInHeader = corners == CompanionCorners.Start;
        PlaceRail(_rail.Count > 1);
        _rail.Fill = Math.Max(0, bounds.Width - 2 - (_railInHeader ? 16 + 8 + 12 + 44 : 24) - 8);
    }

    /// <summary>Where the panel is over a video of this size, and which of its corners are round (player-hud.css <c>.hud-drawer</c>).</summary>
    internal static (Rect Bounds, CompanionCorners Corners) Bounds(Size video, double controlsHeight, bool transportMovesAside)
    {
        var bottom = Math.Max(MinimumBottom, controlsHeight);
        if (video.Width > video.Height && video.Height <= ShortHeight)
        {
            // A transport left in the bottom row cannot move aside, so there the drawer ends above it.
            var width = Math.Min(384, .55 * video.Width);
            var height = Math.Max(1, video.Height - (transportMovesAside ? 0 : bottom));
            return (new Rect(video.Width - width, 0, width, height), CompanionCorners.Start);
        }
        if (video.Width < NarrowWidth)
        {
            var height = Math.Min(470, .75 * video.Height);
            return (new Rect(0, video.Height - height, video.Width, height), CompanionCorners.Top);
        }
        // A bar with its own space under the picture can be taller than this leaves; the panel then keeps a usable height.
        var room = Math.Max(Math.Min(240, video.Height - TopInset), video.Height - TopInset - bottom);
        return (new Rect(video.Width - SideInset - PanelWidth, TopInset, PanelWidth, room), CompanionCorners.All);
    }

    // One rail, placed where it is seen: under the body, or in the title's place where the drawer has no height to spare.
    private void PlaceRail(bool tabbed)
    {
        var inHeader = tabbed && _railInHeader;
        CompanionParts.Show(_railRow, tabbed && !inHeader);
        CompanionParts.Show(_title, !inHeader);
        var host = inHeader ? _header : _railRow;
        if (host == _railHost) return;
        _railHost.Children.Remove(_rail);
        host.Children.Add(_rail);
        _railHost = host;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Escape or VirtualKey.GamepadB or VirtualKey.GoBack)) return;
        // A modified key is another shortcut.
        foreach (var modifier in new[] { VirtualKey.Shift, VirtualKey.Control, VirtualKey.Menu, VirtualKey.LeftWindows, VirtualKey.RightWindows })
            if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(modifier).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        args.Handled = true;
        _close(true);
    }
}

/// <summary>
/// The tab pills, on a rail that scrolls sideways when they do not fit. The edge with more past it fades, and the selected pill is
/// kept whole and clear of that fade. Left, Right, Home and End choose a tab.
/// </summary>
internal sealed class CompanionTabRail : Grid
{
    private const double Fade = 24;
    private readonly Action<CompanionTab> _select;
    private readonly CompanionPillPanel _pills = new();
    private readonly ScrollViewer _scroll;
    private readonly Border _start = Edge(start: true), _end = Edge(start: false);
    private IReadOnlyList<CompanionTab> _tabs = [];
    private CompanionTab _selected;

    internal CompanionTabRail(Action<CompanionTab> select)
    {
        _select = select;
        CornerRadius = new CornerRadius(24);
        Background = PlaybackMenuStyle.Hover;
        Padding = new Thickness(4);
        _scroll = new ScrollViewer
        {
            Content = _pills, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, ZoomMode = ZoomMode.Disabled, IsTabStop = false,
        };
        Children.Add(_scroll); Children.Add(_start); Children.Add(_end);
        _scroll.ViewChanged += (_, _) => Measure();
        _scroll.SizeChanged += (_, _) => { Measure(); Reveal(); };
        _pills.SizeChanged += (_, _) => { Measure(); Reveal(); };
        KeyDown += OnKeyDown;
    }

    internal int Count => _tabs.Count;
    /// <summary>The width the pills share when they fit.</summary>
    internal double Fill { set => _pills.Fill = value; }

    internal void Set(IReadOnlyList<CompanionTab> tabs, CompanionTab selected)
    {
        AutomationProperties.SetName(_scroll, WatchCompanionText.TabsLabel);
        if (!_tabs.SequenceEqual(tabs))
        {
            _tabs = tabs;
            _pills.Children.Clear();
            foreach (var tab in tabs) _pills.Children.Add(CompanionParts.Sized(Pill(tab)));
        }
        var moved = _selected != selected;
        _selected = selected;
        foreach (var (button, tab) in Pills)
        {
            var face = (Border)button.Content;
            var text = (TextBlock)face.Child;
            CompanionParts.SetText(text, WatchCompanionText.Tab(tab));
            AutomationProperties.SetName(button, text.Text);
            face.Background = tab == selected ? PlaybackMenuStyle.Paper : PlaybackMenuStyle.Clear;
            text.Foreground = tab == selected ? PlaybackMenuStyle.Rgb(255, 0, 0, 0) : PlaybackMenuStyle.Paper;
            button.IsTabStop = tab == selected;
            button.ChangeSelection(tab == selected);
        }
        if (moved) Reveal();
    }

    private IEnumerable<(SelectableButton Button, CompanionTab Tab)> Pills => _pills.Children.Cast<SelectableButton>().Zip(_tabs);

    private SelectableButton Pill(CompanionTab tab)
    {
        var button = new SelectableButton
        {
            MinWidth = 0, Height = 36, Padding = new Thickness(0), CornerRadius = new CornerRadius(18), SelectionContainer = _scroll, Choose = () => _select(tab),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            // The rail clips anything outside a pill, so the focus ring sits inside it.
            FocusVisualMargin = new Thickness(1),
            Content = new Border
            {
                CornerRadius = new CornerRadius(18), Padding = new Thickness(8, 0, 8, 0),
                Child = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap },
            },
        };
        PlaybackMenuStyle.Paint(button, PlaybackMenuStyle.Clear, PlaybackMenuStyle.Hover, PlaybackMenuStyle.Paper);
        // Choosing the selected tab again brings a pill scrolled away by hand back.
        button.Click += (_, _) => { if (tab == _selected) Reveal(); else _select(tab); };
        return button;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_tabs.Count < 2) return;
        var index = _tabs.ToList().IndexOf(_selected);
        var forward = FlowDirection == FlowDirection.RightToLeft ? VirtualKey.Left : VirtualKey.Right;
        int next;
        if (args.Key is VirtualKey.Left or VirtualKey.Right) next = (index + (args.Key == forward ? 1 : _tabs.Count - 1)) % _tabs.Count;
        else if (args.Key == VirtualKey.Home) next = 0;
        else if (args.Key == VirtualKey.End) next = _tabs.Count - 1;
        else return;
        args.Handled = true;
        var target = _tabs[next];
        _select(target);
        var button = Pills.First(pill => pill.Tab == target).Button;
        button.IsTabStop = true;
        button.Focus(FocusState.Keyboard);
    }

    private void Measure()
    {
        _start.Opacity = _scroll.HorizontalOffset > 1 ? 1 : 0;
        _end.Opacity = _scroll.ScrollableWidth - _scroll.HorizontalOffset > 1 ? 1 : 0;
    }

    private void Reveal()
    {
        if (_scroll.ScrollableWidth <= 0 || Pills.FirstOrDefault(pill => pill.Tab == _selected).Button is not { } button) return;
        // The scroll offset counts from the start of the row, whichever side that is.
        var left = _pills.OffsetOf(button);
        var right = left + button.ActualWidth;
        double offset = _scroll.HorizontalOffset;
        if (left - Fade < offset) offset = left - Fade;
        else if (right + Fade > offset + _scroll.ViewportWidth) offset = right + Fade - _scroll.ViewportWidth;
        else return;
        _scroll.ChangeView(Math.Clamp(offset, 0, _scroll.ScrollableWidth), null, null, disableAnimation: true);
    }

    private static Border Edge(bool start)
    {
        // The rail's own colour over the panel, solid at the edge.
        var fade = new LinearGradientBrush { StartPoint = new Point(start ? 0 : 1, 0), EndPoint = new Point(start ? 1 : 0, 0) };
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(255, 40, 40, 42), Offset = 0 });
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 40, 40, 42), Offset = 1 });
        return new Border { Width = Fade, Background = fade, IsHitTestVisible = false, Opacity = 0, HorizontalAlignment = start ? HorizontalAlignment.Left : HorizontalAlignment.Right };
    }
}

/// <summary>Lays the pills out in a row: each takes its own width, and what is left over is shared out equally (<c>flex: 1 0 auto</c>).</summary>
internal sealed class CompanionPillPanel : Panel
{
    private double _fill;

    internal double Fill
    {
        set { if (_fill == value) return; _fill = value; InvalidateMeasure(); }
    }

    internal double OffsetOf(UIElement pill)
    {
        double at = 0;
        var extra = Extra;
        foreach (var child in Children)
        {
            if (ReferenceEquals(child, pill)) return at;
            at += child.DesiredSize.Width + extra;
        }
        return at;
    }

    private double Extra => Children.Count == 0 ? 0 : Math.Max(0, _fill - Children.Sum(child => child.DesiredSize.Width)) / Children.Count;

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(Math.Max(_fill, Children.Sum(child => child.DesiredSize.Width)), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double at = 0;
        var extra = Extra;
        foreach (var child in Children)
        {
            var width = child.DesiredSize.Width + extra;
            child.Arrange(new Rect(at, 0, width, finalSize.Height));
            at += width;
        }
        return finalSize;
    }
}
