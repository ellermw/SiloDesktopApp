using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using Windows.Foundation;
using Windows.System;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private readonly Canvas _dragLayer = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private bool _coarsePointer;
    private event Action<bool>? ArrangerPointerModeChanged;

    private void RegisterArrangerPointerMode()
    {
        void Update(object sender, PointerRoutedEventArgs args)
        {
            var coarse = args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch;
            if (_coarsePointer == coarse) return;
            _coarsePointer = coarse;
            ArrangerPointerModeChanged?.Invoke(coarse);
        }
        PointerEntered += Update;
        AddHandler(PointerMovedEvent, new PointerEventHandler(Update), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler(Update), true);
    }

    private sealed partial class SeasonArranger
    {
        private Drag? _drag;
        private ScrollViewer? _seasonScroll;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragScrollTimer;

        private sealed class Drag(string key, bool season, Pointer? pointer, Point origin)
        {
            internal readonly string Key = key;
            internal readonly bool Season = season;
            internal readonly Pointer? Pointer = pointer;
            internal readonly Point Origin = origin;
            internal Point Position = origin;
            internal bool Started = pointer == null;
            internal DropTarget? Target;
            internal Border? Preview;
        }

        private sealed record DropTarget(string Key, bool Season, FrameworkElement Row);

        private sealed class GripButton(Func<Button, PointerRoutedEventArgs, bool> begin) : Button
        {
            protected override void OnPointerPressed(PointerRoutedEventArgs args)
            {
                if (begin(this, args)) args.Handled = true;
                else base.OnPointerPressed(args);
            }
        }

        private static string GripId(string key, bool season) => "arranger-drag-" + (season ? "season-" : "episode-") + key;

        private Button DragHandle(string key, string label, bool season)
        {
            var name = A("drag", ("name", label));
            var handle = new GripButton((button, args) => BeginPointerDrag(button, key, season, args))
            {
                Style = (Style)Application.Current.Resources["GhostButtonStyle"],
                Content = WebUiIcon.Create("grip-vertical", 16, Brush("SecondaryTextBrush")),
                Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !_busy,
            };
            SetPointerSizing(handle, coarse => handle.Width = handle.Height = handle.MinWidth = handle.MinHeight =
                coarse ? 44 : season ? 24 : 20);
            AutomationProperties.SetName(handle, name);
            AutomationProperties.SetAutomationId(handle, GripId(key, season));
            ToolTipService.SetToolTip(handle, name);
            if (season) _focusTargets[GripId(key, true)] = handle;
            handle.PreviewKeyDown += (_, args) => DragKey(handle, key, season, args);
            return handle;
        }

        private void SetPointerSizing(FrameworkElement element, Action<bool> update)
        {
            update(_owner._coarsePointer);
            element.Loaded += (_, _) =>
            {
                _owner.ArrangerPointerModeChanged -= update;
                _owner.ArrangerPointerModeChanged += update;
                update(_owner._coarsePointer);
            };
            element.Unloaded += (_, _) =>
            {
                // The dialog re-seats its content after the first layout. When the arrangement arrived
                // before that, WinUI reports these rows unloaded only once they are loaded again.
                if (!element.IsLoaded) _owner.ArrangerPointerModeChanged -= update;
            };
        }

        private bool BeginPointerDrag(Button handle, string key, bool season, PointerRoutedEventArgs args)
        {
            if (_busy || _drag != null) return false;
            var pointer = args.GetCurrentPoint(_owner._root);
            // A mouse reports IsInContact for any button. Start only on its primary button.
            var primary = args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                ? pointer.Properties.IsLeftButtonPressed : pointer.IsInContact;
            if (!primary || !CapturePointer(args.Pointer)) return false;
            // Keep capture on the arranger when scrolling recycles the source grip.
            _drag = new(key, season, args.Pointer, pointer.Position);
            handle.Focus(FocusState.Pointer);
            return true;
        }

        private void RegisterDragEvents()
        {
            AddHandler(PointerMovedEvent, new PointerEventHandler((_, args) =>
            {
                if (_drag is not { } drag || drag.Pointer?.PointerId != args.Pointer.PointerId) return;
                var point = args.GetCurrentPoint(_owner._root).Position;
                drag.Position = point;
                if (!drag.Started && Math.Abs(point.X - drag.Origin.X) + Math.Abs(point.Y - drag.Origin.Y) < 5) return;
                if (!drag.Started)
                {
                    drag.Started = true;
                    PaintDragRows(drag);
                    ShowDragPreview(drag);
                    StartDragScroll();
                }
                UpdatePointerDrag(drag);
                args.Handled = true;
            }), true);
            AddHandler(PointerReleasedEvent, new PointerEventHandler((_, args) =>
            {
                if (_drag is not { } drag || drag.Pointer?.PointerId != args.Pointer.PointerId) return;
                args.Handled = true;
                drag.Position = args.GetCurrentPoint(_owner._root).Position;
                if (drag.Started) UpdatePointerDrag(drag);
                FinishDrag(drag, apply: drag.Started);
            }), true);
            PointerCanceled += (_, args) =>
            {
                if (_drag?.Pointer?.PointerId == args.Pointer.PointerId) CancelDrag();
            };
            PointerCaptureLost += (_, args) =>
            {
                if (_drag?.Pointer?.PointerId == args.Pointer.PointerId) CancelDrag();
            };
        }

        private void DragKey(Button handle, string key, bool season, KeyRoutedEventArgs args)
        {
            if (_busy || _drag?.Pointer != null) return;
            if (args.Key is VirtualKey.Space or VirtualKey.Enter)
            {
                args.Handled = true;
                if (_drag is { } active) { FinishDrag(active, apply: true); return; }
                var drag = _drag = new(key, season, null, new());
                drag.Position = handle.TransformToVisual(_owner._root)
                    .TransformPoint(new Point(handle.ActualWidth, handle.ActualHeight / 2));
                PaintDragRows(drag);
                ShowDragPreview(drag);
                PositionPreview(drag);
                return;
            }
            if (_drag is not { } current || args.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
            args.Handled = true;
            var keys = current.Season ? _model.Seasons.Select(entry => entry.Id).ToList() : _model.ActiveEpisodes.ToList();
            var index = keys.IndexOf(current.Target?.Key ?? current.Key);
            if (index < 0) return;
            var next = Math.Clamp(index + (args.Key == VirtualKey.Up ? -1 : 1), 0, keys.Count - 1);
            var row = current.Season ? _seasonCards.GetValueOrDefault(keys[next]) : RealizeEpisodeRow(next);
            if (row == null) return;
            SetDropTarget(current, new(keys[next], current.Season, row));
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        }

        private void UpdatePointerDrag(Drag drag)
        {
            var position = drag.Position;
            DropTarget? target = null;
            var seasons = _seasonScroll ?? _owner._scroll;
            foreach (var (key, row) in _seasonCards)
                if ((!drag.Season || key != ArrangeSeasons.Specials) && ContainsPoint(row, position, seasons))
                { target = new(key, true, row); break; }
            if (!drag.Season && target == null && _rows != null)
            {
                var viewport = _episodeScroll ?? _owner._scroll;
                if (ContainsPoint(viewport, position))
                    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(_rows); index++)
                        if (VisualTreeHelper.GetChild(_rows, index) is ContentControl { Content: Grid { Tag: string key } row } &&
                            ContainsPoint(row, position, viewport))
                        {
                            target = new(key, false, row);
                            break;
                        }
            }
            if (target != null && (target.Key == drag.Key || !drag.Season && target.Season && target.Key == _model.Active))
                target = null;
            SetDropTarget(drag, target);
            PositionPreview(drag);
        }

        private bool ContainsPoint(FrameworkElement element, Point point, ScrollViewer? viewport = null) =>
            element.IsLoaded && element.ActualWidth > 0 && Bounds(element).Contains(point)
            && (viewport == null || ContainsPoint(viewport, point));

        private Rect Bounds(FrameworkElement element) => element.TransformToVisual(_owner._root)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

        private void SetDropTarget(Drag drag, DropTarget? target)
        {
            if (target == drag.Target) return;
            var before = drag.Target;
            drag.Target = target;
            Paint(before);
            Paint(target);
            void Paint(DropTarget? item)
            {
                if (item?.Row is not Grid row) return;
                if (item.Season)
                {
                    PaintSeasonCard(item.Key, row);
                    if (drag.Season && ReferenceEquals(target?.Row, row))
                        row.Background = Tinted("PrimaryTextBrush", .15);
                }
                else PaintEpisodeSelection(row, _model.Selected.Contains(item.Key));
            }
        }

        private void PaintDragRows(Drag drag)
        {
            foreach (var (key, card) in _seasonCards) PaintSeasonCard(key, card);
            if (!drag.Season && _rows != null)
                foreach (var row in EditorDialogPresentation.Descendants<Grid>(_rows))
                    if (Equals(row.Tag, drag.Key)) PaintEpisodeSelection(row, _model.Selected.Contains(drag.Key));
        }

        private void ShowDragPreview(Drag drag)
        {
            if (drag.Season) return;
            var count = _model.Selected.Contains(drag.Key) ? _model.Selected.Count : 1;
            var label = count > 1 ? A("dragMany", ("count", count))
                : EpisodeLabels.Name(_model.Episode(drag.Key).ProviderEpisode, _model.Episode(drag.Key).Title);
            var preview = drag.Preview = new Border
            {
                Child = ArtworkLine(WebUiIcon.Create("grip-vertical", 16, Brush("SecondaryTextBrush")), 8, _owner.Text(label, 13, bold: true)),
                Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(8), MaxWidth = 240,
                Background = Brush("SurfaceRaisedBrush"), BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1),
            };
            AutomationProperties.SetAutomationId(preview, "arranger-drag-preview");
            _owner._dragLayer.Children.Add(preview);
            _owner._dragLayer.Visibility = Visibility.Visible;
            preview.Measure(new Size(240, double.PositiveInfinity));
        }

        private void PositionPreview(Drag drag)
        {
            if (drag.Preview is not { } preview) return;
            Canvas.SetLeft(preview, PreviewOffset(drag.Position.X, preview.DesiredSize.Width, _owner._root.ActualWidth));
            Canvas.SetTop(preview, PreviewOffset(drag.Position.Y, preview.DesiredSize.Height, _owner._root.ActualHeight));
        }

        private static double PreviewOffset(double position, double size, double extent) =>
            Math.Clamp(position + 14 + size <= extent ? position + 14 : position - size - 14, 0, Math.Max(0, extent - size));

        private void StartDragScroll()
        {
            _dragScrollTimer ??= DispatcherQueue.CreateTimer();
            _dragScrollTimer.Interval = TimeSpan.FromMilliseconds(25);
            _dragScrollTimer.Tick -= ScrollDrag;
            _dragScrollTimer.Tick += ScrollDrag;
            _dragScrollTimer.Start();
        }

        private void ScrollDrag(Microsoft.UI.Dispatching.DispatcherQueueTimer timer, object args)
        {
            if (_drag is not { Started: true, Pointer: not null } drag) return;
            var point = drag.Position;
            var viewport = _owner._narrow ? _owner._scroll :
                _seasonScroll != null && ContainsPoint(_seasonScroll, point) ? _seasonScroll : _episodeScroll;
            if (viewport is not { ScrollableHeight: > 0 } || !ContainsPoint(viewport, point)) return;
            var bounds = Bounds(viewport);
            const double edge = 36;
            var delta = point.Y < bounds.Top + edge ? -22 : point.Y > bounds.Bottom - edge ? 22 : 0;
            var next = Math.Clamp(viewport.VerticalOffset + delta, 0, viewport.ScrollableHeight);
            if (Math.Abs(next - viewport.VerticalOffset) > .1)
                viewport.ChangeView(null, next, null, disableAnimation: true);
            UpdatePointerDrag(drag);
        }

        internal bool CancelDrag()
        {
            if (_drag is not { } drag) return false;
            FinishDrag(drag, apply: false);
            return true;
        }

        private void FinishDrag(Drag drag, bool apply)
        {
            var target = drag.Target;
            _drag = null;
            _dragScrollTimer?.Stop();
            SetDropTarget(drag, null);
            PaintDragRows(drag);
            _owner._dragLayer.Children.Clear();
            _owner._dragLayer.Visibility = Visibility.Collapsed;
            if (drag.Pointer != null) ReleasePointerCapture(drag.Pointer);
            if (!apply || target == null || _busy) return;
            if (drag.Season)
            {
                if (_model.ReorderSeason(drag.Key, target.Key)) Draw(GripId(drag.Key, true));
            }
            else if (target.Season)
            {
                if (_model.DropEpisodeOnSeason(drag.Key, target.Key) is not { } moved) return;
                AdminSettingsUi.UpdateLiveText(_live, A("moved", ("count", moved.Count), ("season", _model.Label(moved.Target))));
                Draw(SeasonId(_model.Active));
            }
            else if (_model.ReorderEpisode(drag.Key, target.Key))
            {
                Draw();
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () => RevealEpisodeGrip(drag.Key));
            }
        }

        private Grid? RealizeEpisodeRow(int index) =>
            (_rows?.GetOrCreateElement(index) as ContentControl)?.Content as Grid;

        private void RevealEpisodeGrip(string key)
        {
            var index = _model.ActiveEpisodes.ToList().IndexOf(key);
            if (index < 0 || _busy || !IsLoaded || RealizeEpisodeRow(index) is not { } row) return;
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            if (row.Children.OfType<Button>().FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == GripId(key, false)) is { } grip)
            {
                if (grip.IsLoaded) grip.Focus(FocusState.Keyboard);
                else grip.Loaded += FocusOnLoad;
                void FocusOnLoad(object sender, RoutedEventArgs args)
                {
                    grip.Loaded -= FocusOnLoad;
                    if (!_busy && Equals(row.Tag, key)) grip.Focus(FocusState.Keyboard);
                }
            }
        }
    }
}
