using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.System;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Picking a place for channels in the list, by the bar over it or a row of it, and dragging rows to one (WebUI <c>PlacingBar.tsx</c>,
/// <c>ArrangeList.tsx</c>). A drop only asks: no row moves before the numbers are saved.
/// </summary>
public sealed partial class AdminTvChannelsPage
{
    private readonly Border _placingBar = new() { VerticalAlignment = VerticalAlignment.Top, Padding = new(16, 12, 16, 12), BorderThickness = new(1), CornerRadius = new(AdminTvChannelsUi.Radius2Xl), Visibility = Visibility.Collapsed };
    /// <summary>The bar's place in the page. The bar itself stands over the list and stays at the top once its place is scrolled past.</summary>
    private readonly Border _placingSpace = new() { Visibility = Visibility.Collapsed };
    private readonly TranslateTransform _placingAt = new();
    private readonly Grid _placingRow = new() { ColumnSpacing = 16 };
    private readonly TextBlock _placingTitle = AdminTvChannelsUi.Text("", wrap: false);
    private readonly StackPanel _placingForm = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private TextBox _placingNumber = null!;
    private Button _placingShow = null!, _placingCancel = null!;
    private AdminTvNumberingRequest? _placingShown;

    private readonly Canvas _dragLayer = new() { IsHitTestVisible = false };
    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private Drag? _drag;

    private void BuildPlacing()
    {
        _placingTitle.FontWeight = FontWeights.SemiBold;
        _placingTitle.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AdminTvChannelsUi.Named(_placingTitle, "TvChannelsPlacingTitle");
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _placingTitle, AdminTvChannelsUi.Text(Text.T("channels.arrange.pick"), 12, muted: true) } };
        _placingNumber = LogsNativeUi.Input("", "TvChannelsAtNumber", 96);
        _placingNumber.MaxLength = 8;
        _placingNumber.BorderBrush = Ui.Brush("InputBorderBrush");
        _placingNumber.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } };
        AutomationProperties.SetName(_placingNumber, Text.T("channels.arrange.atNumber"));
        _placingNumber.BeforeTextChanging += (_, args) => args.Cancel = args.NewText.Any(letter => !char.IsAsciiDigit(letter));
        _placingNumber.TextChanged += (_, _) => _placingShow.IsEnabled = AdminTvChannelNumbers.ParseTyped(_placingNumber.Text) != null;
        _placingNumber.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            ShowAtNumber();
        };
        _placingShow = AdminTvChannelsUi.Action(Text.T("channels.arrange.show"), "TvChannelsPlacePreview", height: 36);
        _placingShow.IsEnabled = false;
        _placingShow.Click += (_, _) => ShowAtNumber();
        _placingCancel = AdminTvChannelsUi.Action(Text.T("common.cancel"), "TvChannelsPlacingCancel", style: "GhostButtonStyle", height: 36);
        _placingCancel.Click += (_, _) => _controller?.StopPlacing();
        _placingForm.Children.Add(AdminTvChannelsUi.Decorative(AdminTvChannelsUi.Text(Text.T("channels.arrange.atNumber"), wrap: false)));
        _placingForm.Children.Add(_placingNumber);
        _placingForm.Children.Add(_placingShow);
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _placingRow.ColumnDefinitions.Add(new() { Width = width });
        _placingRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _placingRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _placingRow.Children.Add(texts);
        _placingRow.Children.Add(_placingForm);
        Grid.SetColumn(_placingCancel, 2);
        _placingRow.Children.Add(_placingCancel);
        _placingBar.Child = _placingRow;
        // Opaque: nothing blurs what goes under it here, as the WebUI does.
        _placingBar.Background = Ui.Solid(Ui.ColorOf("CardBackgroundBrush", Ui.Surface));
        _placingBar.BorderBrush = Ui.Solid(Ui.Primary, .40);
        _placingBar.RenderTransform = _placingAt;
        AdminTvChannelsUi.Named(_placingBar, "TvChannelsPlacingBar");
        _placingBar.SizeChanged += (_, args) => { _placingSpace.Height = args.NewSize.Height; PlacePlacingBar(); };
        LayOutPlacing(1200);
        _dragScroll.Tick += (_, _) => ScrollDrag();
    }

    private void LayOutPlacing(double width)
    {
        // Under 640 px the number goes under the text.
        var beside = width >= 640;
        _placingRow.RowSpacing = beside ? 0 : 12;
        Grid.SetRow(_placingForm, beside ? 0 : 1);
        Grid.SetColumn(_placingForm, beside ? 1 : 0);
        Grid.SetColumnSpan(_placingForm, beside ? 1 : 3);
    }

    private void DrawPlacing(AdminTvChannelsController controller)
    {
        var placing = controller.Placing;
        AdminTvChannelsUi.Show(_placingSpace, placing != null);
        AdminTvChannelsUi.Show(_placingBar, placing != null);
        if (placing == null) { _placingShown = null; return; }
        AdminTvChannelsUi.SetText(_placingTitle, controller.PlacingTitle);
        AutomationProperties.SetName(_placingBar, controller.PlacingTitle);
        if (ReferenceEquals(_placingShown, placing)) return;
        _placingShown = placing;
        _placingNumber.Text = "";
        // The button that started this is gone: the keyboard goes on with the number.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            PlacePlacingBar();
            if (_active && ReferenceEquals(_placingShown, placing) && _dialog == null) _placingNumber.Focus(FocusState.Programmatic);
        });
    }

    private void ShowAtNumber()
    {
        if (AdminTvChannelNumbers.ParseTyped(_placingNumber.Text) is { } number) _controller?.PlaceAt(number);
    }

    /// <summary>Keeps the bar at its place in the page, and at the top of the window once that is scrolled past.</summary>
    private void PlacePlacingBar()
    {
        if (_placingBar.Visibility != Visibility.Visible || !_placingSpace.IsLoaded) return;
        // The page's column has the shell's margins; the bar stands on the same one.
        if (_placingBar.Margin != _body.Margin) _placingBar.Margin = _body.Margin;
        if (_placingBar.MaxWidth != _body.MaxWidth) _placingBar.MaxWidth = _body.MaxWidth;
        var place = _placingSpace.TransformToVisual(_body).TransformPoint(new Point(0, 0)).Y;
        _placingAt.Y = Math.Max(0, Math.Round(place - _scroll.VerticalOffset));
    }

    // --- Dragging ----------------------------------------------------------------------------

    /// <summary>A row on its way to another place, by the pointer or by the keyboard.</summary>
    private sealed class Drag
    {
        public required AdminTvListChannel Channel { get; init; }
        public required IReadOnlyList<AdminTvListChannel> Rows { get; init; }
        /// <summary>All that is ticked goes with it.</summary>
        public required bool Together { get; init; }
        public required int From { get; init; }
        public int Over { get; set; }
        public bool Keyboard { get; init; }
        /// <summary>Where the pointer was pressed, over the scrolling page.</summary>
        public Point Pressed { get; init; }
        public Point Pointer { get; set; }
        /// <summary>It has gone far enough to be a drag and not a press.</summary>
        public bool Moving { get; set; }
        /// <summary>The top and the bottom of every row, in the table; read once, since no row moves meanwhile.</summary>
        public (double Top, double Bottom)[] Places { get; set; } = [];
        /// <summary>The table's place in the page.</summary>
        public double Table { get; set; }
        public Border? Card { get; set; }
        public TranslateTransform At { get; } = new();
    }

    private Drag? StartDrag(AdminTvChannelRow row, bool keyboard, Point pressed)
    {
        if (_controller is not { Settled: true, Working: false, Arranging: true, Placing: null } controller || !row.Grip.IsEnabled) return null;
        // The controller can settle before the low-priority row batches have been laid out.
        if (!IsDrawn || _rows.Count < controller.Rows.Count || _rows.Take(controller.Rows.Count).Any(view =>
            !view.IsLoaded || view.Visibility != Visibility.Visible || view.ActualHeight <= 0)) return null;
        var from = _rows.IndexOf(row);
        if (from < 0 || from >= controller.Rows.Count) return null;
        return new Drag
        {
            Channel = controller.Rows[from], Rows = controller.Rows, Together = controller.DragsTogether(controller.Rows[from]), From = from, Over = from,
            Keyboard = keyboard, Pressed = pressed, Pointer = pressed,
        };
    }

    /// <summary>The row is off the ground: it fades where it was, and the news from the server waits.</summary>
    private void LiftDrag(Drag drag)
    {
        drag.Moving = true;
        drag.Table = _table.TransformToVisual(_body).TransformPoint(new Point(0, 0)).Y;
        drag.Places = [.. _rows.Take(drag.Rows.Count).Select(row => ((double)row.ActualOffset.Y, row.ActualOffset.Y + row.ActualHeight))];
        HoldNews();
        OnChanged(AdminTvListChange.Rows);
    }

    private void PressGrip(AdminTvChannelRow row, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_scroll);
        if (_drag != null || args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        args.Handled = true;
        row.Grip.Focus(FocusState.Pointer);
        if (StartDrag(row, false, point.Position) is not { } drag || !row.Grip.CapturePointer(args.Pointer)) return;
        _drag = drag;
    }

    private void MoveGrip(PointerRoutedEventArgs args)
    {
        if (_drag is not { Keyboard: false } drag) return;
        args.Handled = true;
        drag.Pointer = args.GetCurrentPoint(_scroll).Position;
        if (!drag.Moving)
        {
            if (Math.Abs(drag.Pointer.X - drag.Pressed.X) + Math.Abs(drag.Pointer.Y - drag.Pressed.Y) < 5) return;
            LiftDrag(drag);
            drag.Card = DragCard(drag);
            _dragLayer.Children.Add(drag.Card);
            _dragScroll.Start();
        }
        FollowPointer(drag);
    }

    /// <summary>The card goes with the pointer, and the row it is over is found from the places read at the start: no layout runs for a move.</summary>
    private void FollowPointer(Drag drag)
    {
        (drag.At.X, drag.At.Y) = (drag.Pointer.X + 12, drag.Pointer.Y + 12);
        var y = drag.Pointer.Y + _scroll.VerticalOffset - drag.Table;
        var nearest = drag.From;
        var distance = double.MaxValue;
        for (var at = 0; at < drag.Places.Length; at++)
        {
            var away = Math.Abs((drag.Places[at].Top + drag.Places[at].Bottom) / 2 - y);
            if (away >= distance) continue;
            (nearest, distance) = (at, away);
        }
        MarkDrop(drag, nearest);
    }

    private void MarkDrop(Drag drag, int over)
    {
        if (over < 0 || over >= drag.Places.Length) return;
        drag.Over = over;
        // Past the row it lands on, in the direction it goes.
        _table.ShowDrop(over == drag.From ? null : over > drag.From ? drag.Places[over].Bottom : drag.Places[over].Top);
    }

    private void ScrollDrag()
    {
        if (_drag is not { Moving: true, Keyboard: false } drag) { _dragScroll.Stop(); return; }
        var speed = DashboardDragAutoScroll.EdgeScrollSpeed(drag.Pointer.Y, 0, _scroll.ActualHeight);
        if (speed == 0) return;
        var target = Math.Clamp(_scroll.VerticalOffset + speed, 0, _scroll.ScrollableHeight);
        if (Math.Abs(target - _scroll.VerticalOffset) < .5) return;
        _scroll.ChangeView(null, target, null, disableAnimation: true);
        FollowPointer(drag);
    }

    private void ReleaseGrip(PointerRoutedEventArgs args)
    {
        if (_drag is not { Keyboard: false } drag) return;
        args.Handled = true;
        if (drag.Moving) FollowPointer(drag);
        LetGo(drag);
    }

    private void LetGo(Drag drag)
    {
        var moved = drag.Moving;
        EndDrag();
        if (moved && _controller is { } controller && ReferenceEquals(controller.Rows, drag.Rows)) _ = controller.DropAsync(drag.From, drag.Over);
    }

    private void CancelDrag(bool announce = false)
    {
        if (_drag is not { } drag) return;
        EndDrag();
        if (announce) Announce(AppStrings.Get("web.common.sortable.canceled", Named(drag), "Moving {name} was canceled."));
    }

    private void EndDrag()
    {
        if (_drag is not { } drag) return;
        _drag = null;
        _dragScroll.Stop();
        if (drag.Card != null) _dragLayer.Children.Remove(drag.Card);
        if (drag is { Keyboard: false, Moving: true } && drag.Over != drag.From) _rows[drag.From].LeaveHover();
        _table.ShowDrop(null);
        HoldNews();
        OnChanged(AdminTvListChange.Rows);
    }

    /// <summary>What is dragged, small: its number, its tile, its name and how many go together.</summary>
    private Border DragCard(Drag drag)
    {
        var tile = new AdminTvChannelTile(28, 28, AdminTvChannelsUi.RadiusMd, 10, () => _logos);
        tile.Show(drag.Channel);
        var number = AdminTvChannelTable.NumberText();
        number.Text = string.IsNullOrEmpty(drag.Channel.Number) ? Text.None : drag.Channel.Number;
        var name = AdminTvChannelsUi.Text(drag.Channel.Name, wrap: false, medium: true);
        name.MaxWidth = 280;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { number, tile, name } };
        if (drag.Together) row.Children.Add(AdminTvChannelsUi.Badge(AdminTvChannelsUi.Text(Text.Number(_controller!.ChosenCount), 12), "default"));
        return AdminTvChannelsUi.Decorative(new Border
        {
            Child = row, Padding = new(12, 8, 12, 8), CornerRadius = new(AdminTvChannelsUi.RadiusXl), BorderThickness = new(1),
            BorderBrush = Ui.Solid(Ui.Primary, .5), Background = Ui.Brush("SurfaceRaisedBrush"), RenderTransform = drag.At,
        });
    }

    private void PressGripKey(AdminTvChannelRow row, KeyRoutedEventArgs args)
    {
        var take = args.Key is VirtualKey.Space or VirtualKey.Enter;
        if (_drag is not { Keyboard: true } drag)
        {
            if (!take || _drag != null || StartDrag(row, true, default) is not { } started) return;
            args.Handled = true;
            _drag = started;
            LiftDrag(started);
            Announce(AppStrings.Get("web.common.sortable.pickedUp", Placed(started), "Picked up {name}, position {position} of {total}."));
            return;
        }
        if (take)
        {
            args.Handled = true;
            Announce(AppStrings.Get("web.common.sortable.droppedAt", Placed(drag), "{name} dropped at position {position} of {total}."));
            LetGo(drag);
            return;
        }
        if (args.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
        args.Handled = true;
        var over = Math.Clamp(drag.Over + (args.Key == VirtualKey.Up ? -1 : 1), 0, drag.Rows.Count - 1);
        if (over == drag.Over || over >= drag.Places.Length) return;
        MarkDrop(drag, over);
        KeepInView(drag);
        Announce(AppStrings.Get("web.common.sortable.over", Placed(drag), "{name} is now at position {position} of {total}."));
    }

    private void KeepInView(Drag drag)
    {
        if (drag.Over < 0 || drag.Over >= drag.Places.Length) return;
        var (top, bottom) = (drag.Places[drag.Over].Top + drag.Table, drag.Places[drag.Over].Bottom + drag.Table);
        var offset = _scroll.VerticalOffset;
        if (top < offset) _scroll.ChangeView(null, Math.Max(0, top - 16), null, disableAnimation: true);
        else if (bottom > offset + _scroll.ViewportHeight) _scroll.ChangeView(null, bottom - _scroll.ViewportHeight + 16, null, disableAnimation: true);
    }

    private static Dictionary<string, object?> Named(Drag drag) => new() { ["name"] = drag.Channel.Name };
    private static Dictionary<string, object?> Placed(Drag drag) => new() { ["name"] = drag.Channel.Name, ["position"] = drag.Over + 1, ["total"] = drag.Rows.Count };
}
