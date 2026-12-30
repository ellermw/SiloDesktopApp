using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin;

internal static partial class AdminDashboardNativeFixture
{
    /// <summary>
    /// WebUI #5702: the Health Strip sizes its columns by its own card width. The synthetic server
    /// reports one error cell (Errors, 2) and one warning cell (Nodes, 1/2). A full-width strip shows
    /// six columns in the fixed order; a half-width strip (span 6) wraps to three columns, scrolls
    /// inside its one-row card, shows the error cell first and then the warning cell, and keeps every
    /// value whole. Below the fixed-row layout the order stays the usual one.
    /// </summary>
    private static async Task HealthStripAsync(Window window, Server server, DashboardMemoryLayoutCache cache)
    {
        server.PersistLayout = true;
        server.LayoutETag = "\"H1\"";
        server.StoredLayout = """{"version":1,"entries":[{"id":"health-strip","span":12,"rows":1},{"id":"users","span":6,"rows":3}]}""";
        try
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
            var (frame, page) = OpenDashboard(window);
            var scale = frame.XamlRoot?.RasterizationScale ?? 1;
            void ResizeLogical(int width, int height) => window.AppWindow.ResizeClient(
                new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
            ResizeLogical(1440, 900);
            page.ViewportWidthOverride = 1440;
            await Until(() => page.LayoutSync?.IsLoaded == true && page.Store?.HasDashboardData == true);
            await (page.Store?.RefreshDashboardAsync(manual: true) ?? Task.CompletedTask);
            await Task.Delay(700);
            Check(page.PlacedWidgets().Select(w => w.Id).SequenceEqual(["health-strip", "users"]), "health-strip adopts the stored layout");

            var errors = DashboardText.T("web.admin.dashboard.widgets.healthStrip.errors24h");
            var nodes = DashboardText.T("web.admin.dashboard.widgets.healthStrip.nodes");
            var version = DashboardText.T("web.admin.dashboard.widgets.healthStrip.version");

            async Task<(string Label, int Column, int Row)[]> CellsAsync(string label, int expectedColumns, bool expectScroller, bool wholeValues = true)
            {
                await Task.Delay(700);
                var strip = WidgetFrame(page, DashboardRegistry.HealthStrip);
                var cells = Descendants(strip).OfType<Grid>().FirstOrDefault(grid => grid.ColumnDefinitions.Count >= 2 && grid.Children.Count == 6);
                if (cells == null) { Check(false, $"health-strip {label} renders its six cells"); return []; }
                Check(cells.ColumnDefinitions.Count == expectedColumns, $"health-strip {label} uses {expectedColumns} columns (has {cells.ColumnDefinitions.Count})");
                var scroller = Descendants(strip).OfType<ScrollViewer>().FirstOrDefault();
                Check((scroller != null) == expectScroller, $"health-strip {label} {(expectScroller ? "scrolls inside its card" : "does not scroll")}");
                var placed = cells.Children.OfType<FrameworkElement>()
                    .Select(cell => (Label: Descendants(cell).OfType<TextBlock>().First().Text, Column: Grid.GetColumn(cell), Row: Grid.GetRow(cell)))
                    .OrderBy(cell => cell.Row).ThenBy(cell => cell.Column).ToArray();
                var values = Descendants(cells).OfType<TextBlock>().Where(text => text.FontSize == 15).ToArray();
                var trimmed = string.Join(", ", values.Where(text => text.IsTextTrimmed).Select(text => text.Text));
                // A full-width strip at a 1024px window keeps six columns like the WebUI (42rem is enough for them); its long values truncate with a tooltip there, as on the web.
                if (wholeValues) Check(values.Length == 6 && values.All(text => !text.IsTextTrimmed), $"health-strip {label} shows every value whole (trimmed: {trimmed})");
                else Program.Log($"TRACE health-strip {label}: trimmed values with a tooltip: {trimmed}");
                if (scroller != null)
                {
                    // The first line is whole inside the scroller's viewport, with the card's vertical padding.
                    var firstRow = cells.Children.OfType<FrameworkElement>().Where(cell => Grid.GetRow(cell) == 0).ToArray();
                    var top = firstRow.Min(cell => cell.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y);
                    var bottom = firstRow.Max(cell => cell.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, cell.ActualHeight)).Y);
                    Check(top >= 0 && bottom <= scroller.ViewportHeight + 0.5, $"health-strip {label} keeps its first line of cells whole ({top:0.#}-{bottom:0.#} of {scroller.ViewportHeight:0.#}px)");
                    Check(scroller.ScrollableHeight > 0, $"health-strip {label} has a second line to scroll to ({scroller.ScrollableHeight:0.#}px)");
                }
                Program.Log($"TRACE health-strip {label}: order={string.Join(" | ", placed.Select(cell => $"{cell.Label}@{cell.Row},{cell.Column}"))}");
                return placed;
            }

            var wide = await CellsAsync("span12-1440", 6, expectScroller: false);
            Check(wide.Length == 6 && wide[0].Label == version && wide[^1].Label == errors, "health-strip full width keeps the fixed order (Version first, Errors last)");
            await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), "health-strip-span12-1440.png");

            page.LayoutSync!.ResizeWidget(DashboardRegistry.HealthStrip, 6, 1);
            var half = await CellsAsync("span6-1440", 3, expectScroller: true);
            Check(half.Length == 6 && half[0].Label == errors && half[1].Label == nodes && half[2].Label == version,
                "health-strip half width shows the error cell first, then the warning cell, then the rest in their usual order");
            await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), "health-strip-span6-1440.png");

            // Scrolling reaches the second line, which holds the healthy cells.
            var scrollView = Descendants(WidgetFrame(page, DashboardRegistry.HealthStrip)).OfType<ScrollViewer>().First();
            scrollView.ChangeView(null, scrollView.ScrollableHeight, null, true);
            await Task.Delay(400);
            await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), "health-strip-span6-1440-scrolled.png");

            page.LayoutSync.ResizeWidget(DashboardRegistry.HealthStrip, 12, 1);
            await CellsAsync("span12-1440-again", 6, expectScroller: false);

            // Below the fixed-row layout the rows are content-sized: three columns, then two, in the usual order.
            foreach (var (width, columns) in new[] { (800, 3), (560, 2) })
            {
                ResizeLogical(width, 900);
                page.ViewportWidthOverride = width;
                await Task.Delay(500);
                var cells = await CellsAsync($"viewport{width}", columns, expectScroller: false);
                Check(cells.Length == 6 && cells[0].Label == version && cells[^1].Label == errors, $"health-strip at {width}px keeps the usual order");
                await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), $"health-strip-viewport{width}.png");
            }

            // 1024px: a full-width strip still has 42rem of card.
            ResizeLogical(1024, 768);
            page.ViewportWidthOverride = 1024;
            await CellsAsync("span12-1024", 6, expectScroller: false, wholeValues: false);
            await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), "health-strip-span12-1024.png");

            async Task OpenHeldAsync(int width)
            {
                window.Content = null;
                await Task.Delay(300);
                // What an earlier visit read would show at once: this one starts with nothing.
                var visits = typeof(DashboardDataStore).Assembly.GetType("SiloPlayer.Core.Services.Admin.DashboardQueryCache")!.GetField("Caches", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
                visits.GetType().GetMethod("Clear")!.Invoke(visits, null);
                server.HoldStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ResizeLogical(width, 900);
                (_, page) = OpenDashboard(window);
                page.ViewportWidthOverride = width;
                await Until(() => page.LayoutSync?.IsLoaded == true && page.PlacedWidgets().Any(w => w.Id == "health-strip"));
                await Task.Delay(600);
                Check(page.Store?.Get(DashboardDataStore.Status).IsFetching == true && !HasText(version), $"health-strip at {width}px is still loading");
            }

            bool HasText(string value) => Descendants(WidgetFrame(page, DashboardRegistry.HealthStrip)).OfType<TextBlock>().Any(text => text.Text == value);
            ScrollViewer? StripScroller() => Descendants(WidgetFrame(page, DashboardRegistry.HealthStrip)).OfType<ScrollViewer>().FirstOrDefault();

            // A scroll attempted before the first response must not hide the promoted alerts.
            await OpenHeldAsync(1440);
            page.LayoutSync!.ResizeWidget(DashboardRegistry.HealthStrip, 6, 1);
            await Until(() => Descendants(WidgetFrame(page, DashboardRegistry.HealthStrip)).OfType<Grid>().Any(grid => grid.ColumnDefinitions.Count == 3 && grid.Children.Count is 3 or 6));
            var pending = StripScroller();
            pending?.ChangeView(null, pending.ScrollableHeight, null, true);
            await Task.Delay(400);
            Check(pending == null || pending.VerticalOffset == 0, "health-strip placeholders do not scroll");
            server.HoldStatus!.TrySetResult(); server.HoldStatus = null;
            await Until(() => HasText(version));
            var alerts = await CellsAsync("span6-after-loading", 3, expectScroller: true);
            Check(alerts.Length == 6 && alerts[0].Label == errors && alerts[1].Label == nodes && StripScroller()?.VerticalOffset == 0,
                "health-strip opens on the promoted alerts after loading");
            var populated = StripScroller()!;
            populated.ChangeView(null, populated.ScrollableHeight, null, true);
            await Until(() => populated.VerticalOffset > 0);
            server.DirtyBuild = true;
            await page.Store!.FetchAsync(DashboardDataStore.Build);
            var dirtyBuild = DashboardText.T("web.admin.dashboard.widgets.healthStrip.dirtyBuild");
            await Until(() => HasText(dirtyBuild) && StripScroller()?.VerticalOffset > 0);
            Check(HasText(dirtyBuild) && StripScroller()?.VerticalOffset > 0, "health-strip keeps the scroll position across populated refreshes");
            server.DirtyBuild = false;
            page.LayoutSync.ResizeWidget(DashboardRegistry.HealthStrip, 12, 1);

            // Official #6425: where the cells stack, the strip is as tall while it loads, and with its message after a failure, as when it is loaded.
            foreach (var width in new[] { 800, 560 })
            {
                await OpenHeldAsync(width);
                double Height() => WidgetFrame(page, DashboardRegistry.HealthStrip).ActualHeight;
                var loading = Height();
                await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), $"health-strip-loading-{width}.png");
                server.HoldStatus!.TrySetResult(); server.HoldStatus = null;
                await Until(() => HasText(version));
                await Task.Delay(400);
                var loaded = Height();

                async Task CheckHeightAsync(string key, string expected)
                {
                    await page.Store!.FetchAsync(key);
                    await Until(() => HasText(expected));
                    WidgetFrame(page, DashboardRegistry.HealthStrip).UpdateLayout();
                    Check(HasText(expected) && Math.Abs(Height() - loading) < 1, $"health-strip at {width}px with {expected}: loading {loading:0.#}, loaded {Height():0.#}");
                }

                server.RestartRequired = true;
                await CheckHeightAsync(DashboardDataStore.Status, DashboardText.T("web.admin.dashboard.widgets.healthStrip.restartRequired"));
                server.RestartRequired = false;
                server.HealthJson = """{"postgres":{"configured":true,"ok":false},"redis":{"configured":true,"ok":true},"errors_24h":2,"warnings_24h":5}""";
                await CheckHeightAsync(DashboardDataStore.Status, DashboardText.T("web.admin.dashboard.widgets.healthStrip.unreachable"));
                server.HealthJson = "null";
                await CheckHeightAsync(DashboardDataStore.Status, DashboardFormat.Dash);
                server.HealthJson = Server.DefaultHealth;
                await page.Store!.FetchAsync(DashboardDataStore.Status);
                server.DirtyBuild = true;
                await CheckHeightAsync(DashboardDataStore.Build, dirtyBuild);
                server.DirtyBuild = false;
                await page.Store.FetchAsync(DashboardDataStore.Build);

                server.FailStatus = true;
                await (page.Store?.RefreshDashboardAsync(manual: true) ?? Task.CompletedTask);
                await Until(() => HasText(DashboardText.T("web.admin.dashboard.widgets.healthStrip.loadFailed")));
                await Task.Delay(400);
                var failed = Height();
                await CaptureAsync(WidgetFrame(page, DashboardRegistry.HealthStrip), $"health-strip-failed-{width}.png");
                server.FailStatus = false;
                Check(loaded > 100 && Math.Abs(loading - loaded) < 1 && Math.Abs(failed - loaded) < 1, $"health-strip at {width}px keeps its height: loading {loading:0.#}, loaded {loaded:0.#}, failed {failed:0.#}");
            }

            ResizeLogical(1440, 900);
            page.ViewportWidthOverride = 1440;
            window.Content = null;
            await Task.Delay(300);
        }
        finally
        {
            server.HoldStatus?.TrySetResult(); server.HoldStatus = null; server.FailStatus = false;
            server.RestartRequired = false; server.DirtyBuild = false; server.HealthJson = Server.DefaultHealth;
            cache.Clear(DashboardLayoutSync.Scope("https://fixture.invalid", "1"));
            server.PersistLayout = false;
            server.StoredLayout = null;
            server.LayoutETag = "\"L1\"";
        }
    }
}
