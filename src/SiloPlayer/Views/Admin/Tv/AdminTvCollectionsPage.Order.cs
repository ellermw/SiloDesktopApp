using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.System;

namespace SiloPlayer.Views.Admin.Tv;

public sealed partial class AdminTvCollectionsPage
{
    private sealed class CollectionMove(IReadOnlyList<AdminTvCollectionListRow> rows, AdminTvCollectionListRowView[] views, int from, uint? pointer, Point start)
    {
        public readonly IReadOnlyList<AdminTvCollectionListRow> Rows = rows;
        public readonly AdminTvCollectionListRowView[] Views = views;
        public readonly int From = from;
        public readonly uint? Pointer = pointer;
        public readonly Point Start = start;
        public int Over = from;
        public double Y = start.Y;
        public bool Lifted = pointer == null;
        public Dictionary<string, object?> Position => new()
        {
            ["name"] = Rows[From].Name, ["position"] = Over + 1, ["total"] = Rows.Count,
        };
    }

    private CollectionMove? _move;
    private DispatcherTimer? _moveTimer;
    private long _touchPressed;

    internal void WireCollectionGrip(AdminTvCollectionListRowView view)
    {
        var grip = view.Grip;
        grip.KeyDown += (_, args) =>
        {
            if (CollectionKey(view, args.Key)) args.Handled = true;
        };
        grip.LostFocus += (_, _) =>
        {
            if (_move is { Pointer: null } move && move.Views[move.From] == view) EndCollectionMove();
        };
        grip.PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(_scroll);
            if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
            if (!BeginCollectionMove(view, args.Pointer.PointerId, point.Position)) return;
            _touchPressed = args.Pointer.PointerDeviceType == PointerDeviceType.Touch ? Environment.TickCount64 : 0;
            args.Handled = true;
            grip.Focus(FocusState.Pointer);
            if (!grip.CapturePointer(args.Pointer)) EndCollectionMove();
        };
        grip.PointerMoved += (_, args) =>
        {
            if (_move is not { } move || move.Pointer != args.Pointer.PointerId) return;
            var point = args.GetCurrentPoint(_scroll).Position;
            args.Handled = true;
            if (!move.Lifted)
            {
                if (Math.Abs(point.Y - move.Start.Y) + Math.Abs(point.X - move.Start.X) < 5) return;
                if (_touchPressed != 0 && Environment.TickCount64 - _touchPressed < 200)
                {
                    EndCollectionMove();
                    return;
                }
                view.Opacity = .65;
                move.Lifted = true;
                if (_moveTimer == null)
                {
                    _moveTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
                    _moveTimer.Tick += (_, _) => ScrollCollectionMove();
                }
                _moveTimer.Start();
            }
            move.Y = point.Y;
            FollowCollectionMove(move);
        };
        grip.PointerReleased += (_, args) =>
        {
            if (_move is not { } move || move.Pointer != args.Pointer.PointerId) return;
            args.Handled = true;
            move.Y = args.GetCurrentPoint(_scroll).Position.Y;
            if (move.Lifted) FollowCollectionMove(move);
            EndCollectionMove(drop: true);
        };
        grip.PointerCaptureLost += (_, args) =>
        {
            if (_move?.Pointer == args.Pointer.PointerId) EndCollectionMove();
        };
    }

    private bool BeginCollectionMove(AdminTvCollectionListRowView view, uint? pointer, Point start)
    {
        if (_move != null || _list is not { SavingOrder: false, Creating: null } || _drawnCollectionRows is not { Count: > 1 } rows ||
            !_collections.IsWhole || !view.Grip.IsEnabled) return false;
        var views = _collections.Rows.ToArray();
        int from = Array.IndexOf(views, view);
        if (from < 0 || views.Length != rows.Count || !_list.BeginMove(rows)) return false;
        _move = new(rows, views, from, pointer, start);
        if (pointer == null) view.Opacity = .65;
        return true;
    }

    private void ScrollCollectionMove()
    {
        if (_move is not { } move) return;
        var speed = DashboardDragAutoScroll.EdgeScrollSpeed(move.Y, 0, _scroll.ActualHeight);
        var offset = Math.Clamp(_scroll.VerticalOffset + speed, 0, _scroll.ScrollableHeight);
        if (Math.Abs(offset - _scroll.VerticalOffset) < .5) return;
        _scroll.ChangeView(null, offset, null, disableAnimation: true);
        FollowCollectionMove(move);
    }

    private void FollowCollectionMove(CollectionMove move)
    {
        var y = move.Y - _collections.Root.TransformToVisual(_scroll).TransformPoint(default).Y;
        var lo = 0;
        var hi = move.Views.Length - 1;
        while (lo < hi)
        {
            int middle = (lo + hi) / 2;
            if (y < move.Views[middle + 1].ActualOffset.Y) hi = middle;
            else lo = middle + 1;
        }
        MarkCollectionMove(move, lo);
    }

    private void MarkCollectionMove(CollectionMove move, int over)
    {
        if (move.Over == over) return;
        move.Views[move.Over].Target.Visibility = Visibility.Collapsed;
        move.Over = over;
        var row = move.Views[over];
        row.Target.VerticalAlignment = over < move.From ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        if (over != move.From) row.Target.Visibility = Visibility.Visible;
        if (move.Pointer != null) return;
        row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        Announce(AppStrings.Get("web.common.sortable.over", move.Position, "{name} is now at position {position} of {total}."));
    }

    private bool CollectionKey(AdminTvCollectionListRowView view, VirtualKey key)
    {
        bool take = key is VirtualKey.Space or VirtualKey.Enter;
        if (key == VirtualKey.Escape && _move != null)
        {
            Announce(AppStrings.Get("web.common.sortable.canceled", _move.Position, "Moving {name} was canceled."));
            EndCollectionMove();
            return true;
        }
        if (_move == null)
        {
            if (!take || !BeginCollectionMove(view, null, default)) return false;
            Announce(AppStrings.Get("web.common.sortable.pickedUp", _move!.Position, "Picked up {name}, position {position} of {total}."));
            return true;
        }
        var move = _move;
        if (move.Pointer != null || move.Views[move.From] != view) return false;
        if (take)
        {
            Announce(AppStrings.Get("web.common.sortable.droppedAt", move.Position, "{name} dropped at position {position} of {total}."));
            EndCollectionMove(drop: true);
            return true;
        }
        if (key is not (VirtualKey.Up or VirtualKey.Down)) return false;
        MarkCollectionMove(move, Math.Clamp(move.Over + (key == VirtualKey.Up ? -1 : 1), 0, move.Rows.Count - 1));
        return true;
    }

    private void EndCollectionMove(bool drop = false)
    {
        if (_move is not { } move) return;
        _move = null;
        _moveTimer?.Stop();
        move.Views[move.From].Opacity = 1;
        move.Views[move.Over].Target.Visibility = Visibility.Collapsed;
        if (move.Pointer != null) move.Views[move.From].Grip.ReleasePointerCaptures();
        if (_list == null) return;
        if (drop && move.Lifted && move.From != move.Over)
            _ = SaveCollectionMoveAsync(_list, move);
        else _list.CancelMove();
    }

    private async Task SaveCollectionMoveAsync(AdminTvCollectionsController list, CollectionMove move)
    {
        var owner = list.Owner;
        var id = move.Rows[move.From].Id;
        await list.MoveAsync(move.Rows, move.From, move.Over);
        if (move.Pointer != null || !_active || _list != list || owner is not { IsCurrent: true }) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_active || _list != list || !owner.IsCurrent || _move != null || list.Creating != null || list.SavingOrder) return;
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot);
            if (focused is Control control && control != move.Views[move.From].Grip && control is not Page) return;
            var target = _collections.Rows.FirstOrDefault(row =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(row.Grip) == "TvCollectionMove_" + id);
            target?.Grip.Focus(FocusState.Keyboard);
        });
    }
}
