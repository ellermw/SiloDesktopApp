using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Dragging one of the collection's own channels to another place of the page shown, by its handle: with the pointer, or with Space and the arrow keys. The
/// rows stay where they are until it is let go; a line marks where it would go.
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    private readonly Canvas _dragLayer = new() { IsHitTestVisible = false };
    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly TranslateTransform _dropAt = new();
    private readonly Border _dropLine = new() { Height = 2, CornerRadius = new(1), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
    private bool _dragReady;
    private Drag? _drag;

    private sealed class Drag
    {
        public required AdminTvCollectionRow Row { get; init; }
        public required IReadOnlyList<string> Ids { get; init; }
        /// <summary>The place of the page's first row in the whole list.</summary>
        public required int Start { get; init; }
        public required int From { get; init; }
        public int Over { get; set; }
        public bool Keyboard { get; init; }
        public Point Pressed { get; init; }
        public Point Pointer { get; set; }
        /// <summary>It has gone far enough to be a drag and not a press.</summary>
        public bool Moving { get; set; }
        /// <summary>The top and the bottom of every row in the list; read once, since no row moves meanwhile.</summary>
        public (double Top, double Bottom)[] Places { get; set; } = [];
        /// <summary>The list's place in the page.</summary>
        public double List { get; set; }
        public Border? Card { get; set; }
        public TranslateTransform At { get; } = new();

        /// <summary>The page still shows the channels it started among.</summary>
        public bool IsOf(IReadOnlyList<AdminTvCollectionRow> rows) => Ids.SequenceEqual(rows.Select(row => row.Id), StringComparer.Ordinal);
    }

    private Drag? StartDrag(AdminTvCollectionOwnRow view, bool keyboard, Point pressed)
    {
        if (!_dragReady)
        {
            _dragReady = true;
            _dropLine.RenderTransform = _dropAt;
            _dragScroll.Tick += (_, _) => ScrollDrag();
        }
        if (_editor is not { CanEdit: true } editor || !view.Grip.IsEnabled || !_own.IsWhole || view.Channel is not { } row) return null;
        var views = _own.Rows.ToArray();
        var from = Array.IndexOf(views, view);
        // The rows of a list that was only just drawn have no places yet.
        if (from < 0 || views.Any(one => !one.IsLoaded || one.ActualHeight <= 0)) return null;
        return new Drag
        {
            Row = row, Ids = [.. views.Select(one => one.Channel?.Id ?? "")], Start = editor.Own.Start, From = from, Over = from, Keyboard = keyboard, Pressed = pressed, Pointer = pressed,
        };
    }

    /// <summary>The row is off the ground: it fades where it was, and the news from the server waits.</summary>
    private void LiftDrag(Drag drag)
    {
        drag.Moving = true;
        drag.List = _own.Root.TransformToVisual(_body).TransformPoint(new Point(0, 0)).Y;
        drag.Places = [.. _own.Rows.Select(row => ((double)row.ActualOffset.Y, row.ActualOffset.Y + row.ActualHeight))];
        HoldNews();
        Queue();
    }

    internal void PressGrip(AdminTvCollectionOwnRow view, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_scroll);
        if (_drag != null || args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        args.Handled = true;
        view.Grip.Focus(FocusState.Pointer);
        if (StartDrag(view, false, point.Position) is not { } drag || !view.Grip.CapturePointer(args.Pointer)) return;
        _drag = drag;
    }

    internal void MoveGrip(PointerRoutedEventArgs args)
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
        var y = drag.Pointer.Y + _scroll.VerticalOffset - drag.List;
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
        // Past the row it lands on, in the direction it goes, in the middle of the space between two rows.
        if (over != drag.From) _dropAt.Y = (over > drag.From ? drag.Places[over].Bottom + OwnGap / 2 : drag.Places[over].Top - OwnGap / 2) - 1;
        Kit.Show(_dropLine, over != drag.From);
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

    internal void ReleaseGrip(PointerRoutedEventArgs args)
    {
        if (_drag is not { Keyboard: false } drag) return;
        args.Handled = true;
        if (drag.Moving) FollowPointer(drag);
        LetGo(drag);
    }

    /// <summary>The pointer was taken from the handle, or the keyboard went elsewhere: only what was dragged by it ends.</summary>
    internal void LoseGrip(AdminTvCollectionOwnRow view, bool byKeyboard)
    {
        if (_drag is { } drag && drag.Keyboard == byKeyboard && view.Channel?.Id == drag.Row.Id) CancelDrag();
    }

    private void LetGo(Drag drag)
    {
        var moved = drag.Moving && drag.Over != drag.From;
        EndDrag();
        if (!moved || _editor is not { } editor) return;
        editor.MoveChannel(drag.Start + drag.From, drag.Start + drag.Over, turns: false);
        // The handle that has the keyboard is another channel's now.
        AfterDraw(() => _own.Rows.ElementAtOrDefault(drag.Over)?.Grip.Focus(drag.Keyboard ? FocusState.Keyboard : FocusState.Programmatic));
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
        Kit.Show(_dropLine, false);
        HoldNews();
        Queue();
    }

    /// <summary>What is dragged, small: its number, its tile and its name.</summary>
    private Border DragCard(Drag drag)
    {
        var tile = new AdminTvChannelTile(28, 28, Kit.RadiusMd, 10, () => _logos);
        if (drag.Row.Channel is { } channel) tile.Show(channel);
        else Kit.Show(tile, false);
        var name = Kit.Text(drag.Row.Name, wrap: false, medium: true);
        name.MaxWidth = 280;
        return Kit.Decorative(new Border
        {
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { Kit.Text(drag.Row.Number, 12, muted: true, wrap: false), tile, name } },
            Padding = new(12, 8, 12, 8), CornerRadius = new(Kit.RadiusXl), BorderThickness = new(1), BorderBrush = Ui.Solid(Ui.Primary, .5),
            Background = Ui.Brush("SurfaceRaisedBrush"), RenderTransform = drag.At,
        });
    }

    internal void PressGripKey(AdminTvCollectionOwnRow view, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape && _drag != null)
        {
            args.Handled = true;
            CancelDrag(announce: true);
            return;
        }
        var take = args.Key is VirtualKey.Space or VirtualKey.Enter;
        if (_drag is not { Keyboard: true } drag)
        {
            if (!take || _drag != null || StartDrag(view, true, default) is not { } started) return;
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
        var over = Math.Clamp(drag.Over + (args.Key == VirtualKey.Up ? -1 : 1), 0, drag.Ids.Count - 1);
        if (over == drag.Over || over >= drag.Places.Length) return;
        MarkDrop(drag, over);
        KeepInView(drag);
        Announce(AppStrings.Get("web.common.sortable.over", Placed(drag), "{name} is now at position {position} of {total}."));
    }

    private void KeepInView(Drag drag)
    {
        var (top, bottom) = (drag.Places[drag.Over].Top + drag.List, drag.Places[drag.Over].Bottom + drag.List);
        // The preview at the top and the bar at the foot stand over the page.
        var over = Pins ? _preview.Root.ActualHeight + 2 * PinAt : 16;
        const double under = 80;
        var offset = _scroll.VerticalOffset;
        if (top - over < offset) _scroll.ChangeView(null, Math.Max(0, top - over), null, disableAnimation: true);
        else if (bottom + under > offset + _scroll.ViewportHeight) _scroll.ChangeView(null, bottom + under - _scroll.ViewportHeight, null, disableAnimation: true);
    }

    private static Dictionary<string, object?> Named(Drag drag) => new() { ["name"] = drag.Row.Name };
    private Dictionary<string, object?> Placed(Drag drag) => new()
    {
        ["name"] = drag.Row.Name, ["position"] = drag.Start + drag.Over + 1, ["total"] = _editor?.Contents.ChannelIds.Count ?? drag.Ids.Count,
    };
}
