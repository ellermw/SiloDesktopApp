using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Views;

internal static partial class EpisodeQuickPlayNativeFixture
{
    internal static async Task VerifyRailNavigationAsync()
    {
        using var fixture = new Fixture();
        await fixture.Spoilers.EnsureLoadedAsync();
        var failures = new List<string>();
        var page = new ItemDetailPage { Width = 1200, Height = 720 };
        page.ViewModel.Item = new() { ContentId = "rail-4", Type = "episode", SeriesId = "rail-series", SeasonNumber = 1 };
        using var navigation = new CancellationTokenSource();
        typeof(ItemDetailPage).GetField("_navigationCts", Private)!.SetValue(page, navigation);
        typeof(ItemDetailPage).GetField("_currentContentId", Private)!.SetValue(page, "rail-4");
        var episodes = (List<Episode>)typeof(ItemDetailPage).GetField("_siblingEpisodes", Private)!.GetValue(page)!;
        episodes.AddRange(Enumerable.Range(0, 30).Select(i => new Episode { ContentId = "rail-" + i, Title = "Episode " + i,
            SeasonNumber = 1, EpisodeNumber = i + 1, Files = [new() { FileId = 42, Unreadable = false }] }));
        var window = new Window { Content = page };
        window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.Resize(new(1400, 900)); window.AppWindow.Show(false);
        await Task.Delay(200); page.UpdateLayout();
        var section = RailElement<StackPanel>(page, "SiblingEpisodesSection");
        (RailElement<Panel>(page, "DetailContentPanel")).Children.Remove(section);
        if (typeof(ItemDetailPage).GetField("_tvNavigationItems", Private)!.GetValue(page) is Panel tv) tv.Children.Remove(section);
        section.Visibility = Visibility.Visible;
        var rail = RailElement<FrameworkElement>(page, "SiblingEpisodesScrollViewer");
        rail.Visibility = Visibility.Visible;
        _railRequest = _railCompleted = -1;
        if (rail is ScrollView tracked) tracked.ScrollCompleted += (_, args) => _railCompleted = Math.Max(_railCompleted, args.CorrelationId);
        var outer = RailElement<ScrollViewer>(page, "ContentScroll");
        var flow = new StackPanel();
        flow.Children.Add(new Border { Height = 80 }); flow.Children.Add(section); flow.Children.Add(new Border { Height = 3000 });
        outer.Content = flow;
        var index = (int)typeof(ItemDetailPage).GetMethod("BuildSiblingEpisodeCards", Private)!.Invoke(page, null)!;
        var cards = RailElement<StackPanel>(page, "SiblingEpisodesPanel");
        try
        {
            await Task.Delay(200); page.UpdateLayout();
            void Require(bool condition, string message) { if (!condition) failures.Add(message); }
            async Task Reset(double horizontal = 137)
            {
                outer.ChangeView(null, 0, null, true); RailChange(rail, horizontal); await RailSettle(page, rail); page.UpdateLayout();
            }
            // Assert the native policy on the realized presenter, not XAML text
            // or just the page's routed handler. Posted WM mouse messages do
            // not enter modern WinUI pointer input; diagnostics remain external.
            if (rail is ScrollView view)
            {
                view.ApplyTemplate(); page.UpdateLayout();
                var presenter = Descendants<ScrollPresenter>(view).Single();
                Require((presenter.IgnoredInputKinds & ScrollingInputKinds.MouseWheel) != 0,
                    "Realized sibling presenter still redirects native mouse-wheel input.");
                Require((presenter.IgnoredInputKinds & ScrollingInputKinds.Keyboard) != 0,
                    "Realized sibling presenter still competes with card-aligned keyboard navigation.");
                Require(presenter.HorizontalScrollMode == ScrollingScrollMode.Enabled && presenter.VerticalScrollMode == ScrollingScrollMode.Disabled,
                    "Sibling presenter lost horizontal manipulation or allows vertical manipulation.");
            }
            else failures.Add("Sibling rail cannot exclude native wheel input independently of manipulation modes.");
            foreach (var (width, expectedPage) in new[] { (420d, 344d), (1200d, 1008d) })
            {
                page.Width = width; page.UpdateLayout(); await Task.Delay(150);
                await Reset();
                var stride = ((FrameworkElement)cards.Children[0]).ActualWidth + cards.Spacing;
                var next = RailElement<Button>(page, "SiblingEpisodesNextButton");
                Invoke(next); await RailSettle(page, rail);
                var after = RailOffset(rail);
                Require(Math.Abs(after - expectedPage) < 1, $"Arrow at width {width} stopped at {after}; expected whole-card page {expectedPage}.");
                RailChange(rail, RailMaximum(rail) - 15); await RailSettle(page, rail); Invoke(next); await RailSettle(page, rail);
                Require(Math.Abs(RailOffset(rail) - RailMaximum(rail)) < 1 && !next.IsEnabled,
                    $"Next arrow failed final clamp/disabled state at width {width}.");
                var previous = RailElement<Button>(page, "SiblingEpisodesPrevButton");
                Invoke(previous); await RailSettle(page, rail);
                Require(IsBoundary(RailOffset(rail), stride, RailMaximum(rail)), $"Previous arrow left partial card at width {width}.");
                RailChange(rail, 15); await RailSettle(page, rail); Invoke(previous); await RailSettle(page, rail);
                Require(RailOffset(rail) < 1 && !previous.IsEnabled, $"Previous arrow failed first clamp/disabled state at width {width}.");
                Program.Log($"paging/{width}: stride={stride}; afterPartial={after}; maximum={RailMaximum(rail)}");
            }
            page.Width = 1200; page.UpdateLayout(); await Task.Delay(100);
            await Reset();
            var keys = new List<Windows.System.VirtualKey>();
            rail.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
            { keys.Add(args.Key); Program.Log($"Rail native KeyDown: {args.Key}; handled={args.Handled}"); }), true);
            ((Control)rail).Focus(FocusState.Keyboard); await Task.Delay(80);
            RailKey(0x27); await RailSettle(page, rail);
            Program.Log($"Rail after Right: {RailOffset(rail)}");
            Require(Math.Abs(RailOffset(rail) - 1008) < 1,
                "Owned Right key did not advance the actual rail to whole cards.");
            RailKey(0x25); await RailSettle(page, rail);
            Program.Log($"Rail after Left: {RailOffset(rail)}");
            Require(RailOffset(rail) < 1, "Owned Left key did not return to the first page.");
            Require(keys.SequenceEqual(new[] { Windows.System.VirtualKey.Right, Windows.System.VirtualKey.Left }),
                "Owned key messages did not enter the actual rail's native KeyDown boundary.");
            Program.Log($"Rail native keys: {string.Join(",", keys)}");
            await VerifyQueuedRailNavigation(page, rail, failures);
            typeof(ItemDetailPage).GetMethod("AlignSiblingEpisodeToStart", Private)!.Invoke(page, [index]);
            await RailSettle(page, rail);
            Require(index == 4 && Math.Abs(RailOffset(rail) - 1008) < 1, "Current episode alignment was lost.");
            var current = (FrameworkElement)cards.Children[index];
            var play = Descendants<Button>(current).Single(button => AutomationProperties.GetName(button).StartsWith("Play "));
            Require(play.Focus(FocusState.Keyboard), "Could not focus the current episode's Play action.");
            await Task.Delay(80);
            var focusedOffset = RailOffset(rail);
            foreach (var key in new[] { Windows.System.VirtualKey.Right, Windows.System.VirtualKey.Left })
            {
                var keyCount = keys.Count;
                RailKey((nuint)key); await RailSettle(page, rail);
                Require(keys.Count == keyCount + 1 && keys[^1] == key,
                    $"Focused action's {key} key did not reach the actual rail's native KeyDown boundary.");
                Require(Math.Abs(RailOffset(rail) - focusedOffset) < 1,
                    $"Focused action's {key} key paged the rail.");
                Require(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), play),
                    $"Focused action's {key} key moved keyboard focus.");
                var bounds = play.TransformToVisual(rail).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, play.ActualWidth, play.ActualHeight));
                Require(bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= -1 && bounds.Right <= rail.ActualWidth + 1 &&
                    bounds.Top >= -1 && bounds.Bottom <= rail.ActualHeight + 1,
                    $"Focused action's {key} key left the Play action outside the visible rail.");
            }
            typeof(ItemDetailPage).GetMethod("ScrollSiblingEpisodes", Private)!.Invoke(page, [1]); await RailSettle(page, rail);
            Require(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), play), "Arrow paging changed the focused episode action.");
            Require(cards.Children[index] == current && fixture.Wire.Watches.Count == 0, "Navigation replaced current card or started quick play.");
            episodes.RemoveRange(2, episodes.Count - 2);
            typeof(ItemDetailPage).GetMethod("BuildSiblingEpisodeCards", Private)!.Invoke(page, null);
            page.UpdateLayout(); await Task.Delay(150);
            Require(RailMaximum(rail) < 1 && RailElement<Panel>(page, "SiblingEpisodesArrowPanel").Visibility == Visibility.Collapsed,
                "A short season retained overflow arrows after its extent changed.");

            if (failures.Count != 0) throw new InvalidOperationException(string.Join("\n", failures));
            Program.Log("PASS: More Episodes realized native input policy, partial-card paging, narrow/wide clamps, owned keyboard, current alignment, focused quick-play preservation and short-season extent changes. Physical wheel and pointer drag are not injected.");
        }
        finally { window.Close(); }
    }

    private static T RailElement<T>(ItemDetailPage page, string name) where T : class => (T)typeof(ItemDetailPage).GetField(name, Private)!.GetValue(page)!;
    private static bool IsBoundary(double offset, double stride, double maximum) => offset < 1 || Math.Abs(offset - maximum) < 1 || Math.Abs(offset / stride - Math.Round(offset / stride)) < .005;
    private static double RailOffset(FrameworkElement rail) => rail is ScrollViewer old ? old.HorizontalOffset : ((ScrollView)rail).HorizontalOffset;
    private static double RailMaximum(FrameworkElement rail) => rail is ScrollViewer old ? old.ScrollableWidth : ((ScrollView)rail).ScrollableWidth;
    private static void RailChange(FrameworkElement rail, double offset)
    {
        if (rail is ScrollViewer old) old.ChangeView(offset, null, null, true);
        else
        {
            _railTarget = Math.Clamp(offset, 0, RailMaximum(rail));
            _railRequest = ((ScrollView)rail).ScrollTo(offset, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore));
        }
    }

    private static int _railRequest = -1, _railCompleted = -1;
    private static double _railTarget;

    /// <summary>
    /// Waits until the rail has arrived where its newest scroll request, the page's or this fixture's own, sends it.
    /// ScrollView.State and ScrollCompleted cannot answer that on a PC whose display has switched off: Windows then composes
    /// nothing, State stays at Animation, and an animated request completes only when a newer one interrupts it.
    /// </summary>
    private static async Task RailSettle(ItemDetailPage page, FrameworkElement rail)
    {
        await Task.Delay(100); // A posted key reaches the rail, and asks for its scroll, only after this call.
        if (rail is not ScrollView view) { await Task.Delay(700); return; }
        var request = typeof(ItemDetailPage).GetField("_siblingEpisodesScrollRequest", Private)!;
        var target = typeof(ItemDetailPage).GetField("_siblingEpisodesScrollTarget", Private)!;
        bool At(double? offset) => offset is { } value && Math.Abs(view.HorizontalOffset - value) < .5;
        // A page request older than this fixture's must have been retired by the page: its next step starts from that state.
        bool Arrived() => (int)request.GetValue(page)! is >= 0 and var pending ? pending > _railRequest && At((double?)target.GetValue(page))
            : _railCompleted > _railRequest || At(_railTarget);
        // One deadline covers both reaching the target and coming to rest there.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var last = double.NaN;
        while (!(Arrived() && Math.Abs(view.HorizontalOffset - last) <= .01))
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(8), $"The rail did not come to rest at its newest scroll target: page {request.GetValue(page)} to {target.GetValue(page)}, " +
                $"fixture {_railRequest} to {_railTarget}, completed {_railCompleted}, {view.State} at {view.HorizontalOffset}, {last} before.");
            // This fixture's own move ended elsewhere: with the display off it can run before the new extent is known. Ask again.
            if (!Arrived() && (int)request.GetValue(page)! < 0 && _railCompleted == _railRequest) RailChange(rail, _railTarget);
            last = view.HorizontalOffset;
            await Task.Delay(40);
        }
    }

    private static async Task VerifyQueuedRailNavigation(ItemDetailPage page, FrameworkElement rail, List<string> failures)
    {
        var apply = typeof(ItemDetailPage).GetMethod("ApplySiblingHorizontalDelta", Private)!;
        var next = RailElement<Button>(page, "SiblingEpisodesNextButton");
        var previous = RailElement<Button>(page, "SiblingEpisodesPrevButton");
        var maximum = RailMaximum(rail);
        async Task Reset(double offset)
        {
            RailChange(rail, offset); await RailSettle(page, rail);
        }
        void RequireOffset(string name, double expected)
        {
            var actual = RailOffset(rail);
            Program.Log($"Rail queued {name}: expected={expected}; actual={actual}");
            if (Math.Abs(actual - expected) >= 1) failures.Add($"Queued {name} lost travel: expected {expected}, actual {actual}.");
        }
        foreach (var (name, start, deltas, expected) in new (string, double, double[], double)[]
        {
            ("two horizontal deltas", 137, [84, 84], 305),
            ("three horizontal deltas", 137, [84, 84, 84], 389),
            ("positive reversal", 137, [84, -84], 137),
            ("negative reversal", 137, [-84, 84], 137),
            ("first clamp", 30, [-84, -84], 0),
            ("last clamp", maximum - 30, [84, 84], maximum),
            ("first clamp then reverse", 30, [-84, 84], 84),
            ("last clamp then reverse", maximum - 30, [84, -84], maximum - 84),
        })
        {
            await Reset(start);
            foreach (var delta in deltas) apply.Invoke(page, [delta]);
            await RailSettle(page, rail); RequireOffset(name, expected);
        }
        await Reset(137); Invoke(next); Invoke(next); await RailSettle(page, rail);
        RequireOffset("two next arrows", 2016);
        await Reset(2016); Invoke(previous); Invoke(previous); await RailSettle(page, rail);
        RequireOffset("two previous arrows", 0);
        await Reset(137); Invoke(next); Invoke(next); await Task.Delay(60); Invoke(next); await RailSettle(page, rail);
        RequireOffset("later Next survives older completion", 3024);
        await Reset(0); ((Control)rail).Focus(FocusState.Keyboard); await Task.Delay(50);
        RailKey(0x27); RailKey(0x27); await RailSettle(page, rail);
        RequireOffset("two Right keys", 2016);
        RailKey(0x25); RailKey(0x25); await RailSettle(page, rail);
        RequireOffset("two Left keys", 0);
        RailKey(0x27); RailKey(0x27); await Task.Delay(60); RailKey(0x27); await RailSettle(page, rail);
        RequireOffset("later Right survives older completion", 3024);

        var absolute = typeof(ItemDetailPage).GetMethod("ScrollSiblingEpisodesTo", Private)!;
        await Reset(137); apply.Invoke(page, [84d]); absolute.Invoke(page, [500d, false]); await RailSettle(page, rail);
        RequireOffset("absolute drag/alignment replaces queued delta", 500);
        await Reset(137); absolute.Invoke(page, [500d, false]); apply.Invoke(page, [84d]); await RailSettle(page, rail);
        RequireOffset("delta follows absolute drag/alignment", 584);
        await Reset(584); apply.Invoke(page, [84d]); await RailSettle(page, rail);
        RequireOffset("completed owner retires before next delta", 668);
        await Reset(137); apply.Invoke(page, [84d]); absolute.Invoke(page, [2016d, true]); await Task.Delay(60);
        apply.Invoke(page, [84d]); await RailSettle(page, rail);
        RequireOffset("new absolute owner survives older completion", 2100);

        foreach (var width in new[] { 420d, 1200d })
        {
            page.Width = width; page.UpdateLayout(); await Task.Delay(150);
            for (var repeat = 0; repeat < 2; repeat++)
            foreach (var atEnd in new[] { true, false })
            {
                await Reset(atEnd ? RailMaximum(rail) - 15 : 15);
                var activated = atEnd ? next : previous;
                var opposite = atEnd ? previous : next;
                Check(activated.Focus(FocusState.Keyboard), "Could not focus the active endpoint arrow.");
                Invoke(activated); await RailSettle(page, rail);
                var focused = FocusManager.GetFocusedElement(page.XamlRoot);
                Program.Log($"Rail endpoint/{width}/{repeat} {(atEnd ? "last" : "first")}: focused={(focused as FrameworkElement)?.Name}; type={focused?.GetType().Name}; state={(focused as Control)?.FocusState}; offset={RailOffset(rail)}");
                if ((!ReferenceEquals(focused, rail) && !ReferenceEquals(focused, opposite)) ||
                    (focused as Control)?.FocusState != FocusState.Keyboard || !opposite.IsEnabled || activated.IsEnabled)
                    failures.Add($"Endpoint/{width}/{repeat} {(atEnd ? "last" : "first")} arrow did not preserve focus on its rail or opposite usable arrow.");
            }
        }
    }

    private static void RailKey(nuint key)
    {
        var target = RailGetFocus(); RailGetWindowThreadProcessId(target, out var process);
        Check(target != 0 && process == (uint)Environment.ProcessId, "Rail key target is not a focused owned HWND.");
        Check(RailPostMessage(target, 0x0100, key, 1) && RailPostMessage(target, 0x0101, key, unchecked((nint)0xC0000001u)),
            "Could not deliver a key to the owned rail fixture.");
    }
    [DllImport("user32.dll", EntryPoint = "GetFocus")] private static extern nint RailGetFocus();
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint RailGetWindowThreadProcessId(nint target, out uint process);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool RailPostMessage(nint target, uint message, nuint parameter, nint position);
}
