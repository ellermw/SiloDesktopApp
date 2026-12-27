using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The sources' own groups in the player's channel list, to pick one from (WebUI <c>GroupPicker.tsx</c>, over a picture). There
/// can be thousands, so only the rows in view are made. The focus stays in the box; what the keys do is
/// <see cref="ChannelGroupPicker"/>'s.
/// </summary>
internal sealed class ChannelListPickerView : Grid
{
    private readonly double _rowHeight;
    private readonly TextBox _box;
    private readonly ScrollViewer _scroll;
    private readonly LiveVirtualPanel _list;
    private readonly TextBlock _none = HudColors.Text(14, lineHeight: 20, ash: true, lines: 3);
    private readonly Action<string> _choose;
    private ChannelGroupPicker? _picker;
    private bool _center;

    internal ChannelListPickerView(double textSize, double textScale, Action<string> choose)
    {
        _choose = choose;
        _rowHeight = 44 * textScale;
        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        RowDefinitions.Add(new() { Height = LiveUi.Star });
        RowSpacing = 8;
        (var field, _box) = HudSearchField.Create(textSize);
        OwnClearButton.SetReplacesBuiltIn(_box, true);
        Children.Add(field);
        _list = new LiveVirtualPanel(() => new Row(this), (place, index) => ((Row)place).Show(index)) { PlaceHeight = _ => _rowHeight, Reach = 200, Margin = new(0, 0, 12, 0) };
        (_none.TextAlignment, _none.Margin, _none.VerticalAlignment) = (TextAlignment.Center, new(12, _rowHeight + 24, 12, 0), VerticalAlignment.Top);
        _scroll = new ScrollViewer
        {
            Content = _list, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        SmoothWheelScrolling.Attach(_scroll);
        Children.Add(_scroll.At(1));
        Children.Add(_none.At(1));
        // While the text changes, not after: what is typed next finds the list as it is.
        _box.TextChanging += (_, _) =>
        {
            if (_picker is not { } picker || picker.Typed == _box.Text) return;
            picker.Type(_box.Text);
            Draw();
            _scroll.ChangeView(null, 0, null, true);
        };
        _box.PreviewKeyDown += OnKey;
        // The one in use is in the middle as the picker opens, once the list has the height of its rows.
        _scroll.SizeChanged += (_, _) => Center();
        _list.SizeChanged += (_, _) => Center();
    }

    internal TextBox Box => _box;

    /// <summary>Shows a picker just opened, or the one it shows as its groups are now.</summary>
    internal void Show(ChannelGroupPicker picker)
    {
        var opened = !ReferenceEquals(picker, _picker);
        _picker = picker;
        if (opened)
        {
            Say();
            _box.Text = picker.Typed;
            _center = true;
        }
        Draw();
        Center();
    }

    internal void Say()
    {
        var find = LiveStrings.Get("web.tv.groups.find", "Find a group");
        HudSearchField.Say(_box, find, find);
        AutomationProperties.SetName(_list, LiveStrings.Get("web.tv.groups.title", "Groups"));
        _none.Text = LiveStrings.Get("web.tv.groups.none", "No group has that name");
        _list.Refresh();
    }

    private void Draw()
    {
        _none.Show(_picker!.NoMatch);
        _list.Count = _picker.Count;
        _list.Refresh();
    }

    private void Center()
    {
        if (!_center || _picker == null || _scroll.ActualHeight <= 0 || Math.Abs(_list.ActualHeight - _picker.Count * _rowHeight) > 1) return;
        _center = false;
        var top = Math.Max(0, _picker.ActivePlace * _rowHeight - (_scroll.ActualHeight - _rowHeight) / 2);
        DispatcherQueue.TryEnqueue(() => _scroll.ChangeView(null, top, null, true));
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        if (_picker is not { } picker || ChannelListPanel.HasModifier) return;
        if (args.Key == Windows.System.VirtualKey.Enter)
        {
            args.Handled = true;
            if (picker.EnterKey is { } key) _choose(key);
            return;
        }
        if (ChannelListPanel.KeyOf(args.Key) is not { } moves) return;
        if (!picker.Press(moves, (int)(_scroll.ViewportHeight / _rowHeight) - 1)) return;
        args.Handled = true;
        _list.Refresh();
        var top = picker.ActivePlace * _rowHeight;
        if (top < _scroll.VerticalOffset) _scroll.ChangeView(null, top, null, true);
        else if (top + _rowHeight > _scroll.VerticalOffset + _scroll.ViewportHeight) _scroll.ChangeView(null, top + _rowHeight - _scroll.ViewportHeight, null, true);
        // The box keeps the focus, so what the keys are on has to be said.
        (FrameworkElementAutomationPeer.FromElement(_box) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_box))?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, Spoken(picker.ActivePlace), "channel-group");
    }

    private (string Name, int? Count) Facts(int place) => place == 0 ? (LiveStrings.Get("web.tv.groups.all", "All groups"), null)
        : (_picker!.Matches[place - 1].Name, _picker.Matches[place - 1].ChannelCount);

    private string Spoken(int place)
    {
        var (name, count) = Facts(place);
        return count is { } channels ? name + ", " + LiveStrings.Channels(channels) : name;
    }

    private sealed class Row : UserControl
    {
        private readonly ChannelListPickerView _owner;
        // A press picks; the focus stays in the box, where the keys are.
        private readonly HudButton _button = new() { AllowFocusOnInteraction = false, TabStop = false, Padding = new(10, 0, 10, 0), CornerRadius = new(12) };
        private readonly Canvas _check = LiveIcon.Create("check", 16, HudColors.Paper);
        private readonly TextBlock _name = HudColors.Text(14).Foreign(), _count = HudColors.Text(12, ash: true).Tabular();
        private int _place;

        internal Row(ChannelListPickerView owner)
        {
            _owner = owner;
            IsTabStop = false;
            var content = LiveUi.Columns(8, new(16), LiveUi.Star, LiveUi.Auto);
            _check.VerticalAlignment = _name.VerticalAlignment = _count.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(_check);
            content.Children.Add(_name.At(column: 1));
            content.Children.Add(_count.At(column: 2));
            _button.Content = content;
            _button.HorizontalAlignment = _button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            _button.VerticalAlignment = _button.VerticalContentAlignment = VerticalAlignment.Stretch;
            _button.Click += (_, _) => { if (_owner._picker is { } picker && _place < picker.Count) _owner._choose(picker.KeyAt(_place)); };
            Content = _button;
            Loaded += (_, _) => ChannelListPanel.Size(this);
        }

        internal void Show(int place)
        {
            _place = place;
            if (_owner._picker is not { } picker || place >= picker.Count) return;
            var (name, count) = _owner.Facts(place);
            var chosen = place == picker.ChosenPlace;
            _name.Set(name);
            _count.Set(count is { } channels ? LiveStrings.Count(channels) : "");
            _check.Opacity = chosen ? 1 : 0;
            _name.FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal;
            _button.Colors(place == picker.ActivePlace ? HudColors.Hover : LiveUi.Clear, HudColors.Hover, HudColors.Paper);
            _button.Named(_owner.Spoken(place));
            AutomationProperties.SetItemStatus(_button, chosen ? Core.Localization.AppStrings.Get("web.player.quality.selected", fallback: "Selected") : "");
        }
    }
}
