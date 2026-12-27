using System.Diagnostics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.ViewModels;
using Windows.System;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The Full Guide (WebUI <c>pages/tv/FullGuideView.tsx</c>): every channel's schedule on a time grid that fills the window, with
/// the selected program's details in a panel beside it. Where there is no room for the panel, a bar under the grid names the
/// selection and opens its details in a sheet.
/// </summary>
internal sealed class GuideView : Grid, ILiveView
{
    private const double PanelWidth = 348;

    private readonly LiveContext _context;
    private readonly LiveViewModel _page;
    private readonly FullGuideViewModel _model;
    private readonly Action<string> _openTitle;
    private readonly GuideGridView _grid;

    private readonly LiveFilterRow _toolbar = new();
    private readonly Button _earlier, _later, _jumpMenu;
    private readonly LiveBrowserView.Chip _nowChip, _colorBy, _compact, _panelSwitch;
    private readonly LiveBrowserView.Chip[] _jumps;
    private readonly TextBlock _jumpText = LiveUi.Text(13, FontWeights.SemiBold, "SecondaryForegroundBrush").Tabular();
    private readonly TextBlock _day = LiveUi.Text(14, brush: "SecondaryForegroundBrush");

    private readonly Grid _space = LiveUi.Columns(0, LiveUi.Star, LiveUi.Auto);
    private readonly TextBlock _checking = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20);
    private readonly StackPanel _matches = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly ScrollViewer _matchRow;
    private readonly LiveMessage _message = new();
    private readonly LiveMessage _notice = new(compact: true) { Visibility = Visibility.Collapsed };
    private readonly Border _aside;
    private readonly ProgramPanelView _panel;
    private readonly LiveSkeleton _panelPlace = new();
    // Not told by its parent: WinUI gives none to what is not in the window yet.
    private bool _panelWaits = true;
    private readonly Border _bar;
    private readonly Grid _barContent = LiveUi.Columns(12, LiveUi.Auto, LiveUi.Star, LiveUi.Auto, LiveUi.Auto);
    private readonly ChannelTile _barTile = new(36, 8, 12) { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _barName = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryTextBrush", 16).Foreign(), _barTimes = LiveUi.Text(12, brush: "SecondaryTextBrush", lineHeight: 16).Tabular();
    private readonly TextBlock _barTitle = LiveUi.Text(14, FontWeights.SemiBold, lineHeight: 17.5, lines: 2).Foreign();
    private readonly Button _barWatch, _barDetails;
    private readonly Canvas _barPlay = LiveIcon.Create("play", 16, LiveUi.Resource("AccentForegroundBrush"), filled: true), _barClock = LiveIcon.Create("clock", 16, LiveUi.Resource("AccentForegroundBrush"));
    private readonly TextBlock _barWatchText = LiveUi.Text(14, FontWeights.Medium, "AccentForegroundBrush"), _barDetailsText = LiveUi.Text(14, FontWeights.Medium, "SecondaryForegroundBrush");

    private IReadOnlyList<GuideMatch>? _matched;
    private int _matchedVersion = -1;
    private ProgramSheet? _sheet;
    private Control? _opener;
    private double _width = 1200;
    private bool _roomy = true, _wide = true, _short;
    private bool _drawingNow, _drawAgain, _active;
    private uint _palette;
    // A held arrow key passes more programs than can be read: the details beside the grid follow it a few times a second.
    private static readonly TimeSpan PanelPace = TimeSpan.FromMilliseconds(160);
    private readonly DispatcherTimer _panelSoon = new() { Interval = PanelPace };
    private LiveProgramPanel? _panelShown;
    private long _panelDrawn;

    internal GuideView(LiveContext context, LiveViewModel page, TvReadCoordinator reads, Action<Action> post, Action<string> openTitle)
    {
        _context = context;
        _page = page;
        _openTitle = openTitle;
        _model = new(reads, post);
        _grid = new(_model, context, openTitle);
        _palette = GuidePaint.Rgb("SurfaceBrush");

        // ---- the times to go to, and how the guide is drawn
        _earlier = Arrow("chevron-left", () => _model.Shift(-1));
        _later = Arrow("chevron-right", () => _model.Shift(1));
        _nowChip = JumpChip(() => _model.JumpTo(null));
        _jumps = [.. Enumerable.Range(0, 3).Select(at => JumpChip(() => { if (at < _model.Jumps.Count) _model.JumpTo(_model.Jumps[at]); }))];
        _jumpMenu = LiveUi.Pill("SecondaryButtonStyle", 32, new(10, 0, 10, 0), LiveUi.IconLabel(LiveIcon.Create("clock", 16, LiveUi.Resource("SecondaryForegroundBrush")), _jumpText));
        _jumpMenu.Click += (_, _) => OpenJumps();
        _day.VerticalAlignment = VerticalAlignment.Center;
        _day.Margin = new(4, 0, 0, 0);
        LiveMessage.LiveSetting(_day);
        var times = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var part in new UIElement[] { _earlier, _nowChip.Button, _jumpMenu, _jumps[0].Button, _jumps[1].Button, _jumps[2].Button, _later, _day }) times.Children.Add(part);
        _colorBy = new("palette", "GhostButtonStyle", 32, OpenColors, "PrimaryTextBrush", textSize: 14);
        _compact = new("rows-4", "GhostButtonStyle", 32, () => _page.SetCompactRows(!_page.Choices.CompactRows), "PrimaryTextBrush", textSize: 14);
        _panelSwitch = new("panel-right", "GhostButtonStyle", 32, () => { if (_page.Choices.DetailsPanel) CloseDetails(focusWasInside: false); else OpenDetails(); }, "PrimaryTextBrush", textSize: 14);
        _toolbar.Children.Add(times);
        _toolbar.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _colorBy.Button, _compact.Button, _panelSwitch.Button } });

        // ---- the grid, what a search says over it, and the bar under it
        _checking.Margin = new(0, 0, 0, 8);
        LiveMessage.LiveSetting(_checking);
        _matchRow = new ScrollViewer
        {
            Content = _matches, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false, Margin = new(0, 0, 0, 8),
        };
        _message.VerticalAlignment = VerticalAlignment.Top;
        _message.Show(false);

        _barWatch = LiveUi.Pill("AccentButtonStyle", 32, new(14, 0, 14, 0), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _barPlay, _barClock, _barWatchText } });
        _barWatch.Click += (_, _) => { if (_model.Details.Panel is { } panel) _context.Watch(panel.Channel); };
        _barDetails = LiveUi.Pill("SecondaryButtonStyle", 32, new(14, 0, 14, 0), LiveUi.IconLabel(LiveIcon.Create("info", 16, LiveUi.Resource("SecondaryForegroundBrush")), _barDetailsText));
        _barDetails.Click += (_, _) => OpenDetails();
        _barWatch.VerticalAlignment = _barDetails.VerticalAlignment = VerticalAlignment.Center;
        // The channel keeps its place; the times give way first.
        var where = LiveUi.Columns(0, LiveUi.Auto, LiveUi.Star);
        where.Children.Add(_barName);
        where.Children.Add(_barTimes.At(column: 1));
        _barContent.Children.Add(_barTile);
        _barContent.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { where, _barTitle } }.At(column: 1));
        _barContent.Children.Add(_barWatch.At(column: 2));
        _barContent.Children.Add(_barDetails.At(column: 3));
        _bar = Card(new(16), _barContent);
        _bar.Padding = new(10);
        _bar.Margin = new(0, 12, 0, 0);

        var left = new Grid();
        foreach (var height in new[] { LiveUi.Auto, LiveUi.Auto, LiveUi.Star, LiveUi.Auto }) left.RowDefinitions.Add(new() { Height = height });
        left.Children.Add(_checking);
        left.Children.Add(_matchRow.At(1));
        left.Children.Add(_grid.At(2));
        left.Children.Add(_message.At(2));
        left.Children.Add(_bar.At(3));

        // ---- the details beside it
        _panel = new(context, openTitle, ProgramPanelLayout.Beside);
        var close = new Button
        {
            Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 36, Height = 36, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(18), Background = LiveUi.OverPicture,
            BorderBrush = LiveUi.Solid(0xFFFFFF, 77), BorderThickness = new(1), Content = LiveIcon.Create("x", 16, LiveUi.White),
        };
        close.Click += (_, _) => CloseDetails(focusWasInside: true);
        close.Loaded += (_, _) => close.Named(LiveStrings.Get("web.tv.guide.closeDetails", "Close details"), tip: true);
        _panel.SetCorner(close);
        var picture = LiveSkeleton.Block(195, 0);
        _panelPlace.Children.Add(new StackPanel { Children = { picture, Bar(28, 200, 20), Bar(24, 260, 16), Bar(36, 120, 16), Bar(14, 300, 18), Bar(14, 280, 8), Bar(14, 220, 8) } });
        _aside = Card(new(16), new Grid
        {
            Children =
            {
                new ScrollViewer { Content = _panel, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                _panelPlace,
            },
        });
        (_aside.Width, _aside.Margin) = (PanelWidth, new(12, 0, 0, 0));
        _space.Children.Add(left);
        _space.Children.Add(_aside.At(column: 1));

        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        RowDefinitions.Add(new() { Height = LiveUi.Star });
        RowSpacing = 12;
        Children.Add(_toolbar);
        Children.Add(_space.At(1));

        _grid.Clicked += () => { if (_roomy && !_page.Choices.DetailsPanel) OpenDetails(); };
        _grid.DetailsAsked += OpenDetails;
        _model.TargetLeft += _page.LeaveTarget;
        _model.Changed += Draw;
        _panelSoon.Tick += (_, _) => DrawBeside();
        KeyDown += (_, args) =>
        {
            if (args.Handled || args.Key != VirtualKey.Escape || !_roomy || !_page.Choices.DetailsPanel || _aside.Visibility != Visibility.Visible) return;
            args.Handled = true;
            CloseDetails(HasFocusInside(_aside));
        };

        static Border Card(CornerRadius corners, UIElement child) => new()
        {
            Background = LiveUi.Resource("CardBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = corners, Child = child,
        };
        static Border Bar(double height, double width, double top)
        {
            var bar = LiveSkeleton.Block(height, 6);
            (bar.Width, bar.HorizontalAlignment, bar.Margin) = (width, HorizontalAlignment.Left, new(20, top, 20, 0));
            return bar;
        }
    }

    private static Button Arrow(string icon, Action press)
    {
        var button = new Button
        {
            Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(16), Content = LiveIcon.Create(icon),
        };
        button.Click += (_, _) => press();
        return button;
    }

    private static LiveBrowserView.Chip JumpChip(Action press)
    {
        var chip = new LiveBrowserView.Chip(null, "SecondaryButtonStyle", 32, press, idleGround: LiveUi.Resource("SurfaceBrush"));
        chip.Button.Padding = new(14, 0, 14, 0);
        chip.Label.Tabular();
        return chip;
    }

    FrameworkElement ILiveView.Element => this;
    FrameworkElement ILiveView.Notice => _notice;
    bool ILiveView.FillsPage => true;
    /// <summary>The controls, and enough of the grid for the ruler and two rows.</summary>
    double ILiveView.LeastHeight => _toolbar.ActualHeight + RowSpacing + (_model.IsSearching ? 252 : _short ? 184 : 240);

    /// <summary>The guide was opened long ago: its lanes should start at another time.</summary>
    internal bool IsOutdated => _model.IsOutdated;
    internal GuideGridView Guide => _grid;
    internal FullGuideViewModel Model => _model;

    void ILiveView.Fit(double width, double viewport, double tall)
    {
        var roomy = viewport >= 1200 && tall >= 501;
        // The panel goes as the window narrows. Focus that was inside it moves to the button that stands in for it.
        var moveFocus = _roomy && !roomy && HasFocusInside(_aside);
        var changed = _roomy != roomy;
        (_width, _wide, _short) = (width, viewport >= 640, tall < 501 && viewport >= 568);
        _roomy = roomy;
        RowSpacing = _short ? 4 : 12;
        _bar.Margin = new(0, _short ? 4 : 12, 0, 0);
        // The sheet is the narrow layout's: once there is room for the panel it is closed for good.
        if (changed && roomy) _sheet?.Close();
        _grid.SetForm(_wide, _page.Choices.CompactRows, _short);
        Draw();
        if (moveFocus) LiveUi.FocusSoon(() => _barDetails);
    }

    void ILiveView.Show(LiveViewModel page)
    {
        _grid.SetPaint(page.Choices.ColorBy, page.Browse.Kind);
        _grid.SetForm(_wide, page.Choices.CompactRows, _short);
        var browse = page.Browse;
        _model.Show(new FullGuideRequest
        {
            List = new() { CollectionId = browse.CollectionId, FavoritesOnly = browse.Favorites, Group = browse.Group },
            Search = browse.Search, Kind = browse.Kind, ChannelId = page.FollowedChannelId, Ready = page.IsDocked || page.Settings != null,
            TargetChannelId = browse.TargetChannelId, TargetAt = browse.TargetAt, Zone = _context.Time.Zone,
        });
    }

    void ILiveView.Activate()
    {
        if (_active) return;
        _active = true;
        LiveChannelFindings.Changed += OnFinding;
        // The theme may be another one by now: mixed colors are made of it.
        if (GuidePaint.Rgb("SurfaceBrush") is var palette && palette != _palette)
        {
            _palette = palette;
            _grid.Redraw();
        }
        _model.Activate();
    }

    void ILiveView.Deactivate()
    {
        _active = false;
        LiveChannelFindings.Changed -= OnFinding;
        _sheet?.Close();
        _grid.CloseCard();
        _panelSoon.Stop();
        _model.Deactivate();
    }

    void ILiveView.Tick()
    {
        _model.Tick();
        _grid.Tick();
        _panel.Tick();
        _sheet?.View.Tick();
    }

    void ILiveView.Redraw()
    {
        _grid.Redraw();
        Draw();
    }

    bool ILiveView.Page(int direction)
    {
        // Inside the grid the same keys move the row the keyboard is on.
        if (_grid.Visibility != Visibility.Visible || HasFocusInside(_grid)) return false;
        _grid.Page(direction);
        return true;
    }

    // The guide's details open by its own selection.
    void ILiveView.OpenDetails(TvOnNowItem item) { }

    // What this session learned by trying a channel overrides the server's word.
    private void OnFinding(string channelId) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_active) return;
        _context.Version++;
        ((ILiveView)this).Redraw();
    });

    // ---- drawing -------------------------------------------------------------------------------------------------

    private void Draw()
    {
        // What is drawn can say something new: where the grid is, or that the details are shown.
        if (_drawingNow)
        {
            _drawAgain = true;
            return;
        }
        _drawingNow = true;
        try
        {
            for (var turn = 0; turn < 4; turn++)
            {
                _drawAgain = false;
                DrawOnce();
                if (!_drawAgain) break;
            }
        }
        finally { _drawingNow = false; }
    }

    private void DrawOnce()
    {
        var state = _model.State;
        var shown = state.Sheet is { Total: > 0 };
        // Turned off under an open guide: the page says so as soon as the server has been asked.
        var waiting = !shown && state.Error == null && (state.Sheet == null || state.SearchPartial || state.Disabled);
        if (!shown) _grid.CloseCard();
        _grid.Show(shown || waiting);
        _message.Show(!shown && !waiting);
        if (!shown && !waiting) DrawMessage(state.Error);
        if (shown || waiting) _grid.Draw();

        _checking.Show(_model.IsSearching && state.SearchPartial && state.Error == null);
        _checking.Set(LiveStrings.Get("web.tv.search.checkingPrograms", "Checking program titles\u2026"));
        DrawToolbar(shown);
        DrawMatches();
        DrawDetails(waiting);
    }

    private void DrawMessage(Exception? error)
    {
        if (error == null) OnNowView.ShowEmpty(_message, _page);
        else if (_model.IsSearching && Core.Api.TvProblems.IsSearchRefused(error)) OnNowView.ShowRefused(_message, _page);
        else _message.Show(null, LiveStrings.Failure(error, LiveStrings.Get("web.tv.guide.loadFailed", "The guide couldn\u2019t be loaded.")), null, LiveStrings.Get("common.tryAgain", "Try again"), _model.Retry);
    }

    private void DrawToolbar(bool shown)
    {
        var few = !_wide || _short;
        _earlier.Named(LiveStrings.Get("web.tv.guide.earlier", "Earlier"), tip: true);
        _later.Named(LiveStrings.Get("web.tv.guide.later", "Later"), tip: true);
        if (_earlier.IsEnabled == _model.AtEarliest) _earlier.IsEnabled = !_model.AtEarliest;
        if (_later.IsEnabled == _model.AtLatest) _later.IsEnabled = !_model.AtLatest;
        _nowChip.Say(LiveStrings.Get("web.tv.guide.now", "Now"), true);
        _nowChip.Set(_model.Mode == GuideMode.Now);
        var jumps = _model.Jumps;
        string? menu = null;
        for (var at = 0; at < _jumps.Length; at++)
        {
            // In a small window only Tomorrow has a chip of its own; the hours are in the menu.
            var there = at < jumps.Count && (!few || jumps[at].IsTomorrow);
            _jumps[at].Button.Show(there);
            var active = at < jumps.Count && _model.JumpedTo == jumps[at].AtMs;
            if (there)
            {
                _jumps[at].Say(JumpText(jumps[at]), true);
                _jumps[at].Set(active);
            }
        }
        if (few && _model.JumpedTo is { } to && !jumps.Any(jump => jump.IsTomorrow && jump.AtMs == to)) menu = _context.Time.Time(DateTimeOffset.FromUnixTimeMilliseconds(to));
        _jumpMenu.Show(few);
        _jumpText.Set(menu ?? "");
        _jumpText.Show(menu != null);
        _jumpMenu.Named(LiveStrings.Get("web.tv.guide.jumpLabel", "Jump to a time"), tip: true);
        // The day keeps its place from the first moment: what follows it on the line does not move.
        _day.Set(shown || _model.State.Sheet == null ? _context.Time.Day(_model.Day, brief: few) : "");

        var labelled = _width >= 928;
        _colorBy.Say(LiveStrings.Get("web.tv.guide.colorBy.label", "Color by"), labelled);
        _compact.Say(LiveStrings.Get("web.tv.guide.compactRows", "Compact rows"), labelled);
        _compact.Set(_page.Choices.CompactRows);
        _panelSwitch.Say(LiveStrings.Get("web.tv.guide.detailsPanel", "Details panel"), true);
        _panelSwitch.Set(_page.Choices.DetailsPanel);
        _panelSwitch.Button.Show(_roomy);
    }

    private string JumpText(GuideJump jump) => jump.IsTomorrow ? LiveStrings.Get("web.tv.guide.tomorrow", "Tomorrow") : _context.Time.Time(DateTimeOffset.FromUnixTimeMilliseconds(jump.AtMs));

    private void OpenJumps()
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var jump in _model.Jumps)
        {
            var item = new MenuFlyoutItem { Text = JumpText(jump) };
            item.Click += (_, _) => _model.JumpTo(jump);
            menu.Items.Add(item);
        }
        menu.ShowAt(_jumpMenu);
    }

    /// <summary>What the cells are tinted by. Tinted by type, the menu names each kind beside its color: the colors never say it alone.</summary>
    private void OpenColors()
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var (by, text) in new[]
        {
            (GuideColorBy.Type, LiveStrings.Get("web.tv.guide.colorBy.type", "Type")), (GuideColorBy.Channel, LiveStrings.Get("web.tv.guide.colorBy.channel", "Channel")),
            (GuideColorBy.None, LiveStrings.Get("web.tv.guide.colorBy.none", "None")),
        })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "live-guide-color", IsChecked = _page.Choices.ColorBy == by, MinWidth = 192 };
            item.Click += (_, _) => _page.SetColorBy(by);
            menu.Items.Add(item);
        }
        if (_page.Choices.ColorBy == GuideColorBy.Type)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var legend = LiveStrings.Get("web.tv.guide.colorBy.legend", "What the colors mean");
            foreach (var kind in LiveProgramText.Kinds)
            {
                var item = new MenuFlyoutItem { Text = LiveStrings.Kind(kind), Icon = LiveBrowserView.Swatch(ChannelColors.OfKind(kind)!.Value.Accent), IsHitTestVisible = false, IsTabStop = false };
                AutomationProperties.SetHelpText(item, legend);
                menu.Items.Add(item);
            }
        }
        menu.ShowAt(_colorBy.Button);
    }

    /// <summary>What a search found further on, or inside a run of short programs: each says where and when, and goes there.</summary>
    private void DrawMatches()
    {
        var matches = _model.Matches;
        _matchRow.Show(matches.Count > 0);
        if (ReferenceEquals(_matched, matches) && _matchedVersion == _context.Version) return;
        (_matched, _matchedVersion) = (matches, _context.Version);
        _matches.Children.Clear();
        AutomationProperties.SetName(_matchRow, LiveStrings.Get("web.tv.search.clipsLabel", "Playing now or coming up"));
        foreach (var match in matches.Take(GuideMatch.Shown))
        {
            var tile = new ChannelTile(24, 12, 9);
            tile.Show(match.Channel);
            var title = LiveUi.Text(12, FontWeights.SemiBold).Foreign();
            (title.Text, title.MaxWidth) = (match.Title, 320);
            var channel = LiveUi.Text(12, brush: "SecondaryTextBrush").Foreign();
            (channel.Text, channel.MaxWidth) = (LiveProgramText.ChannelName(match.Channel), 160);
            var time = LiveUi.Text(12, brush: "SecondaryTextBrush").Tabular();
            time.Text = _context.Time.Upcoming(match.StartAt, _model.Now);
            foreach (var text in new FrameworkElement[] { tile, title, channel, time }) text.VerticalAlignment = VerticalAlignment.Center;
            var button = LiveUi.Pill("SecondaryButtonStyle", 32, new(6, 0, 12, 0), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { tile, title, channel, time } });
            button.Background = LiveUi.Resource("SurfaceBrush");
            button.Named(match.Title + ", " + channel.Text + ", " + time.Text);
            button.Click += (_, _) => _model.Show(match);
            _matches.Children.Add(button);
        }
        if (App.Services.GetService(typeof(Services.AccessibilityService)) is Services.AccessibilityService { ChangesText: true } readability) readability.ApplySavedToNew(_matches);
    }

    // ---- the details ---------------------------------------------------------------------------------------------

    private void DrawDetails(bool waiting)
    {
        var details = _model.Details;
        var beside = _roomy && _page.Choices.DetailsPanel;
        var panel = details.Panel;
        // Their room is held from the start, so the grid keeps its size as they come.
        _aside.Show(beside && (panel != null || waiting));
        _bar.Show(!_roomy && (panel != null || waiting));
        details.IsShown = panel != null && (beside || _sheet != null);
        if (panel == null) _panelShown = null;
        _panel.Show(panel != null);
        // Taken out rather than hidden: a pulse that nobody sees stops.
        if (_panelWaits != (panel == null))
        {
            _panelWaits = panel == null;
            if (_panelWaits) ((Grid)_aside.Child).Children.Add(_panelPlace);
            else ((Grid)_aside.Child).Children.Remove(_panelPlace);
        }
        DrawBeside();
        if (!_roomy) DrawBar(panel);
        if (_sheet == null) return;
        if (panel == null) _sheet.Close();
        else _sheet.View.Show(panel, details.About, details.Own);
    }

    private void DrawBeside()
    {
        _panelSoon.Stop();
        var details = _model.Details;
        if (!_roomy || !_page.Choices.DetailsPanel || details.Panel is not { } panel) return;
        if (!ReferenceEquals(panel, _panelShown))
        {
            if (_panelShown != null && Stopwatch.GetElapsedTime(_panelDrawn) < PanelPace)
            {
                _panelSoon.Start();
                return;
            }
            (_panelShown, _panelDrawn) = (panel, Stopwatch.GetTimestamp());
        }
        _panel.Show(panel, details.About, details.Own);
    }

    private void DrawBar(LiveProgramPanel? panel)
    {
        // One height whatever it names: the grid over it does not change its size with the selection.
        _bar.Height = 22 + (_short ? 34 : 54) * _context.TextScale;
        var lines = _short ? 1 : 2;
        if (_barTitle.MaxLines != lines) (_barTitle.MaxLines, _barTitle.TextWrapping) = (lines, lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap);
        _barContent.Opacity = panel == null ? 0 : 1;
        AutomationProperties.SetName(_bar, LiveStrings.Get("web.tv.guide.selected", "Selected program"));
        _barWatch.IsEnabled = _barDetails.IsEnabled = panel != null;
        if (panel == null) return;
        _barTile.Show(panel.Channel);
        var name = LiveProgramText.ChannelName(panel.Channel);
        _barName.Set(name);
        _barName.MaxWidth = Math.Max(80, (_width - 320) * .65);
        var (start, end) = _context.Time.Span(panel.StartAt, panel.EndAt);
        _barTimes.Set(panel.Scheduled && _wide ? LiveProgramText.Separator + LiveStrings.Get("web.tv.cell.timeRange", $"{start} \u2013 {end}", ("start", start), ("end", end)) : "");
        var heading = panel.Heading;
        _barTitle.Set(_wide || panel.Program == null ? heading : panel.Summary?.SeriesTitle ?? panel.Summary?.Title ?? panel.Program.Title);
        if (ToolTipService.GetToolTip(_barTitle) as string != heading) ToolTipService.SetToolTip(_barTitle, heading);
        _barPlay.Show(panel.Scheduled);
        _barClock.Show(!panel.Scheduled);
        _barWatchText.Set(panel.IsOnNow(_model.Now) ? LiveStrings.Get("web.tv.detail.watch", "Watch")
            : panel.Scheduled ? LiveStrings.Get("web.tv.detail.watchNow", "Watch what\u2019s on now") : LiveStrings.Get("web.tv.detail.watchChannel", "Watch channel"));
        _barWatch.Named(LiveProgramText.WatchLabel(name, false));
        _barDetailsText.Set(LiveStrings.Get("web.tv.onNow.details", "Details"));
        _barDetails.Named(LiveStrings.Get("web.tv.onNow.detailsOf", $"Details of {heading}", ("title", heading)));
        foreach (var (button, text) in new[] { (_barWatch, _barWatchText), (_barDetails, _barDetailsText) })
        {
            // At a phone's width the buttons are round, with their icon alone.
            text.Show(_wide);
            (button.Width, button.Height, button.CornerRadius, button.Padding) = _wide ? (double.NaN, 32, new CornerRadius(16), new Thickness(14, 0, 14, 0)) : (40, 40, new CornerRadius(20), new Thickness(0));
        }
    }

    private bool HasFocusInside(FrameworkElement element)
    {
        if (XamlRoot == null) return false;
        for (var node = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, element)) return true;
        return false;
    }

    private void OpenDetails()
    {
        if (XamlRoot == null) return;
        _opener = FocusManager.GetFocusedElement(XamlRoot) as Control;
        if (_roomy)
        {
            _page.SetDetailsPanel(true);
            return;
        }
        if (_sheet != null || _model.Details.Panel is not { } panel) return;
        // What opened the sheet can be gone when it closes: the bar goes when the window widens.
        _sheet = new ProgramSheet(XamlRoot, _context, id => { _sheet?.Close(); _openTitle(id); }, () => _grid);
        _sheet.Closed += () =>
        {
            _sheet = null;
            Draw();
        };
        _model.Details.IsShown = true;
        _sheet.View.Show(panel, _model.Details.About, _model.Details.Own);
        _sheet.Open();
    }

    /// <summary>Closes the panel. Focus that was inside it goes back to what opened it, or to the grid when that is gone.</summary>
    private void CloseDetails(bool focusWasInside)
    {
        _page.SetDetailsPanel(false);
        if (!focusWasInside) return;
        var opener = _opener;
        LiveUi.FocusSoon(() => opener is { IsLoaded: true, Visibility: Visibility.Visible } ? opener : _grid);
    }

    public void Dispose()
    {
        ((ILiveView)this).Deactivate();
        _model.Changed -= Draw;
        _model.Dispose();
    }
}
