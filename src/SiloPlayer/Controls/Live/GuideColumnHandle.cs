using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Services.Tv;
using Windows.System;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The handle on the channel column's edge, over the ruler (WebUI <c>GuideColumnResizer.tsx</c>). A drag moves the column and is
/// remembered where it ends; Left and Right step it, Home and End go to its limits, and Enter or a double click puts it back.
/// </summary>
internal sealed class GuideColumnHandle : UserControl
{
    private readonly GuideGridView _grid;
    private readonly Border _line = new() { Width = 2, CornerRadius = new(1), Margin = new(0, 6, 0, 6), HorizontalAlignment = HorizontalAlignment.Center, Background = LiveUi.Resource("BorderBrush") };
    private (uint Pointer, double FromX, int FromWidth, int To)? _drag;
    private bool _over;

    internal GuideColumnHandle(GuideGridView grid)
    {
        _grid = grid;
        (Width, Height, HorizontalAlignment, VerticalAlignment) = (16, GuideLayout.RulerHeight, HorizontalAlignment.Left, VerticalAlignment.Top);
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        CornerRadius = new(4);
        Content = new Grid { Background = LiveUi.Clear, Children = { _line } };
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerEntered += (_, _) => { _over = true; Paint(); };
        PointerExited += (_, _) => { _over = false; Paint(); };
        GotFocus += (_, _) => Paint();
        LostFocus += (_, _) => Paint();
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += (_, args) => LetGo(args, keep: true);
        PointerCanceled += (_, args) => LetGo(args, keep: false);
        PointerCaptureLost += (_, args) => LetGo(args, keep: false);
        DoubleTapped += (_, args) =>
        {
            args.Handled = true;
            _grid.KeepColumn(null);
        };
        KeyDown += OnKey;
        Loaded += (_, _) => this.Named(LiveStrings.Get("web.tv.guide.resizeChannels", "Resize the channel column"));
    }

    internal void Place(double column, bool shown)
    {
        this.Show(shown);
        // Inside the grid's one pixel frame.
        if (Margin.Left != column + 1 - 8) Margin = new(column + 1 - 8, 1, 0, 0);
        var hint = LiveStrings.Get("web.tv.guide.resizeChannelsHint", "Drag to resize the channel column, or use the Left and Right arrow keys. Double-click or press Enter to reset.");
        if (ToolTipService.GetToolTip(this) as string != hint) ToolTipService.SetToolTip(this, hint);
    }

    private void Paint() => _line.Background = LiveUi.Resource(_over || _drag != null || FocusState == FocusState.Keyboard ? "AccentBrush" : "BorderBrush");

    // Measured in the grid: the handle moves with the column.
    private double XOf(PointerRoutedEventArgs args) => args.GetCurrentPoint(_grid).Position.X;

    private void OnPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_drag != null || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        args.Handled = true;
        if (!CapturePointer(args.Pointer)) return;
        _drag = (args.Pointer.PointerId, XOf(args), _grid.ColumnWidth, _grid.ColumnWidth);
        Paint();
    }

    private void OnMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_drag is not { } drag || drag.Pointer != args.Pointer.PointerId) return;
        args.Handled = true;
        var to = GuideColumn.Clamp(drag.FromWidth + XOf(args) - drag.FromX, _grid.ColumnMax);
        if (to == drag.To) return;
        _drag = drag with { To = to };
        _grid.DragColumn(to);
    }

    /// <summary>The drag is over: by a release, which keeps the width, or by anything else, which does not.</summary>
    private void LetGo(PointerRoutedEventArgs args, bool keep)
    {
        if (_drag is not { } drag || drag.Pointer != args.Pointer.PointerId) return;
        args.Handled = true;
        _drag = null;
        ReleasePointerCapture(args.Pointer);
        Paint();
        if (keep && drag.To != drag.FromWidth) _grid.KeepColumn(drag.To);
        else _grid.DragColumn(null);
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        // Not while a pointer holds it: the drag would end on a width the key had already replaced.
        if (_drag != null || args.KeyStatus.IsMenuKeyDown) return;
        var width = _grid.ColumnWidth;
        int? to = args.Key switch
        {
            VirtualKey.Left => GuideColumn.Clamp(width - GuideColumn.Step, _grid.ColumnMax),
            VirtualKey.Right => GuideColumn.Clamp(width + GuideColumn.Step, _grid.ColumnMax),
            VirtualKey.Home => GuideColumn.Min,
            VirtualKey.End => _grid.ColumnMax,
            _ => null,
        };
        if (to == null && args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        _grid.KeepColumn(to);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(GuideColumnHandle owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        private GuideGridView Grid => ((GuideColumnHandle)Owner)._grid;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(GuideColumnHandle);
        protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.Horizontal;
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
        public bool IsReadOnly => false;
        public double LargeChange => GuideColumn.Step * 4;
        public double SmallChange => GuideColumn.Step;
        public double Maximum => Grid.ColumnMax;
        public double Minimum => GuideColumn.Min;
        public double Value => Grid.ColumnWidth;
        public void SetValue(double value) => Grid.KeepColumn(GuideColumn.Clamp(value, Grid.ColumnMax));
    }
}
