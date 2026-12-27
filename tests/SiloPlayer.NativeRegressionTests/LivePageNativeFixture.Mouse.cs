using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using Windows.Foundation;

// A desktop name, focus and idle time do not give the fixture exclusive ownership of physical input.
internal static partial class LivePageNativeFixture
{
    // Only a harness that owns the input session through disposal can supply this service. The harness
    // must recover an interrupted gesture within its own session, even if the input desktop changes.
    internal interface IExclusiveGuideInput
    {
        ILease Acquire(Window window);

        interface ILease : IDisposable
        {
            void Send(uint flags, uint x, uint y, uint data);
            void RecoverDrag();
            void RestoreCursor(int x, int y);
        }
    }

    private sealed class InterruptedLease : IExclusiveGuideInput.ILease
    {
        internal int Recoveries { get; private set; }
        public void Send(uint flags, uint x, uint y, uint data) => throw new InvalidOperationException("Unexpected input during recovery.");
        public void RestoreCursor(int x, int y) => throw new InvalidOperationException("Unexpected cursor movement during recovery.");
        public void RecoverDrag() => Recoveries++;
        public void Dispose() { }
    }

    internal sealed class GuideInputUnavailableException() : Exception(
        "live-guide-mouse requires an exclusive input harness. No gestures ran. Select live-guide for window-scoped checks.") { }

    private static async Task GuideMouseAsync(IServiceProvider provider)
    {
        // Simulate an interrupted drag without touching the desktop.
        foreach (var onDesktop in new[] { false, true })
        {
            using var interrupted = new InterruptedLease();
            Mouse.Cleanup(interrupted, onDesktop, false, true, 0, 0);
            Check(interrupted.Recoveries == 1, "an interrupted drag is recovered exactly once by its owning session");
        }
        if (provider.GetService<IExclusiveGuideInput>() is not { } harness)
            throw new GuideInputUnavailableException();
        if (!Mouse.OnTestDesktop())
            throw new InvalidOperationException("live-guide-mouse requires the isolated SiloGuideTest Windows desktop. No desktop input was sent.");
        var player = (FakePlayer)provider.GetRequiredService<ILiveChannelPlayer>();
        var settings = provider.GetRequiredService<SettingsService>();
        var guide = await OpenGuideAsync(provider);
        if (!await Mouse.IsFreeAsync()) throw new InvalidOperationException("live-guide-mouse requires an interactive desktop with verifiable idle input for one minute. No mouse checks ran.");
        using var lease = harness.Acquire(s_window);
        using var mouse = new Mouse(lease);
        await Task.Delay(400);
        // Unlike the other fixture parts, a failure must stop all further physical input, including after a failed drag.
        async Task MousePart(string name, Func<Task> run)
        {
            Program.Log("INFO: " + name);
            await run();
            mouse.Verify();
        }
        var card = guide.Grid.GetType().GetField("_card", Any)!.GetValue(guide.Grid)!;
        FrameworkElement? Card() => card.GetType().GetProperty("Surface", Any)!.GetValue(card) as FrameworkElement;
        var info = (FrameworkElement)guide.Grid.GetType().GetField("_info", Any)!.GetValue(guide.Grid)!;
        GuideRow Row(string id) => guide.Sheet.RowOf(id)!;
        GuideCell OnNow(string id) => Row(id).CellAt(guide.NowMs)!;
        Point Middle(FrameworkElement element) => element.TransformToVisual(s_root).TransformPoint(new(element.ActualWidth / 2, element.ActualHeight / 2));
        var wide = Row("ch-9001").Cells.First(cell => cell.StartMs > guide.NowMs);

        // The channel watched last at the head of the view, and now half an hour in.
        async Task ResetAsync()
        {
            guide.GoTo(guide.Layout.X(guide.NowMs) - 150, guide.Sheet.IndexOf(Opening)!.Value * guide.Layout.RowHeight);
            await Until(() => guide.IsFilled, "the guide stands at its place");
            await Task.Delay(300);
        }

        await MousePart("mouse arrives", async () =>
        {
            await mouse.GoAsync(Middle(Descendants(LivePageOf(provider)).OfType<TextBlock>().First(text => text.Text == "Live")));
            await mouse.ClickAsync();
            Check(mouse.IsOver, "the mouse is over the fixture's window");
        });

        await MousePart("hover card", async () =>
        {
            await ResetAsync();
            await mouse.GoAsync(guide.PointOf("ch-9001", wide));
            await Until(() => info.Visibility == Visibility.Visible, "the program under the mouse shows its info mark");
            await Task.Delay(400);
            Check(Card() == null, "a mouse that rests on the program opens nothing");
            var mark = Middle(info);
            await mouse.GoAsync(mark);
            var waited = Stopwatch.StartNew();
            await Until(() => Card() is { Opacity: 1 }, "one that rests on the mark opens the card");
            Program.Log($"INFO: the card opened {waited.ElapsedMilliseconds} ms after the mouse came to the mark.");
            await Task.Delay(500);
            await CaptureAsync(Card()!, "live-guide-mouse-card.png");
            var place = Bounds(Card()!, s_root);
            var row = guide.PointIn("ch-9001", 400).Y;
            Check(place.Bottom <= row - guide.Layout.RowHeight / 2 + 12 || place.Top >= row + guide.Layout.RowHeight / 2 - 12, $"over or under its program, not on it ({Say(place)}, the row at {row:0})");
            Check(place.Left <= mark.X && place.Right >= mark.X, "and at the mouse");
            // Straight to the card, over what lies between.
            await mouse.GoAsync(new(mark.X, place.Bottom <= row ? place.Bottom - 30 : place.Top + 30), 120);
            await Task.Delay(900);
            Check(Card() != null, "it stays while the mouse is in it");
            await mouse.GoAsync(new(place.Left - 40, guide.PointIn("ch-9004", 0).Y), 60);
            await Until(() => Card() == null, "and goes once the mouse has left it", 3);
            // Moving the guide puts it away, and it comes back as the guide rests.
            await mouse.GoAsync(guide.PointOf("ch-9001", wide));
            await Until(() => info.Visibility == Visibility.Visible, "back on the program");
            await mouse.GoAsync(Middle(info));
            await Until(() => Card() is { Opacity: 1 }, "the card is open again");
            var top = guide.Scroller.VerticalOffset;
            mouse.Wheel(-1);
            await Until(() => Card() == null && guide.Scroller.VerticalOffset > top + 20, "it goes as the guide moves");
        });

        await MousePart("tooltip", async () =>
        {
            await ResetAsync();
            // Half an hour long: too narrow for all it says.
            var cut = Row("ch-9008").Cells.First(cell => cell.StartMs > guide.NowMs);
            await mouse.GoAsync(guide.PointOf("ch-9008", cut));
            await Until(() => Popups().Any(popup => popup.Child is ToolTip { IsLoaded: true }), "a program whose words are cut says them in a tip", 4);
            var tip = (ToolTip)Popups().First(popup => popup.Child is ToolTip).Child;
            Check(tip.Content is string said && said.Contains(cut.Program!.Title, StringComparison.Ordinal), "all of them: " + tip.Content);
            await mouse.GoAsync(guide.PointOf("ch-9002", OnNow("ch-9002")));
            await Until(() => !Popups().Any(popup => popup.Child is ToolTip { IsLoaded: true }), "one that is whole has none", 4);
        });

        await MousePart("click", async () =>
        {
            await ResetAsync();
            var chosen = OnNow("ch-9005");
            var opened = player.Opened.Count;
            await mouse.GoAsync(guide.PointOf("ch-9005", chosen));
            await mouse.ClickAsync();
            await Until(() => guide.Model.Selected?.Cell.Key == chosen.Key, "a click selects the program");
            Check(player.Opened.Count == opened, "and watches nothing");
            Check(guide.Grid.FocusState != FocusState.Unfocused, "the guide has the focus");
            await Task.Delay(700);
            guide.Page.SetDetailsPanel(false);
            await Task.Delay(400);
            var next = OnNow("ch-9006");
            await mouse.GoAsync(guide.PointOf("ch-9006", next));
            await mouse.ClickAsync();
            await Until(() => guide.Model.Selected?.Cell.Key == next.Key && guide.Page.Choices.DetailsPanel, "with the details closed, a click opens them");
            await Task.Delay(700);
            await mouse.GoAsync(guide.PointOf("ch-9002", OnNow("ch-9002")));
            await mouse.ClickAsync();
            await Task.Delay(80);
            await mouse.ClickAsync();
            await Until(() => player.Opened.Count == opened + 1 && player.Opened[^1].ChannelId == "ch-9002", "a double click watches the channel");
            await Task.Delay(700);
            await mouse.GoAsync(guide.PointIn("ch-9000", 60));
            await mouse.ClickAsync();
            await Until(() => player.Opened.Count == opened + 2 && player.Opened[^1].ChannelId == "ch-9000", "a click on a channel watches it");
            await mouse.GoAsync(guide.PointIn("ch-9002", guide.Column - 24));
            await mouse.ClickAsync();
            await Until(() => Server.Written.Contains("PUT favorites/ch-9002") && Row("ch-9002").Channel.Favorite, "a click on its star turns that");
            await Task.Delay(700);
        });

        await MousePart("drag", async () =>
        {
            await ResetAsync();
            var (left, top, selected, opened) = (guide.Scroller.HorizontalOffset, guide.Scroller.VerticalOffset, guide.Model.Selected!.Cell.Key, player.Opened.Count);
            var from = guide.PointOf("ch-9004", OnNow("ch-9004"));
            await mouse.GoAsync(from);
            mouse.Down();
            await mouse.GoAsync(new(from.X - 260, from.Y - 170), 350);
            await Until(() => Math.Abs(guide.Scroller.HorizontalOffset - left - 260) < 2 && Math.Abs(guide.Scroller.VerticalOffset - top - 170) < 2, "the guide is where the hand pulls it", 3);
            await Task.Delay(200);
            mouse.Up();
            await Task.Delay(700);
            Check(Math.Abs(guide.Scroller.HorizontalOffset - left - 260) < 2 && Math.Abs(guide.Scroller.VerticalOffset - top - 170) < 2, "let go at rest, it stays there");
            Check(guide.Model.Selected!.Cell.Key == selected && player.Opened.Count == opened, "a drag selects nothing and watches nothing");
            (left, top) = (guide.Scroller.HorizontalOffset, guide.Scroller.VerticalOffset);
            from = guide.PointIn("ch-9006", guide.Column + 500);
            await mouse.GoAsync(from);
            mouse.Down();
            await mouse.GoAsync(new(from.X - 300, from.Y), 110);
            mouse.Up();
            var let = guide.Scroller.HorizontalOffset;
            await Task.Delay(1000);
            var glide = guide.Scroller.HorizontalOffset - left;
            Check(glide > 330 && Math.Abs(guide.Scroller.VerticalOffset - top) < 3, $"thrown, it glides on: {glide:0} px for a pull of 300 ({let - left:0} as it was let go)");
            var rested = guide.Scroller.HorizontalOffset;
            await Task.Delay(300);
            Check(guide.Scroller.HorizontalOffset == rested && guide.Model.Selected!.Cell.Key == selected, "and comes to rest");
            Check(guide.IsFilled, "with every row drawn");
            CheckTexts(guide, "after a pull");
        });

        await MousePart("wheel", async () =>
        {
            await ResetAsync();
            var (left, top) = (guide.Scroller.HorizontalOffset, guide.Scroller.VerticalOffset);
            await mouse.GoAsync(guide.PointIn(guide.ChannelAtTop()!, guide.Column + 200));
            for (var at = 0; at < 3; at++) { mouse.Wheel(-1); await Task.Delay(60); }
            await Task.Delay(700);
            var step = guide.Scroller.VerticalOffset - top;
            Check(Math.Abs(step - .45 * guide.Scroller.ViewportHeight) < 3 && Math.Abs(guide.Scroller.HorizontalOffset - left) < 1, $"three notches scroll the channels by {step:0} px");
            for (var at = 0; at < 2; at++) { mouse.WheelAcross(1); await Task.Delay(60); }
            await Task.Delay(700);
            var across = guide.Scroller.HorizontalOffset - left;
            Check(Math.Abs(across - .3 * guide.Layout.LanesWidth) < 3 && Math.Abs(guide.Scroller.VerticalOffset - top - step) < 1, $"a wheel that turns sideways moves in time, by {across:0} px");
            // Over the channels it scrolls them too.
            await mouse.GoAsync(guide.PointIn(guide.ChannelAtTop()!, 80));
            mouse.Wheel(1);
            await Task.Delay(600);
            Check(guide.Scroller.VerticalOffset < top + step - 20, "and over the channel column the wheel scrolls as well");
        });

        await MousePart("column handle", async () =>
        {
            var handle = Descendants(guide.Grid).OfType<Control>().First(node => node.GetType().Name == "GuideColumnHandle");
            var at = Middle(handle);
            await mouse.GoAsync(at);
            mouse.Down();
            await mouse.GoAsync(new(at.X + 96, at.Y), 300);
            await Until(() => Math.Abs(guide.Column - 400) < 1.5, "the column follows the hand", 3);
            await CaptureAsync(s_root, "live-guide-mouse-column.png");
            mouse.Up();
            await Until(() => settings.Load().LiveGuideColumnWidth is >= 399 and <= 401, "and is remembered where it is let go");
            await Task.Delay(600);
            CheckTexts(guide, "beside a column that was pulled");
            await mouse.GoAsync(Middle(handle));
            await mouse.ClickAsync();
            await Task.Delay(80);
            await mouse.ClickAsync();
            await Until(() => Math.Abs(guide.Column - 304) < 1 && settings.Load().LiveGuideColumnWidth == null, "a double click puts it back");
        });
    }

    /// <summary>This machine's mouse, over the fixture's window, which stands on the screen while this lives.</summary>
    private sealed class Mouse : IDisposable
    {
        private readonly IExclusiveGuideInput.ILease _lease;
        private readonly nint _handle = WinRT.Interop.WindowNative.GetWindowHandle(s_window);
        private readonly OverlappedPresenter? _presenter = s_window.AppWindow.Presenter as OverlappedPresenter;
        private readonly Windows.Graphics.PointInt32 _position = s_window.AppWindow.Position;
        private readonly ScreenPoint _before;
        private ScreenPoint _expected;
        private uint _lastInput;
        private bool _down, _arrived, _lost;

        internal static bool OnTestDesktop()
        {
            const int UoiName = 2, UoiIo = 6;
            var desktop = GetThreadDesktop(GetCurrentThreadId());
            var name = new System.Text.StringBuilder(256);
            return GetUserObjectInformationW(desktop, UoiName, name, name.Capacity * sizeof(char), out _) && name.ToString() == "SiloGuideTest"
                && GetUserObjectInformationW(desktop, UoiIo, out int input, sizeof(int), out _) && input != 0;
        }

        internal Mouse(IExclusiveGuideInput.ILease lease)
        {
            _lease = lease;
            if (!OnTestDesktop() || !GetCursorPos(out _before) || !Last(out _lastInput) || unchecked((uint)Environment.TickCount - _lastInput) < 60_000)
                throw new InvalidOperationException("Cannot establish idle mouse ownership.");
            _expected = _before;
            if (_presenter != null) _presenter.IsAlwaysOnTop = true;
            s_window.AppWindow.Move(new(8, 8));
            s_window.AppWindow.Show(true);
            s_window.Activate();
            SetForegroundWindow(_handle);
        }

        /// <summary>Whether nobody has touched the mouse or the keyboard for a minute, within two.</summary>
        internal static async Task<bool> IsFreeAsync()
        {
            for (var waited = 0; waited < 120; waited++)
            {
                var last = new LastInput { Size = 8 };
                if (!GetLastInputInfo(ref last)) return false;
                if (unchecked((uint)Environment.TickCount - last.Time) >= 60_000) return true;
                await Task.Delay(1000);
            }
            return false;
        }

        internal bool IsOver => GetCursorPos(out var at) && GetAncestor(WindowFromPoint(at), 2) == _handle;

        private static bool Last(out uint time)
        {
            var input = new LastInput { Size = 8 };
            var known = GetLastInputInfo(ref input);
            time = input.Time;
            return known;
        }

        private bool OwnsPointer(bool hitTest) => !_lost && GetForegroundWindow() == _handle && Last(out var last) && last == _lastInput
            && GetCursorPos(out var at) && at.X == _expected.X && at.Y == _expected.Y
            && (!hitTest || GetAncestor(WindowFromPoint(at), 2) == _handle);

        internal void Verify(bool hitTest = true)
        {
            if (OwnsPointer(hitTest)) return;
            _lost = true;
            throw new InvalidOperationException("Mouse checks aborted: unexpected input, cursor movement or loss of the fixture window.");
        }

        /// <summary>Moves to a place in the window in small steps, as a hand does.</summary>
        internal async Task GoAsync(Point to, int ms = 160)
        {
            var scale = s_root.XamlRoot.RasterizationScale;
            var end = new ScreenPoint { X = (int)Math.Round(to.X * scale), Y = (int)Math.Round(to.Y * scale) };
            if (!ClientToScreen(_handle, ref end) || GetAncestor(WindowFromPoint(end), 2) != _handle) throw new InvalidOperationException("The mouse has no way to the window.");
            var start = _expected;
            var clock = Stopwatch.StartNew();
            for (double part = 0; part < 1;)
            {
                await Task.Delay(8);
                part = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
                Move((int)Math.Round(start.X + (end.X - start.X) * part), (int)Math.Round(start.Y + (end.Y - start.Y) * part));
            }
            await Task.Delay(ms > 120 ? 60 : 4);
            // Nothing is pressed or turned anywhere but in this window.
            Verify();
            _arrived = true;
        }

        /// <summary>As the mouse itself reports it: a window is not told of a pointer that is only put somewhere.</summary>
        private void Move(int x, int y)
        {
            // Over all screens, in 65,536ths of their width and height.
            var (left, top, width, height) = (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
            static uint Part(int at, int whole) => (uint)((at * 65536L + 32768) / whole);
            var next = new ScreenPoint { X = x, Y = y };
            if (_arrived && GetAncestor(WindowFromPoint(next), 2) != _handle) throw new InvalidOperationException("Movement would leave the fixture window.");
            Inject(0x0001 | 0x8000 | 0x4000, Part(x - left, width), Part(y - top, height), moving: true);
            _expected = next;
        }

        private void Inject(uint flags, uint x = 0, uint y = 0, uint data = 0, bool moving = false)
        {
            Verify(hitTest: !moving || _arrived);
            _lease.Send(flags, x, y, data);
            if (flags == 2 || flags == 4) _down = flags == 2;
            if (!Last(out _lastInput))
            {
                _lost = true;
                throw new InvalidOperationException("Lost mouse input tracking.");
            }
        }

        internal void Down() => Inject(2);
        internal void Up() => Inject(4);
        internal async Task ClickAsync() { Down(); await Task.Delay(35); Up(); await Task.Delay(35); }
        internal void Wheel(int notches) => Inject(0x0800, data: unchecked((uint)(notches * 120)));
        internal void WheelAcross(int notches) => Inject(0x1000, data: unchecked((uint)(notches * 120)));

        internal static void Cleanup(IExclusiveGuideInput.ILease lease, bool onDesktop, bool ownsPointer, bool down, int x, int y)
        {
            if (down) lease.RecoverDrag();
            else if (onDesktop && ownsPointer) lease.RestoreCursor(x, y);
        }

        public void Dispose()
        {
            // The lease outlives this object. Recovery belongs to it, never to the active desktop.
            try { Cleanup(_lease, OnTestDesktop(), OwnsPointer(true), _down, _before.X, _before.Y); }
            finally
            {
                if (_presenter != null) _presenter.IsAlwaysOnTop = false;
                s_window.AppWindow.Move(_position);
            }
        }

        [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint threadId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool GetUserObjectInformationW(nint handle, int index, System.Text.StringBuilder name, int size, out int needed);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetUserObjectInformationW(nint handle, int index, out int value, int size, out int needed);
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput input);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref ScreenPoint point);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] private static extern nint WindowFromPoint(ScreenPoint point);
        [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flag);
    }
}
