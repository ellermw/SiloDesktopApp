using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

// The actual person page's "Not in library" list (official #6929) against an isolated wire.
internal static class PersonMissingTitlesNativeFixture
{
    private const int FirstTitles = 12;

    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://person-missing.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
        var people = new PeopleApi(client); var catalog = new CatalogApi(client); var settings = new SettingsApi(client);
        var clock = new StatusClock();
        var requests = new RequestsApi(client, auth, clock);
        var localSettings = new SettingsService(Path.Combine(Program.ResultDirectory, "person-missing-settings"));
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "person-missing-images"));
        var frame = new Frame();
        var owner = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] }; owner.Children.Add(frame);
        var navigation = new NavigationService { Frame = frame };
        var window = new Window { Content = owner };
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(AuthService)] = auth, [typeof(SiloApiClient)] = client, [typeof(PeopleApi)] = people,
            [typeof(CatalogApi)] = catalog, [typeof(RequestsApi)] = requests, [typeof(HttpClient)] = http, [typeof(ImageService)] = images,
            [typeof(UICustomizationService)] = new UICustomizationService(settings), [typeof(NavigationService)] = navigation,
            [typeof(ToastService)] = new ToastService(), [typeof(SettingsService)] = localSettings,
        }, () => new PersonDetailViewModel(people, catalog, client)));
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900)); window.AppWindow.Show(false); await Task.Delay(150);
            PersonDetailPage Page() => (PersonDetailPage)frame.Content;
            T Named<T>(string name) where T : class => (T)Page().FindName(name);
            async Task<PersonDetailPage> Open(string id)
            {
                navigation.Navigate<PersonDetailPage>(id);
                await Until(() => frame.Content is PersonDetailPage page && page.ViewModel.Person?.Id == id && !page.ViewModel.IsLoading && !page.ViewModel.IsLoadingFilmography, "person " + id);
                await Task.Delay(120); Page().UpdateLayout(); return Page();
            }
            async Task Resize(int width, int height = 900)
            {
                var scale = owner.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
                await Task.Delay(200);
            }
            Windows.Foundation.Rect Bounds(FrameworkElement element)
            {
                Page().UpdateLayout();
                var at = element.TransformToVisual((UIElement)Page().Content).TransformPoint(default);
                return new(Math.Round(at.X, 1), Math.Round(at.Y, 1), Math.Round(element.ActualWidth, 1), Math.Round(element.ActualHeight, 1));
            }
            string Header() => string.Join(" | ", new[] { "FilmographyTitle", "FilterAllButton", "FilterSeriesButton", "FilmographyHeader" }.Select(name => Bounds(Named<FrameworkElement>(name)).ToString()));
            Border Switch() => Named<Border>("FilmographyViewSwitch");
            ItemsRepeater Repeater() => Named<ItemsRepeater>("MissingRepeater");
            FrameworkElement? Card(int index) => (Repeater().TryGetElement(index) as ContentControl)?.Content as FrameworkElement;
            bool HasAction(int index, string name) => Card(index) is Grid card && Descendants<Button>(card).Any(button =>
                button.IsEnabled && AutomationProperties.GetName(button).Contains(name, StringComparison.OrdinalIgnoreCase));
            bool HasText(int index, string text) => Card(index) is Grid card && Descendants<TextBlock>(card).Any(block => block.Text == text);
            async Task RefreshStatus()
            {
                requests.InvalidateStatus();
                await requests.GetStatusAsync();
            }
            int Slots() => (Repeater().ItemsSource as System.Collections.ICollection)?.Count ?? 0;
            string Places(int columns) => string.Join(" | ", new[] { 0, 1, columns, columns + 1 }.Select(index =>
            {
                var at = Bounds((FrameworkElement)Repeater().TryGetElement(index)!); return $"{at.X},{at.Y},{at.Width}";
            }));
            int Columns() { Page().UpdateLayout(); var top = Bounds((FrameworkElement)Repeater().TryGetElement(0)!).Y; var count = 1; while (Bounds((FrameworkElement)Repeater().TryGetElement(count)!).Y == top) count++; return count; }
            void Show(bool missing) => Toggle(Named<ToggleButton>(missing ? "MissingViewButton" : "LibraryViewButton"));
            bool Visible(string name) => Named<FrameworkElement>(name).Visibility == Visibility.Visible;
            Task Capture(string name) => MediaParityNativeFixture.CaptureAsync(owner, name + ".png");
            async Task ToEnd()
            {
                var scroller = Named<ScrollViewer>("ContentScroll");
                for (var attempt = 0; attempt < 3; attempt++) { scroller.UpdateLayout(); scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(120); }
            }

            foreach (var width in new[] { 1440, 500 })
            {
                await Resize(width);

                // The switch's place is reserved while the capability is read: nothing moves when it arrives.
                people.InvalidateMissingTitlesCapability();
                wire.CapabilityGate = Gate();
                var id = "ada-" + width;
                var page = await Open(id);
                Check(Switch().Visibility == Visibility.Visible && Switch().Opacity == 0 && !Switch().IsHitTestVisible && !Named<ToggleButton>("MissingViewButton").IsEnabled,
                    $"{width}: the switch must keep its place, unreachable, while the capability is read.");
                var before = Header();
                wire.CapabilityGate.TrySetResult(); wire.CapabilityGate = null;
                await Until(() => Switch().Opacity == 1, "switch shown");
                Check(Header() == before, $"{width}: the heading or filters moved when the capability arrived: {before} -> {Header()}");
                Check(Named<ToggleButton>("LibraryViewButton").IsChecked == true && Visible("LibraryFilmography") && !Visible("MissingFilmography") && wire.ListReads(id) == 0,
                    $"{width}: a new person must start on In library without reading the other list.");
                await Capture($"person-missing-library-{width}");

                // Loading cards, then titles in the same places.
                wire.FirstGate = Gate(); wire.MoreGate = Gate(); wire.MoreFails = true;
                var headerShown = Header();
                Show(true);
                await Until(() => Slots() == 18 && Card(0) != null, "loading cards");
                await Task.Delay(100);
                Check(Header() == headerShown && !Visible("LibraryFilmography") && Visible("MissingRepeater"), $"{width}: switching views must swap in place under the same header.");
                var columns = Columns();
                var placeholderPlaces = Places(columns);
                var placeholder = (FrameworkElement)Card(0)!;
                Check(!Descendants<TextBlock>(placeholder).Any() && Descendants<SkeletonBox>(placeholder).Count() == 3, $"{width}: loading cards must be skeletons.");
                var placeholderSize = Bounds(placeholder);
                await Capture($"person-missing-loading-{width}");
                wire.FirstGate.TrySetResult(); wire.FirstGate = null;
                await Until(() => Slots() >= FirstTitles && Card(0) is Grid, "first titles");
                await Task.Delay(150);
                Check(Places(columns) == placeholderPlaces, $"{width}: cards moved when the titles arrived: {placeholderPlaces} -> {Places(columns)}");
                var first = (FrameworkElement)Card(0)!;
                var firstSize = Bounds(first);
                Check(firstSize.Width == placeholderSize.Width && Math.Abs(firstSize.Height - placeholderSize.Height) <= 1,
                    $"{width}: a loading card must be the size of a loaded one: {placeholderSize} / {firstSize}");
                var roles = Descendants<TextBlock>(first).Single(text => text.Text == "Ada (voice), Director");
                Check(ToolTipService.GetToolTip(roles) as string == "Ada (voice), Director" && roles.TextTrimming == TextTrimming.CharacterEllipsis, $"{width}: roles must be one trimmed line with the full text as its tooltip.");
                var slotHeight = ((FrameworkElement)Repeater().TryGetElement(0)!).ActualHeight;
                Check(roles.TransformToVisual(first).TransformPoint(default).Y + roles.ActualHeight <= slotHeight + 1, $"{width}: the roles line is cut off by the card's slot.");
                var request = Button(first, "Request Missing 1");
                request.Focus(FocusState.Keyboard);
                await Until(() => request.Opacity == 1, "request button revealed");
                await Capture($"person-missing-loaded-{width}");

                // A failed further page keeps the titles and offers Try again; the retry appends without re-flowing.
                await ToEnd();
                await Until(() => wire.MoreReads(id) >= 1, "next page asked");
                wire.MoreGate.TrySetResult(); wire.MoreGate = null;
                await Until(() => Visible("MissingMorePanel"), "next page failed");
                Check(Slots() == FirstTitles, $"{width}: a failed page must keep exactly the loaded titles, not {Slots()} cards.");
                var reads = wire.MoreReads(id);
                await ToEnd();
                Check(wire.MoreReads(id) == reads, $"{width}: a failed page must wait for Try again.");
                await Capture($"person-missing-more-failed-{width}");
                wire.MoreFails = false;
                var kept = Card(FirstTitles - 1);
                Windows.Foundation.Point InGrid() => ((UIElement)Repeater().TryGetElement(FirstTitles - 1)!).TransformToVisual(Repeater()).TransformPoint(default);
                var keptAt = InGrid();
                Invoke(Named<Button>("MissingMoreRetryButton"));
                await Until(() => Slots() == FirstTitles + 3 && !Visible("MissingMorePanel"), "next page appended");
                await Task.Delay(150); Page().UpdateLayout();
                Check(ReferenceEquals(Card(FirstTitles - 1), kept) && InGrid() == keptAt,
                    $"{width}: a further page must append under the shown cards without rebuilding or moving them in the grid: {keptAt} -> {InGrid()}.");

                // Empty, unlinked and a failed first load.
                foreach (var (name, message) in new[] { ("empty", "No titles to show outside the library."), ("unlinked", "This person isn't linked to TMDB, so titles outside the library can't be listed.") })
                {
                    await Open($"{name}-{width}");
                    await Until(() => Switch().Opacity == 1, "switch");
                    Show(true);
                    await Until(() => Visible("MissingEmptyText"), name + " message");
                    Check(Named<TextBlock>("MissingEmptyText").Text == message && Slots() == 0, $"{width}: {name} message: {Named<TextBlock>("MissingEmptyText").Text}");
                    await Capture($"person-missing-{name}-{width}");
                }
                await Open($"broken-{width}");
                wire.BrokenFails = true;
                Show(true);
                await Until(() => Visible("MissingFailedPanel"), "failed first load");
                Check(Slots() == 0 && !Visible("MissingEmptyText"), $"{width}: a failed first load must show only its message and Retry.");
                await Capture($"person-missing-failed-{width}");
                wire.BrokenFails = false;
                Invoke(Named<Button>("MissingRetryButton"));
                await Until(() => Slots() >= FirstTitles && !Visible("MissingFailedPanel"), "retry");
                Program.Log($"PASS: person missing titles {width}: reserved switch, skeleton and loaded places, roles, failed page, empty, unlinked and failed first load.");
            }

            // The footer may come into reach without a scroll or a new session publication.
            await Resize(500, 500);
            await Open("ada-resize");
            Show(true);
            await Until(() => Slots() == FirstTitles && wire.MoreReads("ada-resize") == 0, "rows before enlargement");
            await Resize(1440);
            await Until(() => Slots() == FirstTitles + 3, "continuation after enlargement");
            await Open("short");
            wire.MoreGate = Gate();
            Show(true);
            await Until(() => wire.MoreReads("short") == 1, "short list continuation");
            navigation.Navigate<Page>();
            await Task.Delay(100);
            navigation.GoBack();
            await Until(() => frame.Content is PersonDetailPage && wire.MoreReads("short") == 2, "continuation resumed on Back");
            Show(false);
            wire.MoreGate.TrySetResult(); wire.MoreGate = null;
            await Until(() => Repeater().ItemsSource is IList<object> { Count: 2 } slots && slots[1] is not PersonMissingPlaceholder
                && Visible("LibraryFilmography"), "second page while hidden");
            Show(true);
            await Until(() => HasText(2, "Missing 3") && wire.MoreReads("short") == 3, "third page after switching back");

            // Requesting, the bookmark, the shared filter and Back.
            await Open("ada-actions");
            await Until(() => Switch().Opacity == 1, "switch");
            wire.MoreFails = false;
            Show(true);
            await Until(() => Card(1) is Grid, "titles");
            var second = (FrameworkElement)Card(1)!;
            wire.WriteGate = Gate();
            Invoke(Button(second, "Request Missing 2"));
            await Until(() => wire.Requests.Count == 1, "sending");
            await Resize(1100);
            Check(Card(1) is Grid && Card(1) != second && !HasAction(1, "Request Missing 2"), "A rebuilt card must not submit twice.");
            wire.WriteGate.TrySetResult(); wire.WriteGate = null;
            await Until(() => wire.Requests.Count == 1 && Card(1) is { } requested && Descendants<TextBlock>(requested).Any(text => text.Text == "Pending"), "requested");
            using (var body = JsonDocument.Parse(wire.Requests[0]))
            {
                var names = body.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray();
                Check(names.SequenceEqual(["media_type", "overview", "title", "tmdb_id", "year"]) && body.RootElement.GetProperty("tmdb_id").GetInt32() == 2,
                    "A request must send the title and leave empty fields out: " + wire.Requests[0]);
            }
            Check(Slots() >= FirstTitles && Card(2) is Grid, "The other cards must stay.");
            var third = (FrameworkElement)Card(2)!;
            wire.WriteGate = Gate();
            Invoke(Descendants<Button>(third).Single(button => AutomationProperties.GetName(button).Contains("watchlist", StringComparison.OrdinalIgnoreCase)));
            await Until(() => wire.Watchlisted.Count == 1, "bookmarked");
            await Resize(1440);
            Check(Card(2) is Grid && Card(2) != third && !HasAction(2, "watchlist"), "A rebuilt card must not repeat the bookmark write.");
            wire.WriteGate.TrySetResult(); wire.WriteGate = null;
            await Until(() => HasAction(2, "Remove") && wire.Watchlisted.Count == 1, "bookmark committed");
            Program.Log("PASS: Request posts the title without empty fields and the card shows its status; the bookmark adds the title to the watchlist.");

            var typed = wire.Paths.Count;
            Invoke(Named<Button>("FilterMoviesButton"));
            await Until(() => wire.Paths.Skip(typed).Any(path => path.Contains("missing-titles?media_type=movie")) && Card(0) is Grid, "movie filter");
            Check(Named<ToggleButton>("MissingViewButton").IsChecked == true && Visible("MissingFilmography"), "The filter must keep the shown view.");
            var listReads = wire.ListReads("ada-actions");
            navigation.Navigate<Page>();
            await Task.Delay(100);
            navigation.GoBack();
            await Until(() => frame.Content is PersonDetailPage { ViewModel.Person.Id: "ada-actions" } && Card(0) is Grid, "back");
            await Task.Delay(150);
            Check(Visible("MissingFilmography") && !Visible("LibraryFilmography") && Named<ToggleButton>("MissingViewButton").IsChecked == true && wire.ListReads("ada-actions") == listReads,
                "Back must return on the view that was left, without reading a fresh list again.");
            await Open("ada-other");
            Check(Visible("LibraryFilmography") && !Visible("MissingFilmography") && Named<ToggleButton>("LibraryViewButton").IsChecked == true, "Another person must start on In library.");
            Program.Log("PASS: the filter applies to the shown view, Back returns on it, and another person starts on In library.");

            Show(true);
            await Until(() => Card(0) is Grid, "cached titles");
            await ToEnd();
            var offset = Named<ScrollViewer>("ContentScroll").VerticalOffset;
            Check(offset > 0, "The retained list must be scrolled for this check.");
            listReads = wire.ListReads("ada-other");
            foreach (var enabled in new[] { true, false })
            {
                navigation.Navigate<Page>();
                await Task.Delay(100);
                clock.Advance();
                wire.RequestsEnabled = enabled;
                wire.StatusGate = Gate();
                var beforeBack = wire.StatusReads;
                navigation.GoBack();
                await Until(() => frame.Content is PersonDetailPage && wire.StatusReads > beforeBack && Card(FirstTitles - 1) is StackPanel, "masked titles on Back");
                Check(Visible("MissingFilmography") && Descendants<SkeletonBox>(Card(FirstTitles - 1)!).Any(), "The status check must keep loading rows, not cached content or blank space.");
                wire.StatusGate.TrySetResult(); wire.StatusGate = null;
                if (enabled)
                {
                    await Until(() => Card(FirstTitles - 1) is Grid, "retained rows restored");
                    Check(Math.Abs(Named<ScrollViewer>("ContentScroll").VerticalOffset - offset) < 2, "A status check must not lose the retained scroll position.");
                }
            }
            await Until(() => Visible("LibraryFilmography") && Switch().Opacity == 0 && Slots() == 0, "disabled on Back");
            Check(!Visible("MissingFilmography") && wire.ListReads("ada-other") == listReads && people.KnownCanListMissingTitles == null
                && people.MissingTitles.Find(people.CaptureMissingTitlesOwner(), new("ada-other", "77", null)) == null,
                "Disabled status must retire the capability and cached lists without a list refusal.");
            wire.RequestsEnabled = true;
            wire.Allowed = false;
            await RefreshStatus();
            await Until(() => Switch().Opacity == 1 && Visible("LibraryFilmography"), "discovery restored without reopening");
            Show(true);
            await Until(() => Visible("MissingStatusText") && HasAction(0, "watchlist"), "account denial");
            Check(!HasAction(0, "Request Missing 1"), "Account denial must block submission, not discovery.");
            wire.Allowed = true;
            await RefreshStatus();
            await Until(() => HasAction(0, "Request Missing 1") && !Visible("MissingStatusText"), "submission restored");
            wire.Bookmarks = false;
            await RefreshStatus();
            await Until(() => HasAction(0, "Request Missing 1") && !HasAction(0, "watchlist"), "bookmark-only status change");
            Show(false);
            wire.StatusFails = true;
            requests.InvalidateStatus();
            Show(true);
            await Until(() => Card(0) is Grid && Visible("MissingStatusText"), "status failure");
            Check(!HasAction(0, "Request Missing 1") && Named<TextBlock>("MissingStatusText").Text.Contains("Can't check"), "An unreadable status must not offer Request.");
            wire.StatusFails = false;
            wire.RequestsEnabled = false;
            await RefreshStatus();
            await Until(() => Visible("LibraryFilmography") && Switch().Opacity == 0 && Slots() == 0, "live discovery denial");
            wire.RequestsEnabled = wire.Bookmarks = true;
            await RefreshStatus();
            await Until(() => Switch().Opacity == 1, "requests restored");

            // Requests turned off while the list is open.
            Show(true);
            await Until(() => Card(0) is Grid, "titles");
            wire.Refuse = true;
            wire.CapabilityGate = Gate();
            wire.CapabilityBody = """{"state":"disabled","allowed":false,"revision":"2"}""";
            Invoke(Named<Button>("FilterSeriesButton"));
            await Until(() => Visible("LibraryFilmography") && !Visible("MissingFilmography") && Switch().Opacity == 0, "refused");
            Check(!Visible("FilmographyErrorPanel") && !Switch().IsHitTestVisible, "A refusal must return to the library without an error.");
            Check(!Named<ToggleButton>("MissingViewButton").IsEnabled, "Revalidation must not leave the refused switch enabled.");
            wire.CapabilityGate.TrySetResult(); wire.CapabilityGate = null;
            await Until(() => people.KnownCanListMissingTitles == false, "refusal revalidated");
            Program.Log("PASS: a refused list returns to the library, hides the switch and shows no error.");

            // A server without the feature, one that has it turned off, and a person without a TMDB id.
            foreach (var width in new[] { 1440, 500 })
            {
                await Resize(width);
                people.InvalidateMissingTitlesCapability();
                wire.CapabilityStatus = HttpStatusCode.NotFound;
                var asked = wire.CapabilityReads;
                await Open("old-first-" + width);
                await Until(() => wire.CapabilityReads == asked + 1 && people.KnownCanListMissingTitles == false, "404");
                await Task.Delay(100);
                Check(Switch().Opacity == 0 && !Switch().IsHitTestVisible && Visible("LibraryFilmography") && !Visible("FilmographyErrorPanel"),
                    $"{width}: a server without the feature must show no switch and no message.");
                await Open("old-second-" + width);
                Check(Switch().Visibility == Visibility.Collapsed && wire.CapabilityReads == asked + 1, $"{width}: a known server without the feature keeps no place and is not asked again.");
                await Capture($"person-missing-old-server-{width}");
            }
            await Resize(1440);
            people.InvalidateMissingTitlesCapability();
            wire.CapabilityStatus = HttpStatusCode.OK;
            wire.CapabilityBody = """{"state":"available","allowed":true,"revision":"3"}""";
            await Open("noid");
            await Until(() => people.KnownCanListMissingTitles == true, "capability");
            await Task.Delay(100);
            Check(Switch().Visibility == Visibility.Collapsed && Visible("LibraryFilmography"), "A person without a TMDB id has no switch.");
            Program.Log("PASS: no switch without the feature or a TMDB id, with no message and one read.");

            wire.Refuse = false;
            await Open("ada-profile");
            Show(true);
            await Until(() => Card(0) is Grid && HasAction(0, "Request Missing 1"), "profile titles");
            var mounted = Card(0);
            clock.Advance();
            wire.StatusGate = Gate();
            var profileReads = wire.StatusReads;
            auth.RefreshSelectedProfile(new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
            var dispatched = Gate();
            Check(Page().DispatcherQueue.TryEnqueue(() => dispatched.TrySetResult()), "Could not queue the profile check.");
            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(ReferenceEquals(mounted, Card(0)) && wire.StatusReads == profileReads,
                "Refreshing an identical profile after status expiry must keep the card mounted without another status read.");
            wire.StatusGate.TrySetResult(); wire.StatusGate = null;
            auth.RefreshSelectedProfile(new() { Id = "fixture", Name = "Fixture", IsPrimary = true, RequestsAllowed = false });
            await Until(() => Visible("LibraryFilmography") && Switch().Opacity == 0 && Slots() == 0, "profile discovery revoked");
            auth.RefreshSelectedProfile(new() { Id = "fixture", Name = "Fixture", IsPrimary = true, RequestsAllowed = true });
            await Until(() => Switch().Opacity == 1 && Visible("LibraryFilmography") && Slots() == 0, "profile discovery restored");

            await Open("ada-capability");
            wire.MoreGate = Gate();
            Show(true);
            await Until(() => wire.MoreReads("ada-capability") == 1, "first continuation before capability change");
            navigation.Navigate<Page>();
            await Task.Delay(100);
            people.InvalidateMissingTitlesCapability();
            wire.CapabilityGate = Gate();
            var available = wire.CapabilityBody;
            wire.CapabilityBody = """{"state":"disabled","allowed":false,"revision":"4"}""";
            navigation.GoBack();
            await Until(() => frame.Content is PersonDetailPage && wire.MoreReads("ada-capability") == 2, "continuation while checking capability");
            wire.CapabilityGate.TrySetResult(); wire.CapabilityGate = null;
            await Until(() => people.KnownCanListMissingTitles == false && Visible("LibraryFilmography") && Slots() == 0, "negative capability retired the list");
            wire.MoreGate.TrySetResult(); wire.MoreGate = null;
            await Task.Delay(100);
            Check(people.MissingTitles.Find(people.CaptureMissingTitlesOwner(), new("ada-capability", "77", null)) == null,
                "A continuation must not refill the cache after a negative capability.");
            people.InvalidateMissingTitlesCapability();
            wire.CapabilityBody = available;

            await Open("ada-reorder");
            Show(true);
            await Until(() => HasAction(2, "Request Missing 3"), "request before removal");
            Invoke(Button(Card(2)!, "Request Missing 3"));
            await Until(() => HasText(0, "Missing 2") && HasText(1, "Missing 3") && HasText(1, "Pending"), "realized cards after removal and status change");
            wire.LibraryMissing = true;
            Invoke(Named<Button>("FilterMoviesButton"));
            await Until(() => Page().ViewModel.FilmographyFailed && HasText(0, "Missing 2"), "filtered library 404");
            Check(Visible("ContentScroll") && Visible("MissingFilmography") && Page().ViewModel.Person?.Id == "ada-reorder", "A hidden library 404 must not remove the person or the shown list.");
            wire.LibraryMissing = false;

            await Open("ada-confirmed");
            Show(true);
            await Until(() => Slots() == FirstTitles + 3 && HasAction(0, "Request Missing 1"), "two pages before request");
            wire.MoreFails = true;
            Invoke(Button(Card(0)!, "Request Missing 1"));
            await Until(() => wire.MoreReads("ada-confirmed") >= 2 && HasText(0, "Pending"), "confirmed request despite failed reread");
            await Resize(1100);
            Check(HasText(0, "Pending") && !HasAction(0, "Request Missing 1"), "A failed second-page reread must not undo a confirmed request.");
        }
        finally
        {
            wire.StatusGate?.TrySetResult(); wire.WriteGate?.TrySetResult();
            wire.CapabilityGate?.TrySetResult(); wire.FirstGate?.TrySetResult(); wire.MoreGate?.TrySetResult();
            if (frame.Content is PersonDetailPage page) page.ViewModel.Cancel();
            frame.Content = null; await Task.Delay(100);
            field.SetValue(null, previous); window.Close();
        }
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static void Toggle(ToggleButton button) => ((IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle)).Toggle();
    private static Button Button(DependencyObject card, string name) => Descendants<Button>(card).Single(button => AutomationProperties.GetName(button) == name);
    private static async Task Until(Func<bool> ready, string what)
    {
        for (var attempt = 0; attempt < 200 && !ready(); attempt++) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException("The person page did not settle: " + what);
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    { for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) { var child = VisualTreeHelper.GetChild(parent, index); if (child is T typed) yield return typed; foreach (var nested in Descendants<T>(child)) yield return nested; } }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> overrides, Func<PersonDetailViewModel> person) : IServiceProvider
    { public object? GetService(Type type) => type == typeof(PersonDetailViewModel) ? person() : overrides.TryGetValue(type, out var value) ? value : fallback.GetService(type); }

    private sealed class StatusClock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance() => _now += TimeSpan.FromSeconds(31).Ticks;
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal TaskCompletionSource? CapabilityGate, FirstGate, MoreGate, StatusGate, WriteGate;
        internal int StatusReads;
        internal bool RequestsEnabled = true, Allowed = true, Bookmarks = true;
        internal bool StatusFails, LibraryMissing;
        internal HttpStatusCode CapabilityStatus = HttpStatusCode.OK;
        internal string CapabilityBody = """{"state":"available","allowed":true,"revision":"1"}""";
        internal int CapabilityReads;
        internal bool MoreFails, BrokenFails, Refuse;
        internal readonly List<string> Paths = [], Requests = [], Watchlisted = [];
        private readonly HashSet<int> _requested = [];

        internal int ListReads(string id) => Paths.Count(path => path.Contains($"/people/{id}/missing-titles"));
        internal int MoreReads(string id) => Paths.Count(path => path.Contains($"/people/{id}/missing-titles") && path.Contains("cursor="));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "person-missing.invalid") throw new InvalidOperationException("The person fixture attempted external networking.");
            var path = request.RequestUri.AbsolutePath;
            Paths.Add(request.RequestUri.PathAndQuery);
            if (path == "/api/v2/capabilities/person-missing-titles")
            {
                CapabilityReads++;
                if (CapabilityGate is { } gate) await gate.Task.WaitAsync(ct);
                return Json(CapabilityBody, CapabilityStatus);
            }
            if (path == "/api/v2/requests/status")
            {
                StatusReads++;
                if (StatusGate is { } statusGate) await statusGate.Task.WaitAsync(ct);
                if (StatusFails) return Json("{}", HttpStatusCode.BadRequest);
                return Json(JsonSerializer.Serialize(new { requests_enabled = RequestsEnabled, allowed = Allowed, state = "available", watchlist_titles_supported = Bookmarks }));
            }
            if (path == "/api/v2/requests" && request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                Requests.Add(body);
                if (WriteGate is { } write) await write.Task.WaitAsync(ct);
                using var sent = JsonDocument.Parse(body);
                _requested.Add(sent.RootElement.GetProperty("tmdb_id").GetInt32());
                return Json("""{"id":"request-1","status":"pending"}""");
            }
            if (path.StartsWith("/api/v2/watchlist/titles/") && request.Method == HttpMethod.Put)
            {
                Watchlisted.Add(path);
                if (WriteGate is { } write) await write.Task.WaitAsync(ct);
                return Json("""{"media_type":"movie","tmdb_id":3}""");
            }
            if (path.EndsWith("/missing-titles"))
            {
                var person = path.Split('/')[^2];
                var later = request.RequestUri.Query.Contains("cursor=");
                if (Refuse) return Json("""{"type":"https://silo.dev/problems/capability_disabled","title":"Fixture","status":409}""", HttpStatusCode.Conflict);
                if (later ? MoreGate is not null : FirstGate is not null) await (later ? MoreGate : FirstGate)!.Task.WaitAsync(ct);
                if (person == "short")
                {
                    var number = !later ? 1 : request.RequestUri.Query.Contains("second") ? 2 : 3;
                    return Json(JsonSerializer.Serialize(new { tmdb_linked = true, items = new[] { Title(number) },
                        page = new { next_cursor = number == 1 ? "second" : "third", has_more = number < 3 } }));
                }
                if (later && MoreFails || person.StartsWith("broken") && BrokenFails)
                    return Json("""{"type":"https://silo.dev/problems/dependency_unavailable","title":"Fixture","status":500}""", HttpStatusCode.InternalServerError);
                if (person.StartsWith("empty") || person.StartsWith("unlinked"))
                    return Json(JsonSerializer.Serialize(new { tmdb_linked = !person.StartsWith("unlinked"), items = Array.Empty<object>(), page = new { has_more = false } }));
                // The second page repeats one title, as TMDB can.
                var ids = later ? Enumerable.Range(FirstTitles, 4) : Enumerable.Range(1, FirstTitles);
                if (person == "ada-reorder" && _requested.Contains(3)) ids = ids.Where(id => id != 1);
                return Json(JsonSerializer.Serialize(new
                {
                    tmdb_linked = true,
                    items = ids.Select(Title),
                    page = new { next_cursor = later ? "" : "second", has_more = !later },
                }));
            }
            if (path.StartsWith("/api/v2/catalog/people/"))
            {
                var id = path.Split('/')[^1];
                return Json(JsonSerializer.Serialize(new { id, name = "Ada Example", bio = "A short biography.", birth_date = "1970-01-02", tmdb_id = id == "noid" ? "" : "77" }));
            }
            if (path == "/api/v2/catalog" && LibraryMissing) return Json("{}", HttpStatusCode.NotFound);
            if (path == "/api/v2/catalog" && request.RequestUri.Query.Contains("source=person"))
                return Json(JsonSerializer.Serialize(new { items = Enumerable.Range(1, 5).Select(i => new { content_id = "film-" + i, type = "movie", title = "Library film " + i, year = 2000 + i }), total = 5, page = new { has_more = false } }));
            return Json("""{"items":[],"page":{"has_more":false}}""");
        }

        private object Title(int id) => new
        {
            media_type = id % 5 == 0 ? "series" : "movie", tmdb_id = id,
            title = id == 4 ? "Missing 4 with a title far too long for one poster" : "Missing " + id,
            year = 2025 - id, overview = "What it is about.", poster_path = "", availability = "missing", in_watchlist = id == 3 && Watchlisted.Count > 0,
            roles = id == 1 ? new[] { "Ada (voice)", "Director" } : id == 3 ? [] : new[] { "Herself" },
            request = new { requestable = !_requested.Contains(id), status = _requested.Contains(id) ? "pending" : "" },
        };

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
