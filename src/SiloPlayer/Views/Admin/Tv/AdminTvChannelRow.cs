using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.System;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What a row does when something in it is pressed.</summary>
internal interface IAdminTvRowHost
{
    AdminTvLogos? Logos { get; }
    bool CanOpen(string href);
    void Open(string href);
    void Choose(AdminTvListChannel channel, bool on, bool extend);
    void Move(AdminTvListChannel channel);
    void PlaceAfter(AdminTvListChannel channel);
    void ShowMenu(AdminTvListChannel channel, FrameworkElement at);
    void ShowRest(AdminTvListChannel channel, FrameworkElement at);
    void GripPressed(AdminTvChannelRow row, PointerRoutedEventArgs args);
    void GripMoved(PointerRoutedEventArgs args);
    void GripReleased(PointerRoutedEventArgs args);
    /// <summary>The pointer was taken from the row, or the keyboard went elsewhere: only what was dragged by it ends.</summary>
    void GripLost(AdminTvChannelRow row, bool byKeyboard);
    void GripKey(AdminTvChannelRow row, KeyRoutedEventArgs args);
}

/// <summary>Everything a row shows. A row that is given the same again changes nothing.</summary>
internal sealed record AdminTvRowState(AdminTvListChannel Channel)
{
    public AdminTvListSettings? Settings { get; init; }
    public IReadOnlyDictionary<string, string>? CollectionNames { get; init; }
    public (bool Known, AdminTvAiring? Airing) Now { get; init; }
    public bool Selected { get; init; }
    public bool Selectable { get; init; }
    /// <summary>An action of the list is running: no second one starts.</summary>
    public bool Busy { get; init; }
    /// <summary>The rows shown are the ones asked for.</summary>
    public bool Settled { get; init; }
    public bool Arranging { get; init; }
    /// <summary>A place is being picked for channels: this is one of them, or one they can go after.</summary>
    public bool Placing { get; init; }
    public bool Moving { get; init; }
    public bool CanPlace { get; init; }
    public bool Wide { get; init; }
    /// <summary>It is under the pointer now, or goes with the row that is.</summary>
    public bool Lifted { get; init; }
}

/// <summary>
/// One channel of the admin channel list (WebUI <c>ChannelRow</c>): a press anywhere on it ticks it, but at its end. While a place is picked for
/// channels, a press picks it. The row is reused for the channel at its place of the next page.
/// </summary>
internal sealed class AdminTvChannelRow : AdminTvTableRow
{
    internal const double WideTile = 56, NarrowTile = 48;
    private static readonly InputCursor Hand = InputSystemCursor.Create(InputSystemCursorShape.Hand);

    private readonly IAdminTvRowHost _host;
    private readonly CheckBox _check = new() { MinWidth = 0, Padding = new(0), IsThreeState = false, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _number = AdminTvChannelTable.NumberText();
    private readonly AdminTvGrip _grip = new();
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _name = AdminTvChannelsUi.Text("", 14, wrap: false, medium: true);
    private readonly TextBlock _callsign = AdminTvChannelsUi.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _ratingText = new();
    private readonly Border _rating;
    private readonly TextBlock _type = AdminTvChannelsUi.Text("", 12, muted: true);
    private readonly Border _mark = new() { Width = 8, Height = 8, BorderThickness = new(1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 4, 0, 0) };
    private readonly TextBlock _group = AdminTvChannelsUi.Text("", 12, muted: true, wrap: false);
    private readonly AdminTvChips _chips = new();
    private readonly TextBlock _noChips = AdminTvChannelsUi.Text(Text.None, 12, muted: true);
    private readonly TextBlock _title = AdminTvChannelsUi.Text("", 12, wrap: false);
    private readonly Grid _bar = new() { Height = 4, CornerRadius = new(2) };
    private readonly TextBlock _nothing = AdminTvChannelsUi.Text(Text.None, 12, muted: true);
    private readonly Grid _now = new();
    private readonly StackPanel _airing = new() { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _status = new() { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Button _more;
    private Button? _open, _place;
    private Border? _movingTag;
    private string? _typeKey, _chipsKey, _statusKey, _actionsKey;
    private bool _hovered;

    internal AdminTvRowState? State { get; private set; }
    internal AdminTvListChannel Channel => State!.Channel;
    internal AdminTvGrip Grip => _grip;

    internal AdminTvChannelRow(IAdminTvRowHost host)
    {
        _host = host;
        _tile = new(WideTile, 36, AdminTvChannelsUi.RadiusLg, 12, () => host.Logos);
        _rating = AdminTvChannelsUi.Badge(_ratingText);
        _more = AdminTvChannelsUi.IconAction("ellipsis", "", "");
        _more.Click += (_, _) => host.ShowMenu(Channel, _more);
        _check.Click += (_, _) => host.Choose(Channel, _check.IsChecked == true, IsShiftDown());

        Cells[SelectCell] = _check;
        var number = new StackPanel { Orientation = Orientation.Horizontal };
        _grip.Margin = new(-6, -6, 2, -6);
        number.Children.Add(_grip);
        number.Children.Add(_number);
        Cells[NumberCell] = number;

        var channel = new Grid { ColumnSpacing = 8 };
        channel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        channel.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        channel.Children.Add(_tile);
        var names = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true, VerticalAlignment = VerticalAlignment.Center };
        foreach (var part in new FrameworkElement[] { _name, _callsign, _rating }) names.Children.Add(part);
        Grid.SetColumn(names, 1);
        channel.Children.Add(names);
        Cells[ChannelCell] = channel;
        _name.TextReadingOrder = _group.TextReadingOrder = _title.TextReadingOrder = TextReadingOrder.DetectFromContent;

        var type = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        type.Children.Add(new Grid { Children = { _type, AdminTvChannelsUi.Decorative(_mark) } });
        type.Children.Add(_group);
        Cells[TypeCell] = type;
        AutomationProperties.SetName(_noChips, Text.T("channels.noCollections"));
        Cells[CollectionsCell] = new Grid { Children = { _chips, _noChips } };

        _bar.Background = Ui.Brush("MutedBrush");
        _bar.ColumnDefinitions.Add(new());
        _bar.ColumnDefinitions.Add(new());
        _bar.Children.Add(new Border { Background = AdminTvChannelsUi.Muted, CornerRadius = new(2) });
        _airing.Children.Add(_title);
        // At most 160 px, from the start of the cell.
        var bar = new Grid { Children = { AdminTvChannelsUi.Decorative(_bar) } };
        bar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = 160 });
        _airing.Children.Add(bar);
        _now.Children.Add(_airing);
        _now.Children.Add(_nothing);
        Cells[NowCell] = _now;
        Cells[StatusCell] = _status;
        // The row's end does nothing by itself: a press beside a button there must not tick the row.
        Cells[ActionsCell] = new Grid { Background = AdminTvChannelsUi.Clear, Children = { _actions } };
        AddCells();

        Background = AdminTvChannelsUi.Clear;
        PointerEntered += (_, _) => { _hovered = true; Paint(); };
        PointerExited += (_, _) => { _hovered = false; Paint(); };
        Tapped += OnTapped;
        _grip.PointerPressed += (_, args) => host.GripPressed(this, args);
        _grip.PointerMoved += (_, args) => host.GripMoved(args);
        _grip.PointerReleased += (_, args) => host.GripReleased(args);
        _grip.PointerCaptureLost += (_, _) => host.GripLost(this, byKeyboard: false);
        _grip.KeyDown += (_, args) => host.GripKey(this, args);
        _grip.LostFocus += (_, _) => host.GripLost(this, byKeyboard: true);
    }

    internal static bool IsShiftDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnTapped(object sender, TappedRoutedEventArgs args)
    {
        if (State is not { } state) return;
        for (var node = args.OriginalSource as DependencyObject; node != null && node != this; node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase or AdminTvGrip || node == Cells[ActionsCell]) return;
        if (state.Placing) { if (state.CanPlace) _host.PlaceAfter(Channel); return; }
        if (state.Selectable) _host.Choose(Channel, !state.Selected, IsShiftDown());
    }

    /// <summary>The pointer let the row go somewhere else: while it was held, nothing said that it had left.</summary>
    internal void LeaveHover()
    {
        _hovered = false;
        Paint();
    }

    private void Paint()
    {
        var marked = State is { } state && (state.Placing ? state.Moving : state.Selected);
        Background = _hovered ? Ui.Brush("SurfaceHoverBrush") : marked ? Ui.Tint("AccentBackgroundBrush", .5, Ui.Surface) : AdminTvChannelsUi.Clear;
    }

    internal void Update(AdminTvRowState state)
    {
        if (State == state) return;
        var before = State;
        State = state;
        var channel = state.Channel;
        if (before == null || !ReferenceEquals(before.Channel, channel)) UpdateChannel(channel, before?.Channel);

        AdminTvChannelsUi.Show(_check, !state.Placing);
        if (_check.IsChecked != state.Selected) _check.IsChecked = state.Selected;
        // One edit carries no more: the box says that it cannot be ticked.
        _check.IsEnabled = state.Selectable;
        AdminTvChannelsUi.Show(_grip, state.Arranging && !state.Placing);
        _grip.IsEnabled = !state.Busy && state.Settled;
        _more.IsEnabled = !state.Busy;
        Opacity = state.Lifted ? .4 : 1;
        ProtectedCursor = (state.Placing ? state.CanPlace : state.Selectable) ? Hand : null;
        _tile.Resize(state.Wide ? WideTile : NarrowTile, 36);
        Paint();

        var status = Presentation.Status(channel, state.Settings);
        UpdateChips(state);
        UpdateNow(state, status);
        UpdateStatus(state, status);
        UpdateActions(state);
    }

    private void UpdateChannel(AdminTvListChannel channel, AdminTvListChannel? before)
    {
        if (before?.Id != channel.Id || before.Name != channel.Name)
        {
            AdminTvChannelsUi.Named(_check, "TvChannelSelect_" + channel.Id, Text.T("channels.bulk.selectOne", ("name", channel.Name)));
            AdminTvChannelsUi.Named(_grip, "TvChannelGrip_" + channel.Id, Text.T("channels.arrange.grip", ("name", channel.Name)));
            AdminTvChannelsUi.Named(_more, "TvChannelMore_" + channel.Id, Text.T("channels.moreActions", ("name", channel.Name)));
            AdminTvChannelsUi.Named(_name, "TvChannelName_" + channel.Id);
            _chipsKey = _statusKey = _actionsKey = null;
        }
        AdminTvChannelsUi.SetText(_number, string.IsNullOrEmpty(channel.Number) ? Text.None : channel.Number);
        AdminTvChannelsUi.SetTip(_number, string.IsNullOrEmpty(channel.Number) ? null : channel.Number);
        _tile.Show(channel);
        AdminTvChannelsUi.SetText(_name, channel.Name);
        AdminTvChannelsUi.SetTip(_name, channel.Name);
        Optional(_callsign, _callsign, channel.Callsign);
        Optional(_rating, _ratingText, channel.ContentRating);

        var type = Presentation.Type(channel);
        var key = type.Kind + "\n" + type.Fact + "\n" + type.IsLive;
        if (_typeKey != key)
        {
            _typeKey = key;
            _type.Inlines.Clear();
            // The mark stands in the room the first two spaces leave: 14 px at this size.
            _type.Inlines.Add(new Run { Text = "\u2003\u2009" });
            _type.Inlines.Add(new Run { Text = type.Kind, Foreground = AdminTvChannelsUi.Ink, FontWeight = FontWeights.Medium });
            if (type.Fact != null) _type.Inlines.Add(new Run { Text = Text.Separator + type.Fact });
            // A source's name can be long; a schedule's date wraps in full.
            _type.MaxLines = type.IsLive ? 2 : 0;
            _type.TextTrimming = type.IsLive ? TextTrimming.CharacterEllipsis : TextTrimming.None;
            AutomationProperties.SetName(_type, type.Kind + (type.Fact == null ? "" : Text.Separator + type.Fact));
            _mark.CornerRadius = new(type.IsLive ? 4 : 2);
            _mark.BorderBrush = AdminTvChannelsUi.Muted;
            _mark.Background = type.IsLive ? AdminTvChannelsUi.Muted : null;
        }
        AdminTvChannelsUi.SetText(_group, type.Group ?? "");
        AdminTvChannelsUi.Show(_group, type.Group != null);
        AdminTvChannelsUi.SetTip(Cells[TypeCell], type.Tooltip);

        static void Optional(FrameworkElement holder, TextBlock text, string? value)
        {
            AdminTvChannelsUi.SetText(text, value ?? "");
            AdminTvChannelsUi.SetTip(holder, string.IsNullOrEmpty(value) ? null : value);
            AdminTvChannelsUi.Show(holder, !string.IsNullOrEmpty(value));
        }
    }

    private void UpdateChips(AdminTvRowState state)
    {
        var ids = state.Channel.Collections;
        var shown = ids.Take(Presentation.ShownCollections).Select(id => (Id: id, Name: Presentation.CollectionName(id, state.CollectionNames))).ToArray();
        AdminTvChannelsUi.Show(_chips, ids.Count > 0);
        // On a narrow page a cell with nothing in it takes no line.
        AdminTvChannelsUi.Show(_noChips, ids.Count == 0 && state.Wide);
        var key = string.Join('\n', shown.Select(chip => chip.Id + "\t" + chip.Name)) + "\n" + ids.Count;
        if (_chipsKey == key) return;
        _chipsKey = key;
        _chips.Children.Clear();
        foreach (var chip in shown) _chips.Children.Add(Chip(_host, chip.Id, chip.Name));
        if (ids.Count <= shown.Length) return;
        var rest = ids.Count - shown.Length;
        var more = AdminTvChannelsUi.Action(Text.T("channels.moreCollections.count", ("count_text", Text.Number(rest))),
            "TvChannelRest_" + state.Channel.Id, height: 24);
        more.FontSize = 12;
        more.Padding = new(8, 0, 8, 0);
        AutomationProperties.SetName(more, Text.Counted("channels.moreCollections.label", rest));
        more.Click += (_, _) => _host.ShowRest(Channel, more);
        _chips.Children.Add(more);
        _chips.Counter = more;
    }

    /// <summary>A collection's name in an outline, which opens it when its page exists.</summary>
    internal static FrameworkElement Chip(IAdminTvRowHost host, string id, string name)
    {
        var text = AdminTvChannelsUi.Text(name, 12, muted: true, wrap: false);
        text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        var chip = new Border
        {
            Child = text, Padding = new(8, 2, 8, 2), CornerRadius = new(AdminTvChannelsUi.RadiusMd), BorderThickness = new(1), BorderBrush = AdminTvChannelsUi.Line,
            Background = AdminTvChannelsUi.Clear,
        };
        AdminTvChannelsUi.SetTip(chip, name);
        var href = "/admin/live/collections/" + Uri.EscapeDataString(id);
        if (!host.CanOpen(href)) return chip;
        var link = AdminTvChannelsUi.Bare(chip, "TvChannelCollection_" + id, name, () => host.Open(href));
        link.CornerRadius = chip.CornerRadius;
        link.PointerEntered += (_, _) => text.Foreground = AdminTvChannelsUi.Ink;
        link.PointerExited += (_, _) => text.Foreground = AdminTvChannelsUi.Muted;
        return link;
    }

    private void UpdateNow(AdminTvRowState state, AdminTvChannelStatus status)
    {
        var (known, airing) = status.Available ? state.Now : (true, null);
        AdminTvChannelsUi.Show(_airing, airing != null);
        AdminTvChannelsUi.Show(_nothing, known && airing == null && state.Wide);
        // What is on is read after the row: its two lines have their room before.
        _now.MinHeight = status.Available && state.Settings is { Enabled: true } ? 26 : 0;
        if (airing == null) return;
        AdminTvChannelsUi.SetText(_title, airing.Title);
        AdminTvChannelsUi.SetTip(_title, airing.Title);
        var done = Math.Clamp(airing.Progress, 0, 1);
        if (Math.Abs(_bar.ColumnDefinitions[0].Width.Value - done) < .0005) return;
        _bar.ColumnDefinitions[0].Width = new(done, GridUnitType.Star);
        _bar.ColumnDefinitions[1].Width = new(1 - done, GridUnitType.Star);
    }

    private void UpdateStatus(AdminTvRowState state, AdminTvChannelStatus status)
    {
        var channel = state.Channel;
        // Where channels are placed, what moves one is not offered again.
        var warnings = status.Warnings.Where(warning => !(state.Placing && warning.Target == AdminTvStatusTarget.Move)).ToArray();
        var key = status.Available + "\n" + status.State + "\n" + string.Join('\n', warnings.Select(warning => warning.Target + warning.Text)) + "\n" + channel.Live?.Source.Id;
        if (_statusKey != key)
        {
            _statusKey = key;
            _status.Children.Clear();
            if (status.State != null)
            {
                var ink = status.Available ? Ui.Solid(Ui.Emerald400) : AdminTvChannelsUi.Muted;
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                line.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new(3), Background = ink, VerticalAlignment = VerticalAlignment.Center });
                var text = AdminTvChannelsUi.Text(status.State, 12);
                text.Foreground = ink;
                line.Children.Add(text);
                _status.Children.Add(line);
            }
            foreach (var warning in warnings)
            {
                var text = AdminTvChannelsUi.Text(warning.Text, 12);
                text.Foreground = Ui.Brush("WarningLabelBrush");
                var href = warning.Target switch
                {
                    AdminTvStatusTarget.Settings => "/admin/settings/live-tv",
                    AdminTvStatusTarget.Source when channel.Live != null => "/admin/live/sources/" + Uri.EscapeDataString(channel.Live.Source.Id),
                    AdminTvStatusTarget.Channel => ChannelHref(channel),
                    _ => null,
                };
                Action? press = warning.Target == AdminTvStatusTarget.Move ? () => _host.Move(Channel) : href != null && _host.CanOpen(href) ? () => _host.Open(href) : null;
                _status.Children.Add(AdminTvChannelsUi.Link(text, "TvChannel" + warning.Target + "_" + channel.Id, press));
            }
        }
        foreach (var link in _status.Children.OfType<Button>())
            if (AutomationProperties.GetAutomationId(link) == "TvChannelMove_" + channel.Id) link.IsEnabled = !state.Busy;
    }

    internal static string ChannelHref(AdminTvListChannel channel) => ChannelHref(channel.Id);
    internal static string ChannelHref(string id) => "/admin/live/channels/" + Uri.EscapeDataString(id);

    private void UpdateActions(AdminTvRowState state)
    {
        var channel = state.Channel;
        var href = ChannelHref(channel);
        var opens = !state.Placing && _host.CanOpen(href);
        var key = channel.Id + "\n" + (state.Placing ? state.Moving ? "moving" : state.CanPlace ? "place" : "" : opens ? "open" : "menu");
        if (_actionsKey == key) return;
        _actionsKey = key;
        AdminTvChannelsUi.Show(_more, !state.Placing);
        if (_more.Parent == null) _actions.Children.Add(_more);
        if (opens && _open == null)
        {
            _open = AdminTvChannelsUi.IconAction("chevron-right", "", "");
            _open.Click += (_, _) => _host.Open(ChannelHref(Channel));
            _actions.Children.Add(_open);
        }
        if (_open != null)
        {
            AdminTvChannelsUi.Show(_open, opens);
            AdminTvChannelsUi.Named(_open, "TvChannelOpen_" + channel.Id, Text.T("builder.list.editOf", ("name", channel.Name)));
        }
        if (state.Placing && _place == null)
        {
            _place = AdminTvChannelsUi.Action(Text.T("channels.arrange.placeAfter"), "");
            _place.Click += (_, _) => _host.PlaceAfter(Channel);
            _movingTag = AdminTvChannelsUi.Badge(AdminTvChannelsUi.Text(Text.T("channels.arrange.movingTag"), 12), "secondary");
            _actions.Children.Add(_place);
            _actions.Children.Add(_movingTag);
        }
        if (_place == null) return;
        AdminTvChannelsUi.Show(_place, state is { Placing: true, CanPlace: true });
        AdminTvChannelsUi.Show(_movingTag!, state is { Placing: true, Moving: true });
        AdminTvChannelsUi.Named(_place, "TvChannelPlace_" + channel.Id, Text.T("channels.arrange.afterOf", ("name", channel.Name)));
    }
}

/// <summary>The handle a row is dragged by, with the pointer or with the keyboard on it.</summary>
internal sealed class AdminTvGrip : ContentControl
{
    private readonly Border _ground = new() { Width = 28, Height = 28, CornerRadius = new(AdminTvChannelsUi.RadiusMd), Background = AdminTvChannelsUi.Clear };

    internal AdminTvGrip()
    {
        _ground.Child = AdminTvChannelsUi.Icon("grip-vertical", 16, AdminTvChannelsUi.Muted);
        Content = _ground;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        VerticalAlignment = VerticalAlignment.Center;
        CornerRadius = new(AdminTvChannelsUi.RadiusMd);
        // A finger on it drags the row; it does not scroll the page.
        ManipulationMode = ManipulationModes.None;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        PointerEntered += (_, _) => _ground.Background = Ui.Brush("AccentBackgroundBrush");
        PointerExited += (_, _) => _ground.Background = AdminTvChannelsUi.Clear;
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1 : .5;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(AdminTvGrip owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Thumb;
        protected override string GetHelpTextCore() => Core.Localization.AppStrings.Get("web.common.sortable.instructions",
            fallback: "To move an item, focus its handle and press Space or Enter. Use the arrow keys to move it, Space or Enter to drop it, or Escape to cancel.");
    }
}

/// <summary>Collection chips on lines of at most two: two share a line, and one alone may take the whole width (WebUI <c>max-w-[calc(50%-2px)]</c>).</summary>
internal sealed class AdminTvChips : Panel
{
    private const double Gap = 4;
    private readonly List<Rect> _places = [];

    /// <summary>"+N", which keeps its own width.</summary>
    internal FrameworkElement? Counter { get; set; }

    protected override Size MeasureOverride(Size available)
    {
        _places.Clear();
        var width = double.IsFinite(available.Width) ? available.Width : 400;
        var most = Children.Count > 1 ? Math.Max(0, Math.Floor(width / 2 - Gap / 2)) : width;
        double x = 0, y = 0, line = 0, used = 0;
        foreach (var child in Children)
        {
            child.Measure(new(ReferenceEquals(child, Counter) ? width : most, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width + SiloPlayer.Controls.LayoutTolerance.Fit) { y += line + Gap; x = 0; line = 0; }
            _places.Add(new(x, y, size.Width, size.Height));
            line = Math.Max(line, size.Height);
            used = Math.Max(used, x + size.Width);
            x += size.Width + Gap;
        }
        return new(Math.Min(width, used), y + line);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (var at = 0; at < Children.Count && at < _places.Count; at++) Children[at].Arrange(_places[at]);
        return final;
    }
}
