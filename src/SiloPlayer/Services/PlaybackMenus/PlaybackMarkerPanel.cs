using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Services.Companion;
using SiloPlayer.Views.Admin;
using Windows.Graphics;
using VirtualKey = Windows.System.VirtualKey;

namespace SiloPlayer.Services.PlaybackMenus;

/// <summary>What the marker editor's panel asks the player for. Everything else it does to the draft itself.</summary>
internal sealed record MarkerPanelActions(Action Changed, Func<double> Playhead, Action Close, Action Save, Action<string> PlayerKey);

/// <summary>
/// The player's marker editor (official MarkerEditPanel): the four kinds with their ranges, the selected one with its tools. It
/// floats over the video above the controls, is dragged by its head, and takes clicks without taking the keyboard from the
/// video. It draws a <see cref="PlayerMarkerEditor"/> and is updated in place.
/// </summary>
internal sealed class PlaybackMarkerPanel : CompanionSurface
{
    internal const double PanelWidth = 352, EdgeMargin = 8;
    // The window keeps one size; what shows and takes clicks is the panel's own outline.
    private const double WindowHeight = 560;

    private static Windows.UI.Color Light(double opacity) => Windows.UI.Color.FromArgb((byte)Math.Round(255 * opacity), 255, 255, 255);
    private static SolidColorBrush White(double opacity) => new(Light(opacity));
    private static readonly Windows.UI.Color NeutralColor = Windows.UI.Color.FromArgb(255, 0x17, 0x17, 0x17), DangerColor = Windows.UI.Color.FromArgb(255, 0xFF, 0xA2, 0xA2);
    private static Brush Neutral => new SolidColorBrush(NeutralColor);
    private static FontFamily Mono => new("Cascadia Mono, Consolas");

    /// <summary>Official MARKER_DOT_COLORS (Tailwind 400), as the seek bar draws them.</summary>
    internal static Windows.UI.Color DotColor(string kind) => kind switch
    {
        "intro" => Windows.UI.Color.FromArgb(255, 0x51, 0xA2, 0xFF), "recap" => Windows.UI.Color.FromArgb(255, 0xFF, 0x89, 0x04),
        "credits" => Windows.UI.Color.FromArgb(255, 0xC2, 0x7A, 0xFF), _ => Windows.UI.Color.FromArgb(255, 0x00, 0xD3, 0xF2),
    };

    internal static string KindLabel(string kind) => AppStrings.Get("web.markers.kind." + kind, fallback: MarkerEditPlan.Label(kind));

    private readonly PlayerMarkerEditor _editor;
    private readonly MarkerPanelActions _actions;
    private readonly Grid _root;
    private readonly Border _frame;
    private readonly DragHead _head = new() { Background = PlaybackMenuStyle.Clear, Padding = new Thickness(16, 14, 16, 12), ColumnSpacing = 8 };
    private readonly TextBlock _title = Line(14, White(1), FontWeights.SemiBold), _hint = Line(11, White(.4)), _clock = Line(11, White(.4));
    private readonly Button _close, _resetAll, _cancel, _save;
    private readonly TextBlock _resetAllText = Line(12, null, FontWeights.Medium), _cancelText = Line(12, null, FontWeights.Medium),
        _saveText = Line(12, null, FontWeights.SemiBold), _error = Line(11, new SolidColorBrush(DangerColor));
    private readonly Border _errorBox;
    private readonly FrameworkElement _saveIcon;
    private readonly ProgressRing _saving;
    private readonly List<KindRow> _rows = [];
    private readonly StackPanel _list = new() { Spacing = 4, Padding = new Thickness(8, 0, 8, 8) };
    private long _language = -1;
    private readonly Grid _foot = new() { ColumnSpacing = 6 };
    private double _scale = 1, _height, _wordsWidth;
    private RectInt32 _window;
    private (double X, double Y) _offset, _dragBase;
    private (int X, int Y) _dragFrom;
    private bool _dragging;

    internal PlaybackMarkerPanel(MpvVideoWindow owner, PlayerMarkerEditor editor, MarkerPanelActions actions)
        : this(owner, editor, actions, new Grid { RequestedTheme = ElementTheme.Dark }) { }

    private PlaybackMarkerPanel(MpvVideoWindow owner, PlayerMarkerEditor editor, MarkerPanelActions actions, Grid root)
        : base(owner, root, AppStrings.Get("web.markers.editTitle", fallback: "Edit markers"), activates: false)
    {
        _editor = editor; _actions = actions; _root = root;

        _head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var grip = Icon("grip-horizontal", 16, White(.3));
        grip.VerticalAlignment = VerticalAlignment.Top; grip.Margin = new Thickness(0, 2, 0, 0);
        _head.Children.Add(grip);
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level2);
        _hint.TextWrapping = TextWrapping.Wrap;
        var words = new StackPanel { Spacing = 2 };
        words.Children.Add(_title); words.Children.Add(_hint);
        Grid.SetColumn(words, 1); _head.Children.Add(words);
        _close = IconButton("x-mark", 16, 4, Light(.5), Light(1), actions.Close);
        _close.VerticalAlignment = VerticalAlignment.Top; _close.Margin = new Thickness(0, 0, -4, 0);
        Grid.SetColumn(_close, 2); _head.Children.Add(_close);

        foreach (var kind in MarkerEditPlan.Kinds)
        {
            var row = new KindRow(this, kind);
            _rows.Add(row); _list.Children.Add(row.Box);
        }

        _error.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _errorBox = new Border
        {
            Margin = new Thickness(16, 0, 16, 8), Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(6),
            Background = PlaybackMenuStyle.Rgb(38, 0xFB, 0x2C, 0x36), Child = _error, Visibility = Visibility.Collapsed,
        };

        _resetAll = TextButton(Light(.6), 10, () => { _editor.ResetAll(); _actions.Changed(); });
        _resetAllText.TextTrimming = TextTrimming.CharacterEllipsis;
        _resetAll.Content = IconAndText(Icon("rotate-ccw", 14, White(.6)), _resetAllText, 4);
        _resetAll.HorizontalAlignment = HorizontalAlignment.Right;
        _cancel = TextButton(Light(.7), 12, actions.Close);
        _cancel.Content = _cancelText;
        _save = Plain(new(Light(1), Light(.9), Light(.9), NeutralColor, NeutralColor), 8, actions.Save);
        _save.Padding = new Thickness(14, 6, 14, 6);
        _saveIcon = Icon("check", 14, Neutral);
        _saving = new ProgressRing { Width = 12, Height = 12, MinWidth = 0, MinHeight = 0, IsActive = false, Foreground = Neutral, Visibility = Visibility.Collapsed };
        var slot = new Grid { Width = 14, Height = 14 };
        slot.Children.Add(_saveIcon); slot.Children.Add(_saving);
        _save.Content = IconAndText(slot, _saveText, 6);
        _clock.FontFamily = Mono; _clock.VerticalAlignment = VerticalAlignment.Center;
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _foot.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        FrameworkElement[] parts = [_clock, _resetAll, _cancel, _save];
        for (var column = 0; column < parts.Length; column++) { Grid.SetColumn(parts[column], column); _foot.Children.Add(parts[column]); }

        var body = new StackPanel();
        body.Children.Add(_head); body.Children.Add(_list); body.Children.Add(_errorBox);
        body.Children.Add(new Border
        {
            BorderBrush = White(.06), BorderThickness = new Thickness(0, 1, 0, 0), Background = PlaybackMenuStyle.Rgb(51, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 0, PlaybackMenuStyle.PanelRadius - 1, PlaybackMenuStyle.PanelRadius - 1), Padding = new Thickness(16, 12, 16, 12), Child = _foot,
        });
        _frame = new Border
        {
            Background = Neutral, BorderBrush = White(.1), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(PlaybackMenuStyle.PanelRadius),
            VerticalAlignment = VerticalAlignment.Top, Child = body,
        };
        root.Children.Add(_frame);
        root.PreviewKeyDown += OnKeyDown;
        _frame.SizeChanged += OnFrameSizeChanged;
        _head.PointerPressed += OnHeadPressed;
        _head.PointerMoved += OnHeadMoved;
        _head.PointerReleased += (_, args) => { _dragging = false; _head.ReleasePointerCapture(args.Pointer); };
        _head.PointerCaptureLost += (_, _) => _dragging = false;
        Relabel();
    }

    internal FrameworkElement Root => _root;
    /// <summary>The panel itself; the window around it is larger and shows nothing.</summary>
    internal FrameworkElement Frame => _frame;

    // -- What it shows --

    private void Relabel()
    {
        _language = AppStrings.Current.Generation;
        AppLocalization.ApplyDirection(_root);
        CompanionParts.SetText(_title, AppStrings.Get("web.markers.editTitle", fallback: "Edit markers"));
        AutomationProperties.SetName(_root, _title.Text);
        CompanionParts.SetText(_hint, AppStrings.Get("web.markers.panel.hint", fallback: "Drag the timeline handles, or set points to the playhead."));
        AutomationProperties.SetName(_close, AppStrings.Get("web.markers.panel.closeLabel", fallback: "Close marker editor"));
        CompanionParts.SetText(_resetAllText, AppStrings.Get("web.markers.panel.resetAll", fallback: "Reset all"));
        AutomationProperties.SetName(_resetAll, _resetAllText.Text);
        ToolTipService.SetToolTip(_resetAll, AppStrings.Get("web.markers.panel.resetAllTitle", fallback: "Reset all markers to saved"));
        CompanionParts.SetText(_cancelText, AppStrings.Get("common.cancel", fallback: "Cancel"));
        AutomationProperties.SetName(_cancel, _cancelText.Text);
        CompanionParts.SetText(_saveText, AppStrings.Get("web.markers.save", fallback: "Save"));
        AutomationProperties.SetName(_save, _saveText.Text);
        foreach (var row in _rows) row.Relabel();
    }

    /// <summary>Brings the panel to the draft and the playhead of this moment. Nothing is built again.</summary>
    internal void Apply()
    {
        if (_language != AppStrings.Current.Generation)
        {
            Relabel();
            MeasureWords();
            if (Shown) Place();
        }
        foreach (var row in _rows) row.Apply();
        CompanionParts.SetText(_error, _editor.Error ?? "");
        CompanionParts.Show(_errorBox, _editor.Error != null);
        CompanionParts.SetText(_clock, PlayerService.FormatTime(_actions.Playhead()));
        // Its place is kept while there is nothing to reset, so the panel has one width.
        if (_resetAll.IsEnabled != _editor.Dirty || _resetAll.Opacity != (_editor.Dirty ? 1 : 0))
        {
            Enable(_resetAll, _editor.Dirty, 0);
            AutomationProperties.SetAccessibilityView(_resetAll, _editor.Dirty ? AccessibilityView.Content : AccessibilityView.Raw);
        }
        Enable(_save, _editor.Dirty && !_editor.Saving, .4);
        if (_saving.IsActive != _editor.Saving) _saving.IsActive = _editor.Saving;
        CompanionParts.Show(_saving, _editor.Saving);
        CompanionParts.Show(_saveIcon, !_editor.Saving);
    }

    /// <summary>The panel opens where it belongs. A viewer on the keyboard gets the keyboard moved to it.</summary>
    internal void Open(bool activate)
    {
        Apply();
        Show(activate);
        if (activate) FocusSelected();
    }

    /// <summary>The editor closed: the next time the panel is back in its own place.</summary>
    internal void Leave()
    {
        Hide();
        _dragging = false;
        _offset = default;
    }

    private void FocusSelected() => _rows.First(row => row.Kind == _editor.ActiveKind).Select.Focus(FocusState.Keyboard);

    protected override void OnLaidOut()
    {
        App.Services?.GetService<AccessibilityService>()?.ApplySavedToNew(_root);
        MeasureWords();
        if (IsForeground && !CompanionParts.HasFocus(_root)) FocusSelected();
    }

    // The lower row in words of the interface language: the panel is never narrower than it.
    private void MeasureWords()
    {
        if (!_foot.IsLoaded) return;
        _foot.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        _wordsWidth = Math.Ceiling(_foot.DesiredSize.Width) + 34;
        _foot.InvalidateMeasure();
    }

    // -- Where it is --

    internal override void Place()
    {
        if (!TryGetVideo(out var video, out var scale)) return;
        _scale = scale;
        double videoWidth = video.Width / scale, videoHeight = video.Height / scale;
        var text = Math.Max(1, CompanionParts.TextScale);
        var width = Math.Max(1, Math.Min(Math.Max(PanelWidth * text, _wordsWidth), videoWidth - 2 * EdgeMargin));
        // Official: 1.5rem from the start and 11rem from the bottom; 1rem and 10rem on a narrow player. Like the other panels of
        // the player it keeps its side in a right-to-left language: the controls under it do not mirror, and the skip pill is opposite.
        var wide = videoWidth >= PlaybackCompanionPanel.NarrowWidth;
        double left = wide ? 24 : 16, bottom = wide ? 176 : 160;
        var height = _height > 0 ? _height : 300;
        var top = videoHeight - bottom - height;
        // The panel stays inside the player, however it was dragged and whatever size the player has now.
        var x = Math.Max(EdgeMargin, Math.Min(videoWidth - width - EdgeMargin, left + _offset.X));
        var y = Math.Max(EdgeMargin, Math.Min(videoHeight - height - EdgeMargin, top + _offset.Y));
        if (_dragging) _offset = (x - left, y - top);
        _window = new RectInt32(video.X + (int)Math.Round(x * scale), video.Y + (int)Math.Round(y * scale), (int)Math.Round(width * scale), (int)Math.Round(WindowHeight * text * scale));
        Move(_window);
        if (_height > 0) Outline(_window.Width, (int)Math.Ceiling(_height * scale), (int)Math.Round(PlaybackMenuStyle.PanelRadius * scale), CompanionCorners.All);
    }

    private void OnFrameSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // It shows once its height is known, and keeps its lower edge when a message adds a line. A window is not moved from
        // inside its own layout.
        if (args.NewSize.Height <= 0 || Math.Abs(args.NewSize.Height - _height) < .5) return;
        _height = args.NewSize.Height;
        _root.DispatcherQueue.TryEnqueue(Place);
    }

    private void OnHeadPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(_head).Properties.IsLeftButtonPressed || !_head.CapturePointer(args.Pointer)) return;
        args.Handled = true;
        var (x, y) = OnScreen(args);
        BeginDrag(x, y);
    }

    private void OnHeadMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_dragging) return;
        var (x, y) = OnScreen(args);
        DragTo(x, y);
    }

    // The window moves with the pointer, so a point inside it would run after itself.
    private (int X, int Y) OnScreen(PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && GetCursorPos(out var cursor)) return (cursor.X, cursor.Y);
        var point = args.GetCurrentPoint(null).Position;
        return (_window.X + (int)Math.Round(point.X * _scale), _window.Y + (int)Math.Round(point.Y * _scale));
    }

    internal void BeginDrag(int x, int y)
    {
        _dragging = true;
        _dragFrom = (x, y);
        // From where the panel is, also when a smaller player holds it back from where it was put.
        Place();
        _dragBase = _offset;
    }

    internal void DragTo(int x, int y)
    {
        if (!_dragging) return;
        _offset = (_dragBase.X + (x - _dragFrom.X) / _scale, _dragBase.Y + (y - _dragFrom.Y) / _scale);
        Place();
    }

    // -- The keyboard --

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        // A modified key is another shortcut.
        foreach (var modifier in new[] { VirtualKey.Shift, VirtualKey.Control, VirtualKey.Menu, VirtualKey.LeftWindows, VirtualKey.RightWindows })
            if (InputKeyboardSource.GetKeyStateForCurrentThread(modifier).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        if (args.Key is VirtualKey.Escape or VirtualKey.GamepadB or VirtualKey.GoBack)
        {
            // Escape never throws the edits away: it only leaves the panel.
            args.Handled = true;
            ReturnToVideo();
            return;
        }
        // The player's own keys go on working from the panel; Enter presses its buttons.
        if (PlayerKey(args.Key) is not { } key) return;
        args.Handled = true;
        _actions.PlayerKey(key);
    }

    internal static string? PlayerKey(VirtualKey key) => key switch
    {
        VirtualKey.Space => "SPACE", VirtualKey.Left => "LEFT", VirtualKey.Right => "RIGHT",
        VirtualKey.K => "k", VirtualKey.F => "f", VirtualKey.M => "m", VirtualKey.C => "c",
        _ => null,
    };

    // -- Parts --

    // Without a brush of its own a line takes the colour of the button it is on, in every state.
    private static TextBlock Line(double size, Brush? brush, Windows.UI.Text.FontWeight? weight = null)
    {
        var line = new TextBlock { FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        if (brush != null) line.Foreground = brush;
        // A line that is first shown later takes the viewer's text size then.
        return CompanionParts.Sized(line);
    }

    // A picture of a thing keeps its direction in a right-to-left panel.
    private static Viewbox Icon(string name, double size, Brush brush)
    {
        var icon = WebUiIcon.Create(name, size, brush);
        icon.FlowDirection = FlowDirection.LeftToRight;
        return icon;
    }

    private static void Enable(Button button, bool enabled, double dimmed)
    {
        if (button.IsEnabled != enabled) button.IsEnabled = enabled;
        var opacity = enabled ? 1 : dimmed;
        if (button.Opacity != opacity) button.Opacity = opacity;
    }

    /// <summary>A button's fills in every state. One that is off keeps its own and is dimmed as a whole.</summary>
    private readonly record struct Coat(Windows.UI.Color Rest, Windows.UI.Color Hover, Windows.UI.Color Pressed, Windows.UI.Color Text, Windows.UI.Color HoverText,
        Windows.UI.Color Border = default, Windows.UI.Color HoverBorder = default);

    private static Button Plain(Coat coat, double radius, Action click)
    {
        var button = new Button { MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(radius), VerticalAlignment = VerticalAlignment.Center };
        Paint(button, coat);
        button.Click += (_, _) => click();
        return button;
    }

    // Each state gets a brush of its own, once: a resource of a button is not replaced afterwards.
    private static void Paint(Button button, Coat coat)
    {
        button.Background = new SolidColorBrush(coat.Rest); button.Foreground = new SolidColorBrush(coat.Text);
        button.BorderBrush = new SolidColorBrush(coat.Border); button.BorderThickness = new Thickness(coat.Border == default ? 0 : 1);
        foreach (var (state, fill, text, border) in new[]
        {
            ("", coat.Rest, coat.Text, coat.Border), ("PointerOver", coat.Hover, coat.HoverText, coat.HoverBorder),
            ("Pressed", coat.Pressed, coat.HoverText, coat.HoverBorder), ("Disabled", coat.Rest, coat.Text, coat.Border),
        })
        {
            button.Resources["ButtonBackground" + state] = new SolidColorBrush(fill);
            button.Resources["ButtonForeground" + state] = new SolidColorBrush(text);
            button.Resources["ButtonBorderBrush" + state] = new SolidColorBrush(border);
        }
        button.FocusVisualPrimaryBrush = PlaybackMenuStyle.Lamp(); button.FocusVisualSecondaryBrush = PlaybackMenuStyle.Rgb(153, 0, 0, 0);
    }

    private static Button TextButton(Windows.UI.Color text, double side, Action click)
    {
        var button = Plain(new(default, Light(.1), Light(.1), text, Light(1)), 8, click);
        button.Padding = new Thickness(side, 6, side, 6);
        return button;
    }

    private static Button IconButton(string icon, double size, double padding, Windows.UI.Color colour, Windows.UI.Color hover, Action click)
    {
        var button = Plain(new(default, Light(.1), Light(.1), colour, hover), 6, click);
        button.Padding = new Thickness(padding);
        // The icon's own brush follows the pointer: its strokes do not take the button's foreground.
        var stroke = new SolidColorBrush(colour);
        button.Content = Icon(icon, size, stroke);
        button.PointerEntered += (_, _) => { if (button.IsEnabled) stroke.Color = hover; };
        button.PointerExited += (_, _) => stroke.Color = colour;
        button.PointerCanceled += (_, _) => stroke.Color = colour;
        button.IsEnabledChanged += (_, _) => { if (!button.IsEnabled) stroke.Color = colour; };
        return button;
    }

    private static Grid IconAndText(FrameworkElement icon, TextBlock text, double gap)
    {
        var content = new Grid { ColumnSpacing = gap };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(icon);
        Grid.SetColumn(text, 1); content.Children.Add(text);
        return content;
    }

    /// <summary>The head is what the panel is dragged by, and the pointer says so.</summary>
    private sealed partial class DragHead : Grid
    {
        internal DragHead() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }

    /// <summary>One kind: its dot, name and range; under them, while it is selected, what sets, resets and removes it.</summary>
    private sealed class KindRow
    {
        private readonly PlaybackMarkerPanel _panel;
        private readonly Ellipse _ring, _dot;
        private readonly TextBlock _name = Line(13, White(.7), FontWeights.Medium), _range = Line(11, White(.35)), _startText = Line(11, null, FontWeights.Medium), _endText = Line(11, null, FontWeights.Medium);
        private readonly Button _start, _end, _reset, _clear;
        private readonly Grid _tools = new() { ColumnSpacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        private bool? _active, _set;

        internal string Kind { get; }
        internal Border Box { get; }
        internal SelectableButton Select { get; }

        internal KindRow(PlaybackMarkerPanel panel, string kind)
        {
            _panel = panel; Kind = kind;
            var colour = new SolidColorBrush(DotColor(kind));
            _ring = new Ellipse { Width = 14, Height = 14, Margin = new Thickness(-2), Fill = White(.25) };
            _dot = new Ellipse { Fill = colour, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            // The slot keeps its size, so the names stay in line whichever kind is selected.
            var slot = new Grid { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
            slot.Children.Add(_ring); slot.Children.Add(_dot);
            _range.FontFamily = Mono;
            var line = new Grid { ColumnSpacing = 10 };
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) line.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            _name.TextTrimming = TextTrimming.CharacterEllipsis;
            line.Children.Add(slot);
            Grid.SetColumn(_name, 1); line.Children.Add(_name);
            Grid.SetColumn(_range, 2); line.Children.Add(_range);
            Select = new SelectableButton
            {
                // The button is cut to its corners, and the selected dot's ring stands two pixels out of its slot.
                MinWidth = 0, MinHeight = 27, Padding = new Thickness(2, 4, 0, 4), Margin = new Thickness(-2, 0, 0, 0), CornerRadius = new CornerRadius(6), Content = line, SelectionContainer = panel._list,
                Role = AutomationControlType.ListItem, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Choose = Choose,
            };
            Paint(Select, new(default, default, default, Light(1), Light(1)));
            Select.Click += (_, _) => Choose();

            _start = EdgeButton(_startText, start: true);
            _end = EdgeButton(_endText, start: false);
            _reset = IconButton("rotate-ccw", 14, 6, Light(.4), Light(1), () => { panel._editor.Reset(Kind); panel._actions.Changed(); });
            _clear = IconButton("trash-2", 14, 6, Light(.4), DangerColor, () => { panel._editor.Clear(Kind); panel._actions.Changed(); });
            foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _tools.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            _clear.Margin = new Thickness(-4, 0, 0, 0);
            foreach (var (part, column) in new[] { (_start, 0), (_end, 1), (_reset, 3), (_clear, 4) }) { Grid.SetColumn(part, column); _tools.Children.Add(part); }

            var content = new StackPanel();
            content.Children.Add(Select); content.Children.Add(_tools);
            Box = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = content };
        }

        private Button EdgeButton(TextBlock text, bool start)
        {
            var button = Plain(new(Light(.05), Light(.1), Light(.16), Light(.85), Light(1), Light(.1), Light(.2)), 6, () =>
            {
                _panel._editor.SetEdge(Kind, start, _panel._actions.Playhead());
                _panel._actions.Changed();
            });
            button.Padding = new Thickness(10, 4, 10, 4);
            button.Content = text;
            return button;
        }

        private void Choose()
        {
            _panel._editor.Select(Kind);
            _panel._actions.Changed();
        }

        internal void Relabel()
        {
            var name = KindLabel(Kind);
            var argument = new Dictionary<string, object?> { ["kind"] = name };
            CompanionParts.SetText(_name, name);
            CompanionParts.SetText(_startText, AppStrings.Get("web.markers.panel.setStart", fallback: "Set start"));
            CompanionParts.SetText(_endText, AppStrings.Get("web.markers.panel.setEnd", fallback: "Set end"));
            AutomationProperties.SetName(_start, _startText.Text);
            AutomationProperties.SetName(_end, _endText.Text);
            AutomationProperties.SetName(_reset, AppStrings.Get("web.markers.panel.resetLabel", argument, $"Reset {name} marker"));
            ToolTipService.SetToolTip(_reset, AppStrings.Get("web.markers.panel.resetTitle", fallback: "Reset to saved"));
            AutomationProperties.SetName(_clear, AppStrings.Get("web.markers.panel.clearLabel", argument, $"Clear {name} marker"));
            ToolTipService.SetToolTip(_clear, AppStrings.Get("web.markers.panel.clearTitle", fallback: "Remove marker until manually set again"));
        }

        internal void Apply()
        {
            var editor = _panel._editor;
            var active = editor.ActiveKind == Kind;
            if (_active != active)
            {
                _active = active;
                Box.Background = active ? White(.06) : PlaybackMenuStyle.Clear;
                Box.BorderBrush = active ? White(.1) : PlaybackMenuStyle.Clear;
                Box.Padding = active ? new Thickness(9, 7, 9, 7) : new Thickness(9, 3, 9, 3);
                _ring.Opacity = active ? 1 : 0;
                _dot.Width = _dot.Height = active ? 10 : 8;
                _dot.Opacity = active ? 1 : .5;
                _name.Foreground = active ? White(1) : White(.7);
                CompanionParts.Show(_tools, active);
                Select.ChangeSelection(active);
            }
            var set = editor[Kind];
            var (from, to) = set is { } range ? (PlayerService.FormatTime(range.Start), PlayerService.FormatTime(range.End)) : ("", "");
            var text = set == null ? AppStrings.Get("web.markers.panel.notSet", fallback: "Not set")
                : AppStrings.Get("web.markers.panel.range", new Dictionary<string, object?> { ["start"] = from, ["end"] = to }, $"{from} – {to}");
            CompanionParts.SetText(_range, text);
            if (_set != (set != null))
            {
                _set = set != null;
                _range.Foreground = set != null ? White(.75) : White(.35);
            }
            var spoken = _name.Text + ", " + text;
            if (AutomationProperties.GetName(Select) != spoken) AutomationProperties.SetName(Select, spoken);
            Enable(_reset, editor.IsKindDirty(Kind), .25);
            Enable(_clear, set != null, .25);
        }
    }

    public override void Dispose()
    {
        _frame.SizeChanged -= OnFrameSizeChanged;
        base.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
}
