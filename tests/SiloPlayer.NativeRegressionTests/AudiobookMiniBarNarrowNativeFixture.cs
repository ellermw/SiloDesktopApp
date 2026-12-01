using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Services;
using Windows.Foundation;

/// <summary>
/// Official #5406: the audiobook mini bar's tools never draw over, or get cut by, the transport at narrow widths. The bar is
/// laid out with every tool shown (a book with chapters) and measured at phone, tablet and desktop widths; each tool must sit
/// inside its own slot and the bar, apart from the transport and the title. Selector: audiobook-mini-narrow.
/// </summary>
internal static class AudiobookMiniBarNarrowNativeFixture
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    internal static async Task CaptureSidebarAsync(SiloPlayer.MainWindow window, PlayerService player)
    {
        var root = (FrameworkElement)window.Content;
        var nav = (NavigationView)root.FindName("NavView");
        var frame = (Frame)root.FindName("ContentFrame");
        var mini = (MiniPlayerBar)root.FindName("MiniPlayerBarControl");
        var audiobookDock = (Grid)root.FindName("AudiobookMiniPlayerDock");
        var videoDock = (Grid)root.FindName("VideoMiniPlayerDock");
        var isAudiobook = typeof(PlayerService).GetProperty(nameof(PlayerService.IsAudiobook))!;

        async Task SwitchModeAsync(bool audiobook)
        {
            isAudiobook.SetValue(player, audiobook);
            var presentationChanged = (Action)typeof(PlayerService).GetField(nameof(PlayerService.AudiobookPresentationChanged), Private)!.GetValue(player)!;
            presentationChanged();
            await Task.Delay(150);
            root.UpdateLayout();
            if (player.State != PlayerState.Minimized || mini.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Switching media type must leave the mini bar visible and minimized.");
        }

        void AssertAudiobookDock(string sidebar)
        {
            var contentBounds = Bounds(frame, root);
            var miniBounds = Bounds(mini, root);
            Program.Log($"TRACE mini sidebar {sidebar}: content starts at {contentBounds.Left:F0}; mini bar starts at {miniBounds.Left:F0}.");
            if (!ReferenceEquals(mini.Parent, audiobookDock) || nav.Margin.Bottom != 0
                || Math.Abs(contentBounds.Left - miniBounds.Left) > 1 || Math.Abs(contentBounds.Bottom - miniBounds.Top) > 1
                || Math.Abs(miniBounds.Right - root.ActualWidth) > 1 || Math.Abs(miniBounds.Bottom - root.ActualHeight) > 1)
                throw new InvalidOperationException($"The audiobook mini bar must dock beneath the content beside the {sidebar} sidebar.");
        }

        isAudiobook.SetValue(player, true);
        typeof(PlayerService).GetProperty(nameof(PlayerService.Title))!.SetValue(player, "Fixture audiobook");
        player.SetState(PlayerState.Minimized);
        foreach (var expanded in new[] { true, false })
        {
            typeof(SiloPlayer.MainWindow).GetMethod("RememberDesktopSidebarState", Private)!.Invoke(window, [expanded]);
            typeof(SiloPlayer.MainWindow).GetMethod("ApplyResponsiveShellLayout", Private)!.Invoke(window, [false]);
            await Task.Delay(500);
            root.UpdateLayout();
            if (!nav.IsPaneVisible || nav.IsPaneOpen != expanded || mini.Visibility != Visibility.Visible)
                throw new InvalidOperationException("The fixture did not reach the requested pane and audiobook state.");
            var sidebar = expanded ? "expanded" : "collapsed";
            await MediaParityNativeFixture.CaptureAsync(root, $"audiobook-mini-sidebar-{sidebar}.png");
            AssertAudiobookDock(sidebar);
            Program.Log($"PASS: the audiobook mini bar meets the {sidebar} sidebar and reserves only its own space.");
        }
        await SwitchModeAsync(false);
        var videoBounds = Bounds(mini, root);
        if (!ReferenceEquals(mini.Parent, videoDock) || nav.Margin.Bottom != 132
            || Math.Abs(videoBounds.Width - root.ActualWidth) > 1 || Math.Abs(videoBounds.Bottom - root.ActualHeight) > 1)
            throw new InvalidOperationException("The video mini bar must return to its full-width dock after an audiobook.");
        Program.Log("PASS: the video mini bar returns to its full-width dock after audiobook playback.");
        await SwitchModeAsync(true);
        AssertAudiobookDock("collapsed");
        Program.Log("PASS: the audiobook mini bar returns to its content dock after video playback.");
        player.SetState(PlayerState.Idle);
    }

    internal static async Task RunAsync(StackPanel parent)
    {
        var differences = new List<string>();
        var artwork = new Uri(Path.Combine(Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_READER_FIXTURES")!, "audiobook-cover.png"));
        foreach (var width in new[] { 320d, 360d, 460d, 560d, 639d, 640d, 800d, 1440d })
        {
            var mini = new MiniPlayerBar { Width = width };
            parent.Children.Add(mini);
            try
            {
                ((FrameworkElement)mini.FindName("VideoBar")).Visibility = Visibility.Collapsed;
                ((FrameworkElement)mini.FindName("AudiobookBar")).Visibility = Visibility.Visible;
                ((TextBlock)mini.FindName("AudiobookTitleText")).Text = "A Long Audiobook Title to Exercise Responsive Controls";
                ((TextBlock)mini.FindName("AudiobookChapterText")).Text = "Chapter twelve: A Long Chapter Name";
                ((TextBlock)mini.FindName("AudiobookTimeText")).Text = "1:25:30 / 12:08:41";
                typeof(MiniPlayerBar).GetMethod("UpdateAudiobookSkipButtonLabels", Private)!.Invoke(mini, [new SiloPlayer.Core.Models.AppSettings()]);
                var seek = SiloPlayer.App.Services.GetRequiredService<PlayerService>().SeekIntervals;
                ((TextBlock)mini.FindName("SkipBackText")).Text = seek.AudiobookBack.ToString();
                ((TextBlock)mini.FindName("SkipForwardText")).Text = seek.AudiobookForward.ToString();
                ((Image)mini.FindName("AudiobookCoverImage")).Source = new BitmapImage(artwork);
                ((FrameworkElement)mini.FindName("AudiobookCoverPlaceholder")).Visibility = Visibility.Collapsed;
                await LayoutAsync(mini, width);
                typeof(MiniPlayerBar).GetMethod("UpdateResponsiveAudio", Private)!.Invoke(mini, null);
                // Show every tool a book with chapters has (the fixture's player has none), then let the bar lay itself out again.
                // The bar's own size handler hides chapter controls for a book without chapters, so restore them after it.
                void ShowChapterTools()
                {
                    ((FrameworkElement)mini.FindName("AudiobookChaptersButton")).Visibility = Visibility.Visible;
                    var chapterSkips = width >= 640 ? Visibility.Visible : Visibility.Collapsed;
                    ((FrameworkElement)mini.FindName("AudiobookPreviousChapterButton")).Visibility = chapterSkips;
                    ((FrameworkElement)mini.FindName("AudiobookNextChapterButton")).Visibility = chapterSkips;
                    typeof(MiniPlayerBar).GetMethod("UpdateAudiobookRows", Private)?.Invoke(mini, null);
                }
                mini.SizeChanged += (_, _) => ShowChapterTools();
                ShowChapterTools();
                await LayoutAsync(mini, width);
                await LayoutAsync(mini, width);

                var close = (FrameworkElement)mini.FindName("AudiobookCloseButton");
                var tools = (Panel)VisualTreeHelper.GetParent(close);
                var transport = (FrameworkElement)mini.FindName("AudiobookTransportRow");
                var cover = (FrameworkElement)mini.FindName("AudiobookCoverButton");
                var title = (FrameworkElement)mini.FindName("AudiobookTitleText");
                var transportBounds = Bounds(transport, mini);
                var toolsSlot = Slot(tools, mini);
                var bar = new Rect(0, 0, mini.ActualWidth, mini.ActualHeight);
                var visibleTools = tools.Children.OfType<FrameworkElement>().Where(tool => tool.Visibility == Visibility.Visible).ToList();
                var report = new List<string>();
                foreach (var tool in visibleTools)
                {
                    var bounds = Bounds(tool, mini);
                    var name = tool.Name;
                    if (bounds.Left < toolsSlot.Left - .5 || bounds.Right > toolsSlot.Right + .5 || bounds.Top < toolsSlot.Top - .5 || bounds.Bottom > toolsSlot.Bottom + .5)
                        report.Add($"{name} {Fmt(bounds)} is cut by its slot {Fmt(toolsSlot)}");
                    if (bounds.Left < -.5 || bounds.Right > bar.Width + .5 || bounds.Bottom > bar.Height + .5)
                        report.Add($"{name} {Fmt(bounds)} leaves the bar {Fmt(bar)}");
                    if (Overlaps(bounds, transportBounds)) report.Add($"{name} {Fmt(bounds)} overlaps the transport {Fmt(transportBounds)}");
                    if (Overlaps(bounds, Bounds(cover, mini))) report.Add($"{name} {Fmt(bounds)} overlaps the cover");
                }
                if (Overlaps(Slot(title, mini), transportBounds) && Bounds(title, mini).Right > transportBounds.Left + .5)
                    report.Add($"title {Fmt(Bounds(title, mini))} runs under the transport {Fmt(transportBounds)}");
                if (transportBounds.Left < -.5 || transportBounds.Right > bar.Width + .5 || transportBounds.Bottom > bar.Height + .5)
                    report.Add($"transport {Fmt(transportBounds)} leaves the bar {Fmt(bar)}");
                // The bar is exactly as tall as its content plus the 8px bottom padding, and below 640 the tools sit on their own row.
                var contentBottom = visibleTools.Select(tool => Bounds(tool, mini).Bottom).Append(transportBounds.Bottom).Append(Bounds(cover, mini).Bottom).Max();
                if (Math.Abs(mini.ActualHeight - (contentBottom + 8)) > 1.5)
                    report.Add($"bar height {mini.ActualHeight} does not follow its content (bottom {contentBottom:F1} + 8)");
                if (width < 640 && Math.Abs(mini.Height - MiniPlayerBar.AudiobookHeightForWidth(width)) > .5)
                    report.Add($"bar height {mini.Height} differs from AudiobookHeightForWidth {MiniPlayerBar.AudiobookHeightForWidth(width)}");
                if (width < 640 && visibleTools.Any(tool => Bounds(tool, mini).Top < transportBounds.Bottom - .5))
                    report.Add("below 640 the tools must take a second row under the transport");
                if (width >= 1440 && visibleTools.Any(tool => Bounds(tool, mini).Top >= transportBounds.Bottom))
                    report.Add("a wide bar keeps the tools on the transport's row");
                var centreOffset = transportBounds.Left + transportBounds.Width / 2 - bar.Width / 2;
                Program.Log($"TRACE mini {width}: height {mini.ActualHeight}, transport {Fmt(transportBounds)} (centre offset {centreOffset:F1}), tools slot {Fmt(toolsSlot)}, tools {string.Join(", ", visibleTools.Select(tool => $"{tool.Name}={Fmt(Bounds(tool, mini))}"))}.");
                differences.AddRange(report.Select(line => $"{width}: {line}"));
                await MediaParityNativeFixture.CaptureAsync(mini, $"audiobook-mini-{width:0}.png");
            }
            finally { parent.Children.Remove(mini); }
        }
        if (differences.Count > 0) throw new InvalidOperationException(string.Join("\n", differences));
        Program.Log("PASS: AUDIOBOOK_MINI_NARROW the mini bar's tools stay inside the bar and apart from the transport and title at every width.");
    }

    private static async Task LayoutAsync(FrameworkElement element, double width)
    {
        element.Measure(new Size(width, 400));
        element.Arrange(new Rect(0, 0, width, double.IsNaN(element.Height) ? element.DesiredSize.Height : element.Height));
        element.UpdateLayout();
        await Task.Delay(100);
    }

    private static Rect Bounds(FrameworkElement element, UIElement relative)
        => element.TransformToVisual(relative).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    // The rectangle the panel's parent gave it: content outside it is clipped.
    private static Rect Slot(FrameworkElement element, UIElement relative)
    {
        var slot = Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(element);
        var parent = (UIElement)VisualTreeHelper.GetParent(element);
        return parent.TransformToVisual(relative).TransformBounds(slot);
    }

    private static bool Overlaps(Rect a, Rect b)
        => a.Left < b.Right - .5 && b.Left < a.Right - .5 && a.Top < b.Bottom - .5 && b.Top < a.Bottom - .5;

    private static string Fmt(Rect rect) => $"[{rect.Left:F0},{rect.Top:F0} {rect.Width:F0}x{rect.Height:F0}]";
}
