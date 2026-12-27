using System.Collections;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Foundation;
using Windows.System;

// The Full Guide over a lineup of 20,000 channels (selector live-guide): where it opens, what the first answers may not move, the
// keyboard, the column, what fails, a lineup that changes under the viewer, a low window, large text, Arabic, and other scales.
// live-guide-mouse is the same guide under the real mouse, and scroll-smoothness-guide measures it as it moves.
internal static partial class LivePageNativeFixture
{
    private const int ManyChannels = 20_000;
    private const string Opening = "ch-9000";

    private static async Task RunGuideAsync(IServiceProvider provider)
    {
        Lineup = ManyChannels;
        Server.LastChannel = Opening;
        Server.Mode = "available";
        Server.Latency = 30;
        var settings = provider.GetRequiredService<SettingsService>();
        LiveGuidePreferences.Set(settings.Load(), provider.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>().BaseUrl, "first", new() { View = LiveView.Guide });
        settings.Save(settings.Load());
        var clock = provider.GetRequiredService<TvServerClock>();
        clock.Note(ServerNow - DateTimeOffset.UtcNow);
        s_window.ShowMainNavigation();
        await provider.GetRequiredService<LiveTvCapabilityStore>().GetFreshAsync();
        await Task.Delay(300);
        switch (Only)
        {
            case "live-guide-mouse": await GuideMouseAsync(provider); break;
            case "scroll-smoothness-guide": await GuideSmoothnessAsync(provider); break;
            default: await GuideAsync(provider); break;
        }
    }

    private static FrameworkElement LivePageOf(IServiceProvider provider)
        => provider.GetRequiredService<NavigationService>().Frame?.Content as LivePage ?? throw new InvalidOperationException("The Live page is not open.");

    private static async Task<GuideProbe> OpenGuideAsync(IServiceProvider provider)
    {
        // The page is out of the window before it comes back, as when somebody leaves it: it is kept, and learns of both.
        var last = provider.GetRequiredService<NavigationService>().Frame?.Content as LivePage;
        provider.GetRequiredService<NavigationService>().Navigate<Page>();
        if (last != null) await Until(() => !last.IsLoaded, "the page is left");
        await Task.Delay(100);
        provider.GetRequiredService<ILivePage>().Open(null, null);
        await Until(() => provider.GetRequiredService<NavigationService>().Frame?.Content is LivePage { IsLoaded: true } page && GuideProbe.Of(page) is { IsFilled: true }, "the guide is open and filled");
        await Task.Delay(500);
        return GuideProbe.Of(LivePageOf(provider))!;
    }

    private static async Task GuideAsync(IServiceProvider provider)
    {
        var reads = provider.GetRequiredService<TvReadCoordinator>();
        var player = (FakePlayer)provider.GetRequiredService<ILiveChannelPlayer>();
        var settings = provider.GetRequiredService<SettingsService>();
        GuideProbe guide = null!;

        await Part("guide opens", async () =>
        {
            Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.GetRequiredService<ILivePage>().Open(null, null);
            await Until(() => provider.GetRequiredService<NavigationService>().Frame?.Content is LivePage { IsLoaded: true } opening && GuideProbe.Of(opening) != null, "the page opens on the Full Guide");
            await Task.Delay(600);
            var page = LivePageOf(provider);
            guide = GuideProbe.Of(page)!;
            Check(guide.Model.State.Sheet == null && Descendants(guide.Grid).OfType<FrameworkElement>().Any(node => node.GetType().Name == "GuideHeader" && Visible(node)), "each row has its place before the first answer");
            await CaptureAsync(s_root, "live-guide-loading.png");
            var before = GuideRegions(page, guide);
            Server.Hold.SetResult();
            Server.Hold = null;
            await Until(() => guide.IsFilled, "the guide fills");
            await Until(() => Shows(page, "Arrow keys move through the guide. Enter watches the channel. Space shows details."), "and the details beside it");
            await Until(() => Shows(page, "19,500 channels"), "and the channels are counted");
            await Task.Delay(800);
            var after = GuideRegions(page, guide);
            foreach (var (name, was) in before)
                Check(after.TryGetValue(name, out var now) && Near(was, now), $"{name} stands where its place was: {Say(was)} then {(after.TryGetValue(name, out var found) ? Say(found) : "gone")}");
            Check(before.Count >= 10, "all regions were there from the start: " + string.Join(", ", before.Keys));
            await CaptureAsync(s_root, "live-guide-many-1440.png");

            var row = guide.Sheet.IndexOf(Opening)!.Value;
            var at = row * guide.Layout.RowHeight - guide.Scroller.VerticalOffset;
            Check(guide.Sheet.Total > 19_000 && row > 8_000 && Math.Abs(at - (guide.Layout.RowsHeight - guide.Layout.RowHeight) / 2) < 1.5, $"it opens at the channel watched last, in the middle of {guide.Sheet.Total} (row {row}, at {at:0.#})");
            Check(Math.Abs(guide.Layout.X(guide.NowMs) - guide.Scroller.HorizontalOffset - 150) < 4, "with now half an hour in from the channels");
            Check(guide.Model.Selected is { } selected && selected.Row.Channel.Id == Opening && selected.Cell.Contains(guide.NowMs), "and what is on now on that channel is selected");
            Check(Server.Count("guide?") <= 8, $"a few blocks of the lineup are read: {Server.Count("guide?")}");
            Check(GuideCells(page).Count < 500, $"only the programs near the screen are made: {GuideCells(page).Count}");
            CheckTexts(guide, "at the usual size");
        });

        await Part("guide keyboard", async () =>
        {
            guide.Grid.Focus(FocusState.Keyboard);
            await Task.Delay(100);
            var first = guide.Model.Selected!;
            var row = guide.Sheet.IndexOf(first.Row.Channel.Id)!.Value;
            Check(guide.Key(VirtualKey.Down) && SelectedRow() == row + 1 && guide.Model.Selected!.Cell.Contains(guide.NowMs), "Down keeps the time");
            Check(guide.Key(VirtualKey.Up) && guide.Model.Selected!.Cell.Key == first.Cell.Key, "and Up is back at the same program");
            var pageRows = guide.Layout.PageRows;
            Check(guide.Key(VirtualKey.PageDown) && SelectedRow() == row + pageRows, $"Page Down moves by the {pageRows} rows that fit");
            Check(guide.Key(VirtualKey.PageUp) && guide.Model.Selected!.Cell.Key == first.Cell.Key, "and Page Up back");
            var start = first.Cell.StartMs;
            for (var step = 0; step < 8; step++)
            {
                Check(guide.Key(VirtualKey.Right) && guide.Model.Selected!.Cell.StartMs > start, $"Right {step + 1} goes on in time");
                start = guide.Model.Selected!.Cell.StartMs;
                await Task.Delay(30);
            }
            await Task.Delay(400);
            var x = guide.Layout.X(start) - guide.Scroller.HorizontalOffset;
            Check(x >= 0 && x <= guide.Layout.LanesWidth - 80, $"and the program stands in view ({x:0.#})");
            Check(guide.Ring is { Visibility: Visibility.Visible } ring && Math.Abs(Bounds(ring, guide.Root).Left - guide.Column - x) < 4, "inside its ring");
            await CaptureAsync(s_root, "live-guide-walked-1440.png");
            Check(guide.Key(VirtualKey.End) && guide.Model.Selected!.Cell.EndMs >= guide.Layout.TimeAt(guide.Scroller.HorizontalOffset).ToMs - 1, "End goes to the last program on screen");
            // Many pages at once run past what is read: the step waits for its row.
            for (var step = 0; step < 14; step++) guide.Key(VirtualKey.PageDown);
            await Until(() => SelectedRow() == row + 14 * pageRows, $"fourteen pages down lead to row {row + 14 * pageRows}, once it is read");
            await Task.Delay(500);
            Check(guide.IsFilled && guide.Grid.FocusState != FocusState.Unfocused, "which is drawn, and the guide keeps the focus");
            Check(guide.Key(VirtualKey.Home) && !guide.Key(VirtualKey.Home), "Home goes to the channel, and has nowhere to go from there");
            var opened = player.Opened.Count;
            guide.Key(VirtualKey.Enter);
            await Until(() => player.Opened.Count == opened + 1, "Enter watches it");
            Check(guide.Key(VirtualKey.Right) && guide.Key(VirtualKey.Enter), "the star is the next stop, and Enter turns it");
            var starred = guide.Sheet.RowAt(row + 14 * pageRows)!.Channel.Id;
            await Until(() => Server.Written.Contains("PUT favorites/" + starred), "the star is written");
            await Until(() => guide.Sheet.RowOf(starred)?.Channel.Favorite == true, "and shown");
            await Task.Delay(600);
            Check(guide.Grid.FocusState != FocusState.Unfocused, "the focus stays in the guide");

            int? SelectedRow() => guide.Model.Selected is { } selected ? guide.Sheet.IndexOf(selected.Row.Channel.Id) : null;
        });

        await Part("guide comes out from under the channels", async () =>
        {
            // Programs the column cuts say less; as it lets go of them they say all that fits again.
            var now = guide.Layout.X(guide.NowMs) - 150;
            var top = guide.Scroller.VerticalOffset;
            foreach (var by in new[] { 0, 95, 60, 25, -10, -45, 110, 70, 30, -5 })
            {
                guide.GoTo(now + by, top);
                await Until(() => guide.IsFilled && Math.Abs(guide.Scroller.HorizontalOffset - now - by) < 1, $"the view is {by} px from where it was");
                await Task.Delay(300);
                CheckTexts(guide, $"at {by} px");
            }
        });

        await Part("guide live update", async () =>
        {
            guide.GoTo(guide.Layout.X(guide.NowMs) + 700, 9_500 * guide.Layout.RowHeight + 31);
            await Until(() => guide.IsFilled, "another part of the lineup fills");
            await Task.Delay(700);
            guide.Grid.Focus(FocusState.Keyboard);
            var selected = guide.Model.Selected!.Cell.Key;
            var cells = guide.CellsOnScreen();
            foreach (var added in new[] { 0, 3 })
            {
                var watched = guide.ChannelAtTop()!;
                using var watch = new RowWatch(guide, watched);
                Server.Added = added;
                Server.Revision = "rev-added-" + added;
                var asked = Server.Count("guide?");
                reads.Apply(TvFrameKind.Event, "tv.guide_changed", Server.Revision);
                await Until(() => Server.Count("guide?") > asked, "a change of the schedule is read");
                if (added > 0) await Until(() => guide.Sheet.RowAt(0)?.Channel.Id == "ch-20000" || guide.Model.State.Moved?.Shift == added, $"{added} channels came before the others");
                await Task.Delay(900);
                Check(watch.Most < 1.5 && watch.Frames > 20, $"{watched} stands where it was in each of {watch.Frames} frames, whatever row it has (moved by {watch.Most:0.##})" + watch.Story);
                Check(guide.Undrawn == 0, "every row on screen is drawn");
                Check(guide.Model.Selected!.Cell.Key == selected && guide.Grid.FocusState != FocusState.Unfocused, "the selection and the focus stay");
                if (added > 0) continue;
                var now = guide.CellsOnScreen();
                var other = cells.Where(pair => !now.TryGetValue(pair.Key, out var cell) || !ReferenceEquals(cell, pair.Value)).Select(pair => pair.Key).ToList();
                Check(cells.Count > 20 && other.Count == 0, $"and all {cells.Count} programs on screen keep their elements" + (other.Count == 0 ? "" : ", but not " + string.Join(", ", other.Take(12))));
            }
        });

        await Part("guide failure", async () =>
        {
            // One block of rows fails; those around it stay.
            Server.FailGuide = static (offset, _) => offset is >= 12_000 and < 12_050;
            guide.GoTo(guide.Layout.X(guide.NowMs) - 150, 11_996 * guide.Layout.RowHeight);
            await Until(() => Again() != null, "rows that could not be read say so in their place", 25);
            await Task.Delay(300);
            await CaptureAsync(s_root, "live-guide-failed-1440.png");
            Check(guide.Sheet.RowAt(11_998) != null, "and the rows over them are there");
            Server.FailGuide = static (_, _) => false;
            Press(Again()!);
            await Until(() => guide.IsFilled && Again() == null, "Try again reads them");
            // One stretch of time fails: the channels stay.
            guide.GoTo(guide.Scroller.HorizontalOffset, 12_020 * guide.Layout.RowHeight);
            await Until(() => guide.IsFilled, "the middle of the block fills");
            Server.FailGuide = static (_, hours) => hours is >= 40 and < 60;
            guide.GoTo(guide.Layout.X(guide.NowMs + 48L * 3_600_000), guide.Scroller.VerticalOffset);
            await Until(() => Again() != null, "time that could not be read says so in its place", 25);
            await Task.Delay(300);
            await CaptureAsync(s_root, "live-guide-failed-time-1440.png");
            Check(guide.Sheet.RowAt(12_000) != null, "beside its channels");
            var retry = Again()!;
            var button = Bounds(retry, guide.Root);
            Check(button.Top >= GuideLayout.RulerHeight && button.Bottom <= guide.Root.ActualHeight && button.Left >= guide.Column && button.Right <= guide.Root.ActualWidth,
                "the retry button is inside the visible lanes: " + Say(button));
            var hit = retry.TransformToVisual(s_root).TransformPoint(new(retry.ActualWidth / 2, retry.ActualHeight / 2));
            Check(VisualTreeHelper.FindElementsInHostCoordinates(hit, guide.Root).Contains(retry), "the retry button can be hit in the middle of the block");
            Server.FailGuide = static (_, _) => false;
            Press(retry);
            await Until(() => guide.IsFilled && Again() == null, "and is read again too");
            Press(Named<Button>(LivePageOf(provider), "Now"));
            await Task.Delay(600);

            Button? Again() => Descendants(guide.Grid).OfType<Button>().FirstOrDefault(button => button.Content as string == "Try again" && Visible(button));
        });

        await Part("guide column", async () =>
        {
            guide.GoTo(guide.Layout.X(guide.NowMs) - 150, 9_000 * guide.Layout.RowHeight);
            await Until(() => guide.IsFilled, "the guide fills");
            var handle = Descendants(guide.Grid).OfType<Control>().First(node => node.GetType().Name == "GuideColumnHandle");
            var range = (IRangeValueProvider)FrameworkElementAutomationPeer.CreatePeerForElement(handle).GetPattern(PatternInterface.RangeValue);
            var time = guide.Layout.TimeAt(guide.Scroller.HorizontalOffset).FromMs;
            foreach (var width in new[] { 168, 480 })
            {
                range.SetValue(width);
                await Task.Delay(500);
                Check(Math.Abs(guide.Column - width) < .5 && Math.Abs(guide.Layout.TimeAt(guide.Scroller.HorizontalOffset).FromMs - time) < 60_000, $"the column is {width} wide, and the lanes start at the same time");
                Check(Math.Abs(Bounds(handle, guide.Root).Left + 8 - width) < 2, "with its handle on its edge");
                Check(Descendants(guide.Grid).OfType<FrameworkElement>().Where(node => node.GetType().Name == "GuideHeader" && Visible(node)).All(header => Math.Abs(header.ActualWidth - width) < .5), "and every channel as wide");
                await Until(() => settings.Load().LiveGuideColumnWidth == width, "it is remembered");
                if (width == 168)
                {
                    guide.Grid.Focus(FocusState.Keyboard);
                    guide.Key(VirtualKey.Down);
                    guide.Key(VirtualKey.Home);
                    await Task.Delay(400);
                }
                CheckTexts(guide, $"beside a column of {width}");
                await CaptureAsync(s_root, $"live-guide-column-{width}-1440.png");
                guide.Key(VirtualKey.Right);
            }
            handle.Focus(FocusState.Keyboard);
            guide.Grid.GetType().GetMethod("KeepColumn", Any)!.Invoke(guide.Grid, [null]);
            await Task.Delay(300);
            Check(Math.Abs(guide.Column - 304) < .5 && settings.Load().LiveGuideColumnWidth == null, "and it goes back to the usual width");
        });

        await Part("guide colors", async () =>
        {
            var choices = guide.Page;
            choices.SetColorBy(GuideColorBy.None);
            await Task.Delay(400);
            await CaptureAsync(s_root, "live-guide-no-color-1440.png");
            choices.SetColorBy(GuideColorBy.Type);
            // The end of the schedule.
            guide.GoTo(guide.Layout.MaxLeft, guide.Scroller.VerticalOffset);
            await Until(() => guide.IsFilled, "the end of the schedule fills");
            await Task.Delay(500);
            await CaptureAsync(s_root, "live-guide-end-1440.png");
            Check(!Named<Button>(LivePageOf(provider), "Later").IsEnabled, "there is nothing later");
            guide.GoTo(0, guide.Scroller.VerticalOffset);
            await Until(() => guide.IsFilled, "the start of the schedule fills");
            await Task.Delay(500);
            await CaptureAsync(s_root, "live-guide-start-1440.png");
            Check(!Named<Button>(LivePageOf(provider), "Earlier").IsEnabled, "nor anything earlier");
            Press(Named<Button>(LivePageOf(provider), "Now"));
            await Until(() => guide.IsFilled, "and back to now");
        });

        await Part("guide in a low window", async () =>
        {
            await ResizeAsync(1440, 460);
            await Task.Delay(700);
            await CaptureAsync(s_root, "live-guide-low-460.png");
            Check(guide.Layout.RowHeight == 60 && guide.Layout.RowsHeight >= 2 * 60, $"the rows are lower, and {guide.Layout.RowsHeight / 60:0.#} of them fit");
            Check(Scroller(LivePageOf(provider)).ScrollableHeight < 1, "and the page does not scroll");
            CheckTexts(guide, "in a low window");
            await ResizeAsync(1440, 1000);
            await Task.Delay(400);
            Check(guide.Layout.RowHeight == 76, "and as before in a tall one");
        });

        await Part("guide with large text", async () =>
        {
            foreach (var compact in new[] { false, true })
            {
                var prefs = settings.Load();
                prefs.UiTextScale = "x-large";
                settings.Save(prefs);
                try
                {
                    guide = await OpenGuideAsync(provider);
                    if (guide.Page.Choices.CompactRows != compact) guide.Page.SetCompactRows(compact);
                    await Task.Delay(500);
                    await CaptureAsync(s_root, $"live-guide-large-text{(compact ? "-compact" : "")}-1440.png");
                    CheckTexts(guide, "at the largest text" + (compact ? ", compact" : ""));
                }
                finally
                {
                    prefs = settings.Load();
                    prefs.UiTextScale = "default";
                    settings.Save(prefs);
                }
            }
            guide.Page.SetCompactRows(false);
            guide = await OpenGuideAsync(provider);
        });

        await Part("expanded hover card in a low window", async () =>
        {
            var card = guide.Grid.GetType().GetField("_card", Any)!.GetValue(guide.Grid)!;
            try
            {
                await ResizeAsync(1440, 460);
                var index = Server.Added + Enumerable.Range(0, 9001).Count(Listed);
                guide.GoTo(guide.Layout.X(guide.NowMs) - 150, index * guide.Layout.RowHeight);
                await Until(() => guide.IsFilled && guide.Sheet.RowAt(index)?.Channel.Id == "ch-9001", "the news channel is in view");
                await Task.Delay(300);
                var row = guide.Sheet.RowAt(index)!;
                card.GetType().GetMethod("Over", Any)!.Invoke(card, [row, row.CellAt(guide.NowMs), guide.Column + 150]);
                Border? SurfaceOfCard() => card.GetType().GetProperty("Surface", Any)!.GetValue(card) as Border;
                await Until(() => SurfaceOfCard() is { Opacity: 1 } surface && Descendants(surface).OfType<Button>().Any(b => b.Content as string == "More" && Visible(b)), "the card offers the long description");
                var surface = SurfaceOfCard()!;
                var scroll = (ScrollViewer)surface.Child;
                var panel = scroll.Content;
                Press((Button)panel.GetType().GetField("_more", Any)!.GetValue(panel)!);
                Press((Button)panel.GetType().GetField("_credits", Any)!.GetValue(panel)!);
                await Until(() => scroll.ScrollableHeight > 0 && Shows(surface, "Mara Ellison"), "expanded description and credits scroll");
                scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                await Until(() => scroll.VerticalOffset > 0 && scroll.VerticalOffset >= scroll.ScrollableHeight - 1, "the bottom of the card is reachable");
                var bounds = Bounds(surface, s_root);
                Check(bounds.Top >= 0 && bounds.Bottom <= s_root.ActualHeight, "the expanded card stays inside the window");
            }
            finally
            {
                card.GetType().GetMethod("Close", Any)!.Invoke(card, null);
                await ResizeAsync(1440, 1000);
            }
        });

        await Part("guide in Arabic", async () =>
        {
            var before = LocaleService.Shared.Current;
            LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve("ar", ["en-US"], "en-US")));
            try
            {
                await Task.Delay(900);
                await CaptureAsync(s_root, "live-guide-arabic-1440.png");
                var across = guide.Root.TransformToVisual(s_root);
                Check(!Shows(LivePageOf(provider), "Full Guide") && !Shows(LivePageOf(provider), "No listings"), "the page speaks the language that was chosen");
                Check(across.TransformPoint(new(100, 0)).X > across.TransformPoint(default).X && guide.Layout.LanesWidth > 400, "time runs left to right in every language");
                CheckTexts(guide, "in Arabic");
            }
            finally { LocaleService.Shared.Apply(LocaleService.Shared.Create(before.Resolution)); }
            await Task.Delay(500);
        });

        await Part("refused tune in a reopened guide", async () =>
        {
            using var island = new DesktopWindowXamlSource();
            island.Initialize(s_window.AppWindow.Id);
            island.SiteBridge.MoveAndResize(new(0, 0, 1000, 620));
            var host = new Border();
            island.Content = host;
            island.SiteBridge.Show();
            var opening = LiveBrowse.Everything.ReopenGuide().ToString();
            var restore = LiveBrowse.Everything.PickFavorites().ReopenGuide();
            foreach (var move in new[] { "untouched", "tomorrow", "selection", "match", "scroll" })
            {
                using var dock = provider.GetRequiredService<ILivePage>().CreateDock("ch-9006", opening);
                host.Child = (FrameworkElement)dock.View;
                await Until(() => GuideProbe.Of(host) is { IsFilled: true, Model.Selected: not null }, "the reopened guide fills");
                var before = GuideProbe.Of(host)!;
                var model = before.Model;
                var tomorrow = model.Jumps.Single(jump => jump.IsTomorrow);
                if (move == "tomorrow") model.JumpTo(tomorrow);
                if (move == "match")
                {
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(tomorrow.AtMs);
                    model.Show(new GuideMatch(model.Selected!.Row.Channel, "Upcoming", at, at.AddHours(1)));
                }
                if (move is "tomorrow" or "match")
                    await Until(() => before.IsFilled && model.Selected?.Cell.Contains(tomorrow.AtMs) == true, "the new time is selected");
                if (move == "selection")
                {
                    var row = model.Selected!.Row;
                    model.Select(row, row.Cells.First(cell => cell.StartMs > before.NowMs));
                }
                if (move == "scroll")
                {
                    var top = before.Scroller.VerticalOffset;
                    Check(dock.TryHandleKey((int)VirtualKey.PageDown), "the dock takes Page Down");
                    await Until(() => before.Scroller.VerticalOffset > top && before.IsFilled, "the dock scrolls down");
                }
                Check(dock.Browse == opening, move + " left the address unchanged");
                var selected = model.Selected!.Cell.Key;
                var position = (before.Scroller.HorizontalOffset, before.Scroller.VerticalOffset);
                dock.RestoreChannel(Opening, restore);
                if (move == "untouched") Check(dock.Browse == restore.ToString(), "an untouched guide restores the playing list");
                else
                {
                    Check(ReferenceEquals(GuideProbe.Of(host)?.Model, model) && model.Request.ChannelId == Opening && dock.Browse == opening,
                        move + " keeps the grid and follows the playing channel");
                    Check(position == (before.Scroller.HorizontalOffset, before.Scroller.VerticalOffset), move + " keeps the viewport");
                    if (move != "scroll") Check(model.Selected?.Cell.Key == selected, move + " keeps the chosen program");
                }
                host.Child = null;
            }
            island.Content = null;
        });

        // This machine draws at one scale. An island of its own in the window is told another: text, lines and what is held in place
        // are then rounded to other pixels.
        foreach (var scale in new[] { 1.25f, 1.5f })
            await Part($"guide at {scale * 100:0}%", async () =>
            {
                using var dock = provider.GetRequiredService<ILivePage>().CreateDock("ch-9006", null);
                using var island = new DesktopWindowXamlSource();
                island.Initialize(s_window.AppWindow.Id);
                island.SiteBridge.OverrideScale = scale;
                island.SiteBridge.MoveAndResize(new(0, 0, (int)(1000 * scale), (int)(620 * scale)));
                var host = new Border { Child = (FrameworkElement)dock.View, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
                island.Content = host;
                island.SiteBridge.Show();
                await Until(() => host.IsLoaded && GuideProbe.Of(host) is { IsFilled: true }, "the docked guide fills in its island");
                Check(Math.Abs(host.XamlRoot.RasterizationScale - scale) < .01, $"which is drawn at {host.XamlRoot.RasterizationScale:0.##}");
                var docked = GuideProbe.Of(host)!;
                docked.GoTo(docked.Scroller.HorizontalOffset + 333.4, docked.Scroller.VerticalOffset + 40.6);
                await Task.Delay(900);
                await CaptureAsync(host, $"live-guide-scale-{scale * 100:0}.png");
                CheckTexts(docked, $"at {scale * 100:0}%");
                Check(docked.Undrawn == 0, "every row on screen is drawn");
                island.Content = null;
            });

        await Part("retained guide activation", async () =>
        {
            var page = LivePageOf(provider);
            var navigation = provider.GetRequiredService<NavigationService>();
            var clock = provider.GetRequiredService<TvServerClock>();
            var previous = guide.View;
            navigation.Navigate<Page>();
            await Until(() => !page.IsLoaded, "the retained page is inactive");
            clock.Note(ServerNow.AddHours(7) - DateTimeOffset.UtcNow);
            provider.GetRequiredService<ILivePage>().Open(null, null);
            await Until(() => page.IsLoaded && GuideProbe.Of(page) is { } next && next.View != previous, "the stale guide was replaced");
            var replacement = GuideProbe.Of(page)!;
            int Callbacks() => (typeof(LiveChannelFindings).GetField("Changed", Any)!.GetValue(null) as Delegate)?.GetInvocationList()
                .Count(handler => ReferenceEquals(handler.Target, replacement.View)) ?? 0;
            Check(Callbacks() == 1, "one playback finding callback on the replacement");
            navigation.Navigate<Page>();
            await Until(() => !page.IsLoaded, "the replacement is inactive");
            Check(Callbacks() == 0, "no playback finding callbacks while inactive");
            provider.GetRequiredService<ILivePage>().Open(null, null);
            await Until(() => page.IsLoaded, "the page returns");
            Check(Callbacks() == 1, "only one callback on reactivation");

            // Playback covers the retained page without navigating away. The dock changes its saved view.
            void SetShown(bool shown) => typeof(LivePage).GetMethod("SetShown", Any)!.Invoke(page, [shown]);
            SetShown(false);
            using (var dock = provider.GetRequiredService<ILivePage>().CreateDock(Opening, null))
            {
                var browser = ((Border)dock.View).Child;
                var model = (LiveViewModel)browser.GetType().GetField("_model", Any)!.GetValue(browser)!;
                model.PickView(LiveView.OnNow);
            }
            SetShown(true);
            await Until(() => Descendants(page).Any(node => node.GetType().Name == "OnNowView"), "the retained page reloaded the dock's view");
            var onNow = Descendants(page).Single(node => node.GetType().Name == "OnNowView");
            int OnNowCallbacks() => (typeof(LiveChannelFindings).GetField("Changed", Any)!.GetValue(null) as Delegate)?.GetInvocationList()
                .Count(handler => ReferenceEquals(handler.Target, onNow)) ?? 0;
            Check(OnNowCallbacks() == 1, "one callback after switching to On Now during activation");
            SetShown(false);
            Check(OnNowCallbacks() == 0, "no On Now callback while the page is covered");
        });
    }

    /// <summary>The guide's main regions, by where each starts and how large it is.</summary>
    private static Dictionary<string, Rect> GuideRegions(FrameworkElement page, GuideProbe guide)
    {
        var regions = new Dictionary<string, Rect>();
        void Add(string name, FrameworkElement? element) { if (element != null && Visible(element)) regions[name] = Bounds(element, page); }
        Add("the title", Descendants(page).OfType<TextBlock>().FirstOrDefault(text => text.Text == "Live"));
        Add("the search", Descendants(page).OfType<TextBox>().FirstOrDefault());
        foreach (var name in new[] { "Earlier", "Now", "Later", "Color by", "Compact rows", "Details panel" }) Add(name, ByStart(page, name));
        Add("the grid", guide.Grid);
        Add("the details", (FrameworkElement?)guide.View.GetType().GetField("_aside", Any)!.GetValue(guide.View));
        Add("the word Channel", Descendants(guide.Grid).OfType<TextBlock>().FirstOrDefault(text => text.Text == "CHANNEL"));
        Add("the column's handle", Descendants(guide.Grid).OfType<FrameworkElement>().FirstOrDefault(node => node.GetType().Name == "GuideColumnHandle"));
        return regions;
    }

    /// <summary>No text of a program or a channel is drawn past the upper or lower edge of its place, or over what stands beside it.</summary>
    private static void CheckTexts(GuideProbe guide, string when)
    {
        var (good, seen, full) = (true, 0, true);
        foreach (var place in Descendants(guide.Grid).OfType<FrameworkElement>().Where(node => node.GetType().Name is "GuideCellShape" or "GuideHeader" && Visible(node)))
        {
            var on = Bounds(place, guide.Root);
            if (on.Bottom < 36 || on.Top > guide.Root.ActualHeight || on.Right < 0 || on.Left > guide.Root.ActualWidth) continue;
            foreach (var text in Descendants(place).OfType<TextBlock>().Where(text => Visible(text) && text.Text.Length > 0))
            {
                var at = Bounds(text, place);
                // Texts that are not shown for want of room are put far away.
                if (at.Top < -1000) continue;
                seen++;
                // Of a program that is not under the column, a line is cut only where its place ends.
                if (text.IsTextTrimmed && text.MaxLines == 1 && place.GetType().Name == "GuideCellShape" && on.Left >= guide.Column)
                {
                    var end = Descendants(place).OfType<FrameworkElement>().Where(other => other is TextBlock && Visible(other)).Select(other => Bounds(other, place))
                        .Where(other => other.Top < at.Bottom && other.Bottom > at.Top).Max(other => other.Right);
                    if (place.ActualWidth - end > 10 + 3 * text.FontSize)
                    {
                        full = false;
                        Program.Log($"INFO: \"{text.Text}\" is cut at {end:0} in a place of {place.ActualWidth:0}");
                    }
                }
                if (at.Top >= -.75 && at.Bottom <= place.ActualHeight + .75 && (place.GetType().Name == "GuideCellShape" || at.Right <= place.ActualWidth + .75)) continue;
                good = false;
                Program.Log($"INFO: \"{text.Text}\" at {Say(at)} runs out of its {place.GetType().Name} of {place.ActualWidth:0}x{place.ActualHeight:0}");
            }
        }
        Check(good && seen > 20, $"no text of the {seen} on screen runs out of its place {when}");
        Check(full, $"and none is cut where there is room {when}");
    }

    /// <summary>The guide on a page, and what its fixtures read of it.</summary>
    private sealed class GuideProbe
    {
        private static PropertyInfo? s_row, s_index, s_header;
        private readonly FieldInfo _layout, _byRow, _drawing;

        private GuideProbe(FrameworkElement view)
        {
            View = view;
            Grid = (Control)view.GetType().GetProperty("Guide", Any)!.GetValue(view)!;
            Model = (FullGuideViewModel)view.GetType().GetProperty("Model", Any)!.GetValue(view)!;
            Page = (LiveViewModel)view.GetType().GetField("_page", Any)!.GetValue(view)!;
            var type = Grid.GetType();
            (_layout, _byRow, _drawing) = (type.GetField("_layout", Any)!, type.GetField("_byRow", Any)!, type.GetField("_drawing", Any)!);
            Scroller = (ScrollViewer)type.GetField("_scroller", Any)!.GetValue(Grid)!;
            Root = (FrameworkElement)type.GetField("_root", Any)!.GetValue(Grid)!;
            Ring = (FrameworkElement)type.GetField("_ring", Any)!.GetValue(Grid)!;
        }

        internal static GuideProbe? Of(FrameworkElement page) => Descendants(page).OfType<FrameworkElement>().FirstOrDefault(node => node.GetType().Name == "GuideView") is { } view ? new(view) : null;

        internal readonly FrameworkElement View, Root, Ring;
        internal readonly Control Grid;
        internal readonly FullGuideViewModel Model;
        internal readonly LiveViewModel Page;
        internal readonly ScrollViewer Scroller;
        internal GuideLayout Layout => (GuideLayout)_layout.GetValue(Grid)!;
        internal GuideSheet Sheet => Model.State.Sheet ?? throw new InvalidOperationException("The guide has no rows.");
        internal double Column => (double)_drawing.FieldType.GetProperty("ColumnWidth", Any)!.GetValue(_drawing.GetValue(Grid))!;
        internal long NowMs => Model.Now.ToUnixTimeMilliseconds();

        internal bool Key(VirtualKey key) => (bool)Grid.GetType().GetMethod("Key", Any)!.Invoke(Grid, [key])!;
        internal void GoTo(double left, double top) => Grid.GetType().GetMethod("MoveView", Any)!.Invoke(Grid, [left, top]);

        /// <summary>The rows drawn: each one's place in the list, what it shows (null for a place), and its channel's element.</summary>
        internal IEnumerable<(int Index, GuideRow? Row, FrameworkElement Header, object Shape)> Rows()
        {
            foreach (var shape in ((IDictionary)_byRow.GetValue(Grid)!).Values)
            {
                s_row ??= shape!.GetType().GetProperty("Row", Any)!;
                s_index ??= shape!.GetType().GetProperty("Index", Any)!;
                s_header ??= shape!.GetType().GetProperty("Header", Any)!;
                yield return ((int)s_index.GetValue(shape)!, (GuideRow?)s_row.GetValue(shape), (FrameworkElement)s_header.GetValue(shape)!, shape!);
            }
        }

        private GuideRange OnScreen => Layout.RowsAt(Scroller.VerticalOffset, Model.State.Sheet?.Total ?? 0);

        /// <summary>Every row on screen is read, for the time on screen, and drawn.</summary>
        internal bool IsFilled
        {
            get
            {
                if (Model.State.Sheet is not { Total: > 0 } sheet || OnScreen is not { To: >= 0 } rows) return false;
                var time = Layout.TimeAt(Scroller.HorizontalOffset);
                for (var row = rows.From; row <= rows.To; row++)
                    if (sheet.BlockAt(row) is not { } block || block.Held.FromMs > Math.Max(time.FromMs, Model.Frame.MinMs) || block.Held.ToMs < Math.Min(time.ToMs, Model.Frame.MaxMs)) return false;
                return Undrawn == 0;
            }
        }

        /// <summary>How many rows on screen are read and not drawn.</summary>
        internal int Undrawn
        {
            get
            {
                if (Model.State.Sheet is not { } sheet || OnScreen is not { To: >= 0 } rows) return 0;
                var drawn = Rows().Where(row => row.Row != null).Select(row => row.Index).ToHashSet();
                return Enumerable.Range(rows.From, rows.To - rows.From + 1).Count(row => sheet.RowAt(row) != null && !drawn.Contains(row));
            }
        }

        internal string? ChannelAtTop() => Sheet.RowAt(OnScreen.From + 1)?.Channel.Id;

        /// <summary>Where a channel's element stands in the view; null when it is not drawn.</summary>
        internal double? TopOf(string channelId)
            => Rows().FirstOrDefault(row => row.Row?.Channel.Id == channelId) is { Header: { } header } ? header.TransformToVisual(Root).TransformPoint(default).Y : null;

        /// <summary>The elements of the programs on screen, by channel and program.</summary>
        internal Dictionary<string, object> CellsOnScreen()
        {
            var found = new Dictionary<string, object>();
            var rows = OnScreen;
            foreach (var (index, row, _, shape) in Rows())
            {
                if (row == null || index < rows.From || index > rows.To) continue;
                var lane = shape.GetType().GetProperty("Lane", Any)!.GetValue(shape)!;
                foreach (var cell in (IEnumerable)lane.GetType().GetProperty("Cells", Any)!.GetValue(lane)!)
                {
                    var program = (GuideCell)cell!.GetType().GetProperty("Cell", Any)!.GetValue(cell)!;
                    if (Layout.X(program.EndMs) > Scroller.HorizontalOffset && Layout.X(program.StartMs) < Scroller.HorizontalOffset + Layout.LanesWidth) found[row.Channel.Id + " " + program.Key] = cell;
                }
            }
            return found;
        }

        /// <summary>The middle of what is in view of a program, in the window.</summary>
        internal Point PointOf(string channelId, GuideCell cell)
        {
            var (left, right) = (Math.Max(0, Layout.X(cell.StartMs) - Scroller.HorizontalOffset), Math.Min(Layout.LanesWidth, Layout.X(cell.EndMs) - Scroller.HorizontalOffset));
            return PointIn(channelId, Column + (left + right) / 2);
        }

        internal Point PointIn(string channelId, double x)
            => Root.TransformToVisual(s_root).TransformPoint(new(x, 36 + (Sheet.IndexOf(channelId)!.Value + .5) * Layout.RowHeight - Scroller.VerticalOffset));
    }

    /// <summary>Looks each frame at where a channel stands.</summary>
    private sealed class RowWatch : IDisposable
    {
        private readonly GuideProbe _guide;
        private readonly string _channel;
        private readonly double _was;
        private readonly List<string> _story = [];

        internal RowWatch(GuideProbe guide, string channel)
        {
            (_guide, _channel, _was) = (guide, channel, guide.TopOf(channel) ?? double.NaN);
            CompositionTarget.Rendering += Look;
        }

        internal int Frames { get; private set; }
        internal double Most { get; private set; }
        internal string Story => _story.Count == 0 ? "" : ": " + string.Join(", ", _story.Take(8));

        private void Look(object? sender, object args)
        {
            Frames++;
            var off = _guide.TopOf(_channel) is { } top ? Math.Abs(top - _was) : 10_000;
            if (off > Most) Most = off;
            if (off >= 1.5) _story.Add($"frame {Frames} by {off:0.#}");
        }

        public void Dispose() => CompositionTarget.Rendering -= Look;
    }
}
