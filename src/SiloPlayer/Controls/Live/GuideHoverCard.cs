using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The details of the program whose info mark a mouse rests on, in a card at its cell (WebUI <c>GuideHoverCard.tsx</c>). It is for
/// the mouse only and takes no focus: the keyboard and touch have the same details in the panel or the sheet. It stays while the
/// mouse goes to it, as its buttons can be pressed. Pressing or typing anywhere else puts it away, and so does moving the guide,
/// until it rests again.
/// </summary>
internal sealed class GuideHoverCard
{
    /// <summary>How long the mouse rests on a mark before its card opens: it was gone to on purpose.</summary>
    private static readonly TimeSpan OpenAfter = TimeSpan.FromMilliseconds(120);
    /// <summary>How long an open card stays when the mouse leaves its mark: time to reach the card.</summary>
    private static readonly TimeSpan LeaveAfter = TimeSpan.FromMilliseconds(250);
    /// <summary>How long after the guide has moved under a resting mouse its card opens again.</summary>
    private static readonly TimeSpan SettleAfter = TimeSpan.FromMilliseconds(800);
    private const double Offset = 6, Margin = 12, Width = 480;

    private sealed record Mark(GuideRow Row, GuideCell Cell, double X);

    private readonly GuideGridView _grid;
    private readonly LiveContext _context;
    private readonly FullGuideViewModel _model;
    private readonly DispatcherTimer _timer = new();
    private Mark? _over, _open;
    private string? _pressed;
    private bool _moved;
    private Popup? _popup;
    private Border? _surface;
    private ProgramPanelView? _view;
    private GuideDetailsViewModel? _details;
    private UIElement? _window;
    private PointerEventHandler? _pressedAway;
    private KeyEventHandler? _typed;

    internal GuideHoverCard(GuideGridView grid, LiveContext context, FullGuideViewModel model)
    {
        _grid = grid;
        _context = context;
        _model = model;
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Show(_over);
        };
    }

    internal FrameworkElement? Surface => _surface;

    /// <summary>The mouse is on a mark, at <paramref name="x"/> in the grid, or on none.</summary>
    internal void Over(GuideRow? row, GuideCell? cell, double x)
    {
        var before = _over?.Cell.Key;
        var key = cell?.Key;
        if (key == null && before == null) return;
        _over = row == null || cell == null ? null : new(row, cell, x);
        if (key != _pressed) _pressed = null;
        if (_over == null)
        {
            if (_open != null) Later(LeaveAfter);
            else _timer.Stop();
            return;
        }
        if (key == _pressed) return;
        // Back on the mark whose card is open.
        if (key == _open?.Cell.Key) _timer.Stop();
        else if (key != before || !_timer.IsEnabled) Later(_moved ? SettleAfter : _open != null ? LeaveAfter : OpenAfter);
        _moved = false;
    }

    /// <summary>The guide was pressed, or a key was. A press on the mark itself asks for the card.</summary>
    internal void Pressed(bool onMark)
    {
        if (onMark) return;
        _pressed = _over?.Cell.Key;
        Close();
    }

    /// <summary>The guide moves: the card goes, and comes back once the guide has rested under the mouse for a while.</summary>
    internal void Away()
    {
        _moved = _moved || _open != null;
        Close();
    }

    internal void Tick()
    {
        if (_details == null) return;
        _details.Tick();
        _view?.Tick();
        Draw();
    }

    private void Later(TimeSpan wait)
    {
        _timer.Stop();
        _timer.Interval = wait;
        _timer.Start();
    }

    private Windows.Foundation.Rect? _openAt;

    private void Show(Mark? mark)
    {
        if (mark == null || _grid.XamlRoot == null || _grid.BoundsOf(mark.Row.Channel.Id, mark.Cell.Key) is not { } at)
        {
            Close();
            return;
        }
        Close();
        (_open, _openAt) = (mark, at);
        _details = _model.NewDetails();
        _details.Changed += Draw;
        _view = new ProgramPanelView(_context, OpenTitle, ProgramPanelLayout.Card);
        _surface = new Border
        {
            Background = LiveUi.Resource("PopoverBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1),
            CornerRadius = new(16), Opacity = 0,
            Child = new ScrollViewer
            {
                Content = _view, IsTabStop = false, HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_surface, LiveStrings.Get("web.tv.detail.title", "Program details"));
        _surface.PointerEntered += (_, _) => _timer.Stop();
        _surface.PointerExited += (_, _) => { _over = null; Later(LeaveAfter); };
        // Its foot stands at the cell: what comes later is added upwards.
        _surface.SizeChanged += (_, _) => Place();
        _popup = new Popup { XamlRoot = _grid.XamlRoot, Child = _surface, IsLightDismissEnabled = false, ShouldConstrainToRootBounds = true };
        _popup.XamlRoot.Changed += OnRootChanged;
        Fit(_popup.XamlRoot);
        Localized.SetDirection(_surface, true);
        Draw();
        _details.IsShown = true;
        _popup.IsOpen = true;
        if (App.Services.GetService<AccessibilityService>() is { ChangesText: true } readability) _surface.Loaded += (sender, _) => readability.ApplySavedToNew((UIElement)sender);
        _window = _grid.XamlRoot.Content;
        _pressedAway = (_, _) => { if (!_grid.IsOnMark) { _pressed = _over?.Cell.Key; Close(); } };
        _typed = (_, _) => Close();
        _window.AddHandler(UIElement.PointerPressedEvent, _pressedAway, true);
        _window.AddHandler(UIElement.KeyDownEvent, _typed, true);
    }

    private void OpenTitle(string id)
    {
        Close();
        App.Services.GetRequiredService<NavigationService>().Navigate<ItemDetailPage>(new ItemDetailNavigationArgs(id));
    }

    private void Draw()
    {
        if (_open is not { } open || _details == null || _view == null) return;
        // As the guide has it now, or as it was when the mouse came to it.
        var row = _model.State.Sheet?.RowOf(open.Row.Channel.Id) ?? open.Row;
        var cell = row.Cells.FirstOrDefault(each => each.Key == open.Cell.Key) ?? open.Cell;
        _details.Show(row, cell);
        if (_details.Panel is { } panel) _view.Show(panel, _details.About, _details.Own);
    }

    internal void Refresh() => Draw();

    private void OnRootChanged(XamlRoot root, XamlRootChangedEventArgs args) => Fit(root);

    private void Fit(XamlRoot root)
    {
        if (_surface == null || _open == null) return;
        _surface.Width = Math.Clamp(root.Size.Width - 2 * Margin, 0, Width);
        _surface.MaxHeight = Math.Max(0, root.Size.Height - 2 * Margin);
        _openAt = _grid.BoundsOf(_open.Row.Channel.Id, _open.Cell.Key) ?? _openAt;
        Place();
    }

    /// <summary>Over the cell at the mouse, or under it where there is no room, and always inside the window.</summary>
    private void Place()
    {
        if (_popup == null || _surface == null || _openAt is not { } at || _open == null || _surface.ActualHeight <= 0) return;
        var window = _popup.XamlRoot.Size;
        var left = Math.Clamp(_grid.WindowX(_open.X) - _surface.ActualWidth / 2, Margin, Math.Max(Margin, window.Width - _surface.ActualWidth - Margin));
        var over = at.Top - Offset - _surface.ActualHeight;
        var under = at.Bottom + Offset;
        var top = over >= Margin || over >= window.Height - Margin - under - _surface.ActualHeight ? over : under;
        _popup.HorizontalOffset = Math.Round(left);
        _popup.VerticalOffset = Math.Round(Math.Clamp(top, Margin, Math.Max(Margin, window.Height - _surface.ActualHeight - Margin)));
        _surface.Opacity = 1;
    }

    internal void Close()
    {
        _timer.Stop();
        if (_popup == null) return;
        _popup.XamlRoot.Changed -= OnRootChanged;
        _window?.RemoveHandler(UIElement.PointerPressedEvent, _pressedAway);
        _window?.RemoveHandler(UIElement.KeyDownEvent, _typed);
        _popup.IsOpen = false;
        _popup.Child = null;
        _details!.Changed -= Draw;
        _details.Dispose();
        (_popup, _surface, _view, _details, _open, _openAt, _window) = (null, null, null, null, null, null, null);
    }
}
