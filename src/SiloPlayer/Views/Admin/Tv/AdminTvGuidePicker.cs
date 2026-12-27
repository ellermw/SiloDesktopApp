using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The guide channels a live channel can be matched to (WebUI <c>GuidePicker.tsx</c>), in a flyout beside what was pressed: what the server suggests,
/// best first, each mapped in one press, and a search of the guides for one it did not suggest. It keeps its size from the first moment it is open.
/// <para>
/// Any page with a live channel can use it: keep one <see cref="AdminTvGuidePicker"/> and one <see cref="AdminTvGuideOffers"/>, and call
/// <see cref="Open(AdminTvGuideOffers, AdminTvGuideTarget, IReadOnlyList{AdminTvSourceChannelsGuide}, FrameworkElement, Action{AdminTvSourceChannel?}, Action{AdminTvListToast})"/>
/// with the channel's id, validator, name and match; it answers with the channel as it was written.
/// </para>
/// </summary>
internal sealed class AdminTvGuidePicker
{
    private const string AllGuides = "\0all";
    private const double Width = 448, Padding = 16;

    private readonly Flyout _flyout;
    private readonly StackPanel _content = new() { Spacing = 16 };
    private readonly TextBlock _title = Parts.Name(16);
    private readonly AdminTvSourceChannelInput _search;
    private readonly AdminTvSelect _guide;
    private readonly Grid _answer = new() { RowSpacing = 8 };
    private readonly TextBlock _heading = Kit.Text(Text.T("live.suggest.heading"), 12, muted: true, medium: true);
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly AdminTvGuideOfferList _offers;
    private readonly StackPanel _shared = new() { Spacing = 6 };
    private readonly TextBlock _said = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvGuidePickerState"));
    private readonly TextBlock _partial = Kit.Text(Text.T("live.suggest.partial"), 12, muted: true);
    private readonly TextBlock _problem = Parts.Problem("TvGuidePickerProblem"), _error = Parts.Problem("TvGuidePickerError");
    private readonly Button _more, _off, _auto;
    private AdminTvGuidePickerModel? _model;
    private IReadOnlyList<AdminTvGuideSuggestion>? _sharedShown;
    private Action? _closed;
    private bool _queued;

    /// <summary>The flyout's content, for fixtures.</summary>
    internal FrameworkElement Content => _content;
    internal bool IsOpen => _model != null;

    internal AdminTvGuidePicker()
    {
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level3);
        _title.FontWeight = FontWeights.SemiBold;
        _title.LineHeight = 24;
        Kit.Named(_title, "TvGuidePickerTitle");

        _search = new(Text.T("live.mapping.search"), "TvGuidePickerSearch", AdminTvSourceChannelFilter.MaxSearchLength, text => _model?.SetTyped(text), Text.T("live.mapping.search"));
        _guide = new("TvGuidePickerGuide", Text.T("live.mapping.source"), 144);
        _guide.Chosen += value => _model?.SearchIn(value == AllGuides ? null : value);
        var search = Parts.Search(_search);

        // --- One list at a time: what a search finds takes the place of what is suggested.
        AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level4);
        _offers = new(6, () => new AdminTvGuideOfferView(offer => _ = _model?.PickAsync(offer)), (view, offer, _) => { if (_model is { } model) ((AdminTvGuideOfferView)view).Show(offer, model); });
        _offers.Replaced += () => _scroll.ChangeView(null, 0, null, disableAnimation: true);
        _more = Kit.Action(Text.T("live.mapping.more"), "TvGuidePickerMore", style: "GhostButtonStyle");
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.Click += (_, _) => _ = _model?.Search.MoreAsync();
        // The bar of the list has its room beside the rows.
        _scroll.Content = new StackPanel { Spacing = 8, Padding = new(0, 0, 12, 0), Children = { _said, _offers.Root, _problem, _more, _shared, _partial } };
        _scroll.Margin = new(0, 0, -12, 0);
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) _answer.RowDefinitions.Add(new() { Height = height });
        _answer.Children.Add(_heading);
        Grid.SetRow(_scroll, 1);
        _answer.Children.Add(_scroll);
        Grid.SetRow(_error, 2);
        _answer.Children.Add(_error);

        _off = Way("live.mapping.off", "live.mapping.offHelp", "TvGuidePickerOff", "circle-off", model => model.PickNoneAsync());
        _auto = Way("live.mapping.auto", "live.mapping.autoHelp", "TvGuidePickerAuto", "rotate-ccw", model => model.PickAutoAsync());
        var ways = new LogsWrapPanel { Spacing = 8, Children = { _off, _auto } };
        var foot = new Border
        {
            BorderThickness = new(0, 1, 0, 0), BorderBrush = Ui.Solid(Ui.Foreground, .10), Padding = new(0, 12, 0, 0),
            Child = new StackPanel { Spacing = 8, Children = { ways, Kit.Text(Text.T("live.mapping.timing"), 12, muted: true) } },
        };
        foreach (var part in new FrameworkElement[]
            { _title, new AdminTvSourceChannelsFlow { Grows = search, Basis = 160, Children = { search, _guide.Box } }, _answer, foot }) _content.Children.Add(part);

        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Ui.Brush("SurfaceRaisedBrush")));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(Kit.Radius2Xl)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(Padding)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, Width));
        style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 1000d));
        _flyout = new() { Content = _content, FlyoutPresenterStyle = style, AreOpenCloseAnimationsEnabled = false, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        _flyout.Closed += (_, _) => { if (!_flyout.IsOpen) End(); };

        Button Way(string label, string help, string id, string icon, Func<AdminTvGuidePickerModel, Task> press)
        {
            var button = Kit.Action(Text.T(label), id, style: "SecondaryButtonStyle");
            button.Padding = new(10, 0, 10, 0);
            button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Parts.Icon(icon, 16), new TextBlock { Text = Text.T(label), FontSize = 14, VerticalAlignment = VerticalAlignment.Center } } };
            Kit.SetTip(button, Text.T(help));
            AutomationProperties.SetHelpText(button, Text.T(help));
            button.Click += (_, _) => { if (_model is { } model) _ = press(model); };
            return button;
        }
    }

    /// <summary>Opens the picker for one channel beside <paramref name="at"/>.</summary>
    /// <param name="written">Hears the channel as it was written; null when it was changed meanwhile and has to be read again.</param>
    internal void Open(AdminTvGuideOffers offers, AdminTvGuideTarget target, IReadOnlyList<AdminTvSourceChannelsGuide> guides, FrameworkElement at,
        Action<AdminTvSourceChannel?> written, Action<AdminTvListToast> say)
    {
        var model = new AdminTvGuidePickerModel(offers, target, guides);
        model.Toast += say;
        model.Written += channel =>
        {
            // A pick that lands after its picker was closed and opened again leaves the newer opening open.
            if (channel != null && ReferenceEquals(_model, model)) Close();
            written(channel);
        };
        model.Open();
        Open(model, at, model.Dispose);
    }

    /// <summary>Shows one opening of the picker that somebody else holds.</summary>
    /// <param name="closed">Called once the flyout is gone, however it was closed.</param>
    internal void Open(AdminTvGuidePickerModel model, FrameworkElement at, Action closed)
    {
        End();
        _model = model;
        _closed = closed;
        model.Changed += QueueDraw;
        _search.Show(model.Typed);
        var window = at.XamlRoot?.Size ?? new(Width, 900);
        _content.Width = Math.Min(Width, window.Width - 32) - 2 * Padding - 2;
        // The list has its room from the start, whatever is found: the flyout never changes its size. In a low window what is under it stays in view.
        _answer.Height = Math.Clamp(window.Height - 272, 152, 312);
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
        Draw();
        _flyout.ShowAt(at);
    }

    /// <summary>Goes on with the opening its holder still has, or closes when that is gone.</summary>
    internal void Follow(AdminTvGuidePickerModel? model)
    {
        if (_model != null && !ReferenceEquals(_model, model)) Close();
    }

    internal void Close()
    {
        End();
        _flyout.Hide();
    }

    private void End()
    {
        if (_model is not { } model) return;
        model.Changed -= QueueDraw;
        _model = null;
        var closed = _closed;
        _closed = null;
        closed?.Invoke();
    }

    private void QueueDraw()
    {
        if (_queued) return;
        _queued = _content.DispatcherQueue.TryEnqueue(() =>
        {
            _queued = false;
            try { Draw(); }
            // A dispatcher callback must not throw into WinUI's message loop.
            catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv guide picker draw"); }
        });
    }

    private void Draw()
    {
        if (_model is not { } model) return;
        Kit.SetText(_title, model.Title);
        Kit.SetTip(_title, model.Title);
        Parts.Show(_guide.Box, model.HasSeveralGuides);
        if (model.HasSeveralGuides)
            _guide.Set([(AllGuides, Text.T("live.suggest.allGuides")), .. model.Guides.Select(guide => (guide.Id, guide.Name))], model.SearchedGuide ?? AllGuides);

        var searching = model.IsSearching;
        var failed = searching ? model.Search.Failed : model.Suggested.Failed;
        var offers = failed ? [] : model.Offers;
        Parts.Show(_heading, !searching);
        _offers.Set(offers);
        // What was found before stays until the next answer is in, and cannot be mistaken for it.
        _offers.Root.Opacity = model.IsWaiting ? .6 : 1;
        Parts.Say(_said, failed || offers.Count > 0 ? null
            : Text.T(model.IsWaiting ? "common.loading" : searching ? "live.mapping.noneFound" : "live.suggest.none"));
        Parts.Say(_problem, failed ? Text.T(searching ? "live.mapping.searchFailed" : "live.suggest.loadFailed")
            : searching && model.Search.Partial && !model.IsWaiting ? Text.T("live.mapping.searchFailed") : null);
        Parts.Show(_more, searching && model.Search.HasMore);
        _more.IsEnabled = !model.IsWaiting && !model.Search.IsReadingMore;
        var shared = searching || failed ? [] : model.Suggested.Shared;
        if (!ReferenceEquals(_sharedShown, shared))
        {
            _sharedShown = shared;
            _shared.Children.Clear();
            foreach (var one in shared) _shared.Children.Add(Shared(one));
        }
        Parts.Show(_shared, shared.Count > 0);
        Parts.Show(_partial, !searching && !failed && !model.IsWaiting && model.Suggested.Partial);
        Parts.Say(_error, model.Error);

        Parts.Show(_off, model.OffersOff);
        Parts.Show(_auto, model.OffersAuto);
        _off.IsEnabled = _auto.IsEnabled = model.CanWrite;
    }

    /// <summary>A guide channel whose id unrelated channels use too: shown, and not to be picked.</summary>
    private static Border Shared(AdminTvGuideSuggestion suggestion)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var mark = Kit.Icon("circle-alert", 16, Ui.Brush("WarningLabelBrush"));
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new(0, 2, 0, 0);
        row.Children.Add(mark);
        var name = Parts.Name(medium: true);
        name.Text = suggestion.Label;
        var key = Parts.Key();
        key.Text = suggestion.ChannelKey;
        key.HorizontalAlignment = HorizontalAlignment.Left;
        var why = Kit.Text(Text.T("live.suggest.sharedGuideId"), 12);
        why.Margin = new(0, 4, 0, 0);
        var texts = new StackPanel { Children = { name, key, why } };
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        return new Border { Child = row, Padding = new(12, 10, 12, 10), CornerRadius = new(Kit.RadiusXl), Background = Ui.Solid(Ui.Warning, .10) };
    }
}

/// <summary>One guide channel of the picker: its name, its key and its guide, with why it is offered. A press maps the channel to it.</summary>
internal sealed class AdminTvGuideOfferView : ContentControl
{
    private readonly TextBlock _name = Parts.Name(medium: true);
    private readonly TextBlock _key = Parts.Key();
    private readonly TextBlock _guide = Parts.Name(12, muted: true);
    private readonly TextBlock _why = Kit.Text("", 12, wrap: false, medium: true);
    private readonly Border _badge;
    private readonly Button _button;
    private AdminTvGuideOffer? _offer;

    internal AdminTvGuideOfferView(Action<AdminTvGuideOffer> pick)
    {
        IsTabStop = false;
        HorizontalAlignment = HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var facts = new AdminTvSourceChannelFacts { Children = { _key, _guide } };
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _name, facts } };
        _badge = new Border { Child = _why, Padding = new(8, 2, 8, 2), CornerRadius = new(Kit.RadiusMd), VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(texts);
        Grid.SetColumn(_badge, 1);
        row.Children.Add(_badge);
        _button = Parts.Offer(row);
        _button.Click += (_, _) => { if (_offer is { } offer) pick(offer); };
        Content = _button;
    }

    internal void Show(AdminTvGuideOffer offer, AdminTvGuidePickerModel model)
    {
        _offer = offer;
        Kit.SetText(_name, offer.Label);
        Kit.SetTip(_name, offer.Label);
        Kit.SetText(_key, offer.Key);
        var guide = model.HasSeveralGuides ? model.GuideName(offer.GuideSourceId) : "";
        Kit.SetText(_guide, guide);
        Parts.Show(_guide, guide.Length > 0);
        var badge = model.BadgeOf(offer);
        Parts.Show(_badge, badge != null);
        if (badge is { } mark)
        {
            Kit.SetText(_why, mark.Text);
            var current = model.IsCurrent(offer);
            _why.Foreground = Ui.Brush(current ? "AccentForegroundBrush" : mark.Good ? "SuccessLabelBrush" : "SecondaryForegroundBrush");
            _badge.Background = current ? Ui.Brush("AccentBrush") : mark.Good ? Ui.Tint("SuccessBrush", .15, Ui.Surface) : Ui.Solid(Ui.Foreground, .08);
        }
        _button.IsEnabled = model.CanWrite && !model.IsWaiting;
        AutomationProperties.SetAutomationId(_button, "TvGuideOffer_" + offer.GuideSourceId + "_" + offer.Key);
        AutomationProperties.SetName(_button, string.Join(", ", new[] { offer.Label, offer.Key, guide, badge?.Text }.Where(part => !string.IsNullOrEmpty(part))));
    }
}

/// <summary>Two short texts on one line: each has the width it needs, and when that is not there both give some.</summary>
internal sealed class AdminTvSourceChannelFacts : Panel
{
    private const double Gap = 8;
    private readonly List<double> _widths = [];

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        _widths.Clear();
        double used = 0, height = 0;
        foreach (var child in Children)
        {
            child.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            _widths.Add(child.DesiredSize.Width);
            used += child.DesiredSize.Width;
        }
        var gaps = Gap * Math.Max(0, _widths.Count(width => width > 0) - 1);
        var room = Math.Max(0, available.Width - gaps);
        var share = used > room + LayoutTolerance.Fit ? room / used : 1;
        for (var at = 0; at < Children.Count; at++)
        {
            if (share < 1)
            {
                _widths[at] *= share;
                Children[at].Measure(new(_widths[at], double.PositiveInfinity));
            }
            height = Math.Max(height, Children[at].DesiredSize.Height);
        }
        return new(Math.Min(available.Width, used * share + gaps), height);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        var x = 0d;
        for (var at = 0; at < Children.Count; at++)
        {
            Children[at].Arrange(new(x, 0, _widths[at], final.Height));
            if (_widths[at] > 0) x += _widths[at] + Gap;
        }
        return final;
    }
}
