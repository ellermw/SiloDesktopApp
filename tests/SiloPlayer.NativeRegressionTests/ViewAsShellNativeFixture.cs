using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using SiloPlayer.Views.Admin;

/// <summary>
/// View as user in the real shell (selector impersonation-shell): the app becomes the account at its profile picker, the banner keeps its place
/// from there to Home, a failed end keeps it, ending returns to the admin page viewing started from, a refused session does the same by
/// itself, and signing out leaves neither account. Synthetic accounts only.
/// </summary>
internal static class ViewAsShellNativeFixture
{
    internal static bool Selected => Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "impersonation-shell";
    private const string Route = "/admin/users/2?tab=access";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly ConcurrentQueue<(string Request, string? Bearer, string? Profile)> Requests = new();
    private static HttpStatusCode s_end = HttpStatusCode.NoContent;
    private static bool s_refuseViewed, s_holdProfiles;
    private static TaskCompletionSource s_profiles = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource ReleaseProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Answers what depends on who asks; null leaves the request to the shell fixture.</summary>
    internal static async Task<HttpResponseMessage?> RespondAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var bearer = request.Headers.Authorization?.Parameter;
        Requests.Enqueue((request.Method + " " + path, bearer, request.Headers.TryGetValues("X-Profile-Id", out var values) ? values.Single() : null));
        if (path == "/api/v2/playback/capabilities")
            return Reply(HttpStatusCode.OK, new { allowed = true, state = "available", installation_id = "fixture", protocol_versions = new[] { 3 } });
        if (path == "/api/v2/playback/start") return Reply(HttpStatusCode.OK, new { outcome = "playable", session_id = "outgoing" });
        if (path == "/api/v2/playback/outgoing/progress")
        {
            await ReleaseProgress.Task;
            return Reply(HttpStatusCode.OK, new { outcome = "applied" });
        }
        if (path == "/api/v2/playback/outgoing" && request.Method == HttpMethod.Delete)
            return Reply(HttpStatusCode.OK, new { outcome = "stopped" });
        if (path == "/api/v2/auth/refresh" && s_refuseViewed || bearer == "viewed-access" && s_refuseViewed)
            return Reply(HttpStatusCode.Unauthorized, new { error = "unauthorized", message = "Session ended" });
        if (path == "/api/v2/auth/impersonation/end")
            return s_end == HttpStatusCode.NoContent ? new(s_end) : Reply(s_end, new { error = "unavailable", message = "The server is busy." });
        if (path == "/api/v2/account/me")
            return Reply(HttpStatusCode.OK, bearer == "viewed-access"
                ? new { id = "2", username = "laura", role = "user", impersonation = new { active = true, impersonator_user_id = "fixture", impersonator_username = "Owner" } }
                : (object)new { id = "fixture", username = "Owner", role = "admin" });
        if (path == "/api/v2/profiles" && bearer == "viewed-access")
        {
            if (s_holdProfiles) await s_profiles.Task;
            return Reply(HttpStatusCode.OK, new { items = new object[] { new { id = "v1", name = "Laura", is_primary = true, has_pin = true }, new { id = "v2", name = "Kids", is_primary = false, is_child = true, has_pin = true } } });
        }
        if (path == "/api/v2/profiles/household/sessions" && bearer == "viewed-access" && !request.Headers.Contains("X-Profile-Token"))
            return Reply(HttpStatusCode.Forbidden, new { error = "profile_unverified", message = "Verify the primary profile." });
        if (path == "/api/v2/profiles/v1/verify-pin") return Reply(HttpStatusCode.OK, new { valid = true, profile_token = "v1-proof" });
        return null;
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static LoginResponse Session() => new()
    {
        AccessToken = "viewed-access", RefreshToken = "viewed-refresh", ExpiresIn = 3600,
        User = new() { Id = "2", Username = "laura", Role = "user", Impersonation = new() { Active = true, ImpersonatorUsername = "Owner" } },
    };

    internal static async Task RunAsync(MainWindow window, IServiceProvider services)
    {
        var client = services.GetRequiredService<SiloApiClient>();
        var auth = services.GetRequiredService<AuthService>();
        var local = services.GetRequiredService<SettingsService>();
        client.SetTokenRefresher(ct => auth.TryRefreshAsync(ct));
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Owner", Role = "admin" });
        var preferences = local.Load(); preferences.LastProfileId = "first"; local.Save(preferences);
        var root = (FrameworkElement)window.Content;
        var frame = (Frame)root.FindName("ContentFrame");
        var nav = (NavigationView)root.FindName("NavView");
        var banner = (ViewAsBanner)root.FindName("ViewAsBannerControl");
        string SavedProfile() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Directory.GetDirectories(Program.ResultDirectory, "local-*").Single(), "settings.json")))
            .RootElement.GetProperty("lastProfileId").GetString() ?? "";
        Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
        async Task Resize(double width, double height)
        {
            var scale = root.XamlRoot.RasterizationScale;
            window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
            await Until(() => Math.Abs(root.ActualWidth - width) < 2, "window " + width);
            await Task.Delay(500);
        }
        // The shell logs and survives a failure to draw the banner: here it is a failure of the check.
        void Show(string? user, string? admin) => typeof(ViewAsBanner).GetMethod("Show", Private)!.Invoke(banner, [user, admin]);
        await Until(() => banner.IsLoaded, "the shell");
        Show("laura", "Owner"); await Task.Delay(100); Show(null, null);
        bool OnAdmin() => frame.Content is AdminShellPage shell && shell.CurrentRequest.Href == Route;
        async Task Enter()
        {
            Check(await (Task<bool>)typeof(MainWindow).GetMethod("EnterViewAsAsync", Private)!.Invoke(window, [Session(), Route, auth.SessionGeneration])!, "the app signs in as the account");
        }

        await Resize(1440, 900);
        // Where the navigation view puts its content; the banner takes the page's place there.
        Windows.Foundation.Point Corner() => new(Bounds(frame).X, Bounds(frame).Y);
        var top = Corner().Y;
        Check(banner.Visibility == Visibility.Collapsed && top < 2, $"without a viewing session there is no banner and the page starts at the top ({Corner()})");
        Check(AdminShellPage.TryOpenHref(Route) is { OpensRoute: true }, "the admin page opens");
        await Until(OnAdmin, "admin page");

        // Attach a real server playback session without a native video surface. Close queues its stop
        // behind the final progress response; the app must still be the administrator at that point.
        var playback = services.GetRequiredService<PlaybackApi>();
        var started = await playback.StartPlaybackV3Async(new() { FileId = 1, ProfileId = "first" });
        var manager = new PlaybackManager(playback, services.GetRequiredService<CatalogApi>(), auth, client);
        typeof(PlaybackManager).GetField("_sessionId", Private)!.SetValue(manager, started.SessionId);
        typeof(PlayerService).GetField("_playbackManager", Private)!.SetValue(services.GetRequiredService<PlayerService>(), manager);
        s_holdProfiles = true;
        var entering = Enter();
        try
        {
            await Until(() => Requests.Any(item => item.Request == "POST /api/v2/playback/outgoing/progress"), "final progress");
            Check(!entering.IsCompleted && !auth.IsViewingAs, "the identity waits for final progress");
        }
        finally { ReleaseProgress.TrySetResult(); }
        await entering;
        Check(Requests.Any(item => item == ("DELETE /api/v2/playback/outgoing", "fixture-access", "first")), "the outgoing administrator stops playback before the swap");

        // Start: the picker of the account, under the banner, before and after its profiles arrive.
        await Until(() => frame.Content is ProfileSelectPage { IsLoaded: true }, "profile picker");
        Check(!frame.CanGoBack && !frame.CanGoForward, "the picker has no administrator history");
        await Until(() => banner is { Visibility: Visibility.Visible, ActualHeight: > 0 }, "banner");
        await Task.Delay(200);
        var bannerAtPicker = Bounds(banner); var frameAtPicker = Bounds(frame);
        Check(!nav.IsPaneVisible, "the administrator's sidebar is gone with them");
        Check(bannerAtPicker.X < 2 && Math.Abs(bannerAtPicker.Y - top) < 1 && Math.Abs(bannerAtPicker.Right - root.ActualWidth) < 2 && Math.Abs(bannerAtPicker.Height - 49) < 1, $"the banner is a 49px strip across the window ({bannerAtPicker})");
        Check(Math.Abs(frameAtPicker.Y - bannerAtPicker.Bottom) < 1, "the page starts under the banner");
        s_holdProfiles = false; s_profiles.TrySetResult();
        await Until(() => ((ProfileSelectPage)frame.Content).ViewModel is { IsLoading: false, Profiles.Count: 2 }, "the account's profiles");
        await Task.Delay(300);
        Check(Bounds(banner) == bannerAtPicker && Bounds(frame) == frameAtPicker, "nothing moves when the profiles arrive");
        Check(Shown(banner, "ViewAsBannerUser") == "laura" && Shown(banner, "ViewAsBannerAuthorized") == "authorized by Owner", "the banner names the account and the administrator");
        Check(Descendants(banner).OfType<TextBlock>().Any(text => text.Text == "VIEWING AS") && Descendants(banner).OfType<TextBlock>().Any(text => text.Text == "End session"), "the banner says what it is and how to end it");
        Check(Requests.Where(item => item.Request == "GET /api/v2/profiles").Last().Bearer == "viewed-access", "the picker reads as the account");
        await Capture(root, "view-as-picker-1440.png");

        // A locked profile opens without its PIN.
        var picker = (ProfileSelectPage)frame.Content;
        Click(Descendants(picker).OfType<Button>().Single(button => button.Tag is Profile { Id: "v1" }));
        await Until(() => frame.Content is HomePage home && home.IsLoaded && !home.ViewModel.IsLoading && home.ViewModel.Sections.Any(section => section.Items.Count > 0), "Home as the account");
        await Until(() => nav.IsPaneVisible, "the account's sidebar");
        await Task.Delay(500);
        Check(auth.SelectedProfileId == "v1" && client.ProfileToken == null && !picker.ViewModel.IsPinRequired, "a locked profile opens without its PIN");
        Check(((Button)root.FindName("AdminFooterButton")).Visibility == Visibility.Collapsed, "Admin is not offered while viewing a user");
        var beside = Bounds(banner);
        Check(beside.X > 200 && Math.Abs(beside.X - Bounds(frame).X) < 1 && Math.Abs(beside.Right - root.ActualWidth) < 2 && Math.Abs(Bounds(frame).Y - beside.Bottom) < 1, $"the banner sits beside the sidebar and above the page ({beside})");
        Check(SavedProfile() == "first" && local.Load().LastProfileId == "v1", "the account's profile is not written to this PC's settings");
        await Capture(root, "view-as-home-1440.png");
        var end = (Button)Find(banner, "ViewAsBannerEnd");
        await Resize(800, 800); await Capture(root, "view-as-home-800.png");
        CheckInside(root, banner, end, 800);
        await Resize(560, 800);
        CheckInside(root, banner, end, 560);
        Check(!Seen(Find(banner, "ViewAsBannerAuthorized")), "a phone-wide window leaves out who authorized it");
        await Capture(root, "view-as-home-560.png");

        // Managing the household still needs the primary profile's PIN, asked for before anything that needs it is read.
        await Resize(1440, 900);
        var navigation = services.GetRequiredService<NavigationService>();
        ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Where(popup => popup.Child != null)
            .SelectMany(popup => new[] { popup.Child }.Concat(Descendants(popup.Child))).OfType<ContentDialog>().FirstOrDefault();
        Button Command(string name) => Descendants(Dialog()!).OfType<Button>().Single(button => button.Name == name);
        int HouseholdReads() => Requests.Count(item => item.Request == "GET /api/v2/profiles/household/sessions");
        navigation.Navigate<SettingsPage>("Profiles");
        await Until(() => Dialog() is { IsLoaded: true }, "the PIN question");
        var settings = (SettingsPage)frame.Content;
        var overview = (FrameworkElement)settings.FindName("SettingsOverviewPanel");
        Check(Descendants(Dialog()!).OfType<TextBlock>().Any(text => text.Text == "Managing profiles needs the primary profile's PIN.") && HouseholdReads() == 0, "Profiles asks for the primary profile's PIN first");
        Click(Command("CloseButton"));
        await Until(() => Dialog() == null && overview.Visibility == Visibility.Visible, "settings overview");
        Check(HouseholdReads() == 0 && client.ProfileToken == null, "without the PIN nothing is read and Settings goes back to its overview");
        settings.SelectSettingsSection("Profiles");
        await Until(() => Dialog() is { IsLoaded: true }, "the PIN question again");
        Descendants(Dialog()!).OfType<PasswordBox>().Single().Password = "1234";
        await Until(() => Command("PrimaryButton").IsEnabled, "Confirm");
        Click(Command("PrimaryButton"));
        await Until(() => Dialog() == null && HouseholdReads() > 0 && ((Panel)settings.FindName("ProfileCardsPanel")).Children.Count == 2, "the household's profiles");
        Check(client.ProfileToken == "v1-proof" && auth.IsViewingAs && SavedProfile() == "first", "the PIN opens the household's profiles for this session only");
        await Capture(root, "view-as-settings-profiles-1440.png");
        // Keep an in-flight management read pending across Use and End. Use must not wait for a reload.
        s_profiles = new(TaskCreationOptions.RunContinuationsAsynchronously);
        s_holdProfiles = true;
        var pendingProfiles = (Task)typeof(SettingsPage).GetMethod("LoadProfilesAsync", Private)!.Invoke(settings, null)!;
        Check(!pendingProfiles.IsCompleted, "the management read is still pending before Use");
        var cards = (Panel)settings.FindName("ProfileCardsPanel");
        Click(Descendants(cards.Children[1]).OfType<Button>().Single(button => Descendants(button).OfType<TextBlock>().Any(text => text.Text == "Use")));
        await Until(() => frame.Content is HomePage { IsLoaded: true }, "Home as the locked secondary profile");
        Check(auth.SelectedProfileId == "v2" && client.ProfileToken == null && !Requests.Any(item =>
            item.Request == "GET /api/v2/profiles/household/sessions" && item.Profile == "v2"), "Use leaves management without a protected read as the secondary profile");

        // Long names give way to the button and are cut, never pushed over it.
        foreach (var width in new[] { 1100, 700, 400 })
        {
            await Resize(width, 700);
            Show("a-very-long-synthetic-account-name-that-does-not-fit", "an-equally-long-synthetic-administrator-name");
            await Task.Delay(150);
            CheckInside(root, banner, end, width);
            await Capture(banner, $"view-as-banner-long-{width}.png");
        }
        await Resize(1440, 900);
        Show("laura", "Owner");

        // The server cannot end it now: the account stays, the button comes back and the reason is said.
        s_end = HttpStatusCode.ServiceUnavailable;
        Click(end);
        await Until(() => end.IsEnabled && Descendants((DependencyObject)root.FindName("ToastHost")).OfType<TextBlock>().Any(text => text.Text.Contains("The server is busy.")), "failed end");
        Check(auth.IsViewingAs && banner.Visibility == Visibility.Visible && frame.Content is HomePage, "a failed end keeps the viewing session");
        s_end = HttpStatusCode.NoContent;

        Click(end);
        await Until(() => !auth.IsViewingAs && OnAdmin(), "the administrator's page");
        s_holdProfiles = false; s_profiles.TrySetResult();
        await pendingProfiles;
        await Task.Delay(400);
        Check(OnAdmin(), "late profiles cannot navigate away from the administrator's page");
        Check(auth.CurrentUser?.Username == "Owner" && auth.SelectedProfileId == "first" && client.AccessToken == "fixture-access", "the administrator is back with their profile");
        Check(banner.Visibility == Visibility.Collapsed && Math.Abs(Corner().Y - top) < 1, "the banner is gone and its room with it");
        Check(local.Load().LastProfileId == "first" && SavedProfile() == "first", "the administrator's own choices are back");
        Check(!services.GetRequiredService<NavigationService>().CanGoBack, "Back does not lead into the account's pages");
        Check(Requests.Last(item => item.Request == "POST /api/v2/auth/impersonation/end").Bearer == "viewed-access", "the viewing session ended itself");
        await Capture(root, "view-as-ended-1440.png");

        // No viewed profile has been selected, so the history owner alone cannot detect this boundary.
        await Enter();
        await Until(() => frame.Content is ProfileSelectPage { IsLoaded: true }, "picker before manual end");
        Click(end);
        await Until(() => !auth.IsViewingAs && OnAdmin(), "manual end at the picker");
        Check(!frame.CanGoBack && !frame.CanGoForward, "manual end leaves no picker history");

        // The server ends it: the next read brings the administrator back by itself.
        await Enter();
        await Until(() => frame.Content is ProfileSelectPage { ViewModel.Profiles.Count: 2 }, "picker again");
        s_refuseViewed = true;
        try { await client.GetAsync<Dictionary<string, object?>>("/api/v2/home/layout"); } catch (Exception) { }
        await Until(() => !auth.IsViewingAs && OnAdmin(), "return after a refusal");
        s_refuseViewed = false;
        Check(!frame.CanGoBack && !frame.CanGoForward, "renewal refusal leaves no picker history");
        Check(auth.CurrentUser?.Username == "Owner" && banner.Visibility == Visibility.Collapsed, "a session the server refused ends the viewing, not the administrator's sign-in");

        // Log out while viewing: neither account is left.
        await Enter();
        await Until(() => frame.Content is ProfileSelectPage { IsLoaded: true }, "picker before logout");
        await auth.LogoutAsync();
        await Until(() => frame.Content is ServerSelectPage, "signed out");
        Check(!auth.IsLoggedIn && !auth.IsViewingAs && banner.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(local.Load().LastProfileId), "signing out leaves neither account");
        Check(Requests.Where(item => item.Request == "POST /api/v2/auth/logout").Select(item => item.Bearer).SequenceEqual(["viewed-access", "fixture-access"]), "both sessions are signed out on the server");
        if (Failures.Count > 0) throw new InvalidOperationException(Failures.Count + " view-as checks failed");
    }

    private static void CheckInside(FrameworkElement root, ViewAsBanner banner, FrameworkElement end, double width)
    {
        var strip = banner.TransformToVisual(root).TransformBounds(new(0, 0, banner.ActualWidth, banner.ActualHeight));
        var button = end.TransformToVisual(root).TransformBounds(new(0, 0, end.ActualWidth, end.ActualHeight));
        var user = Find(banner, "ViewAsBannerUser");
        var name = user.TransformToVisual(root).TransformBounds(new(0, 0, user.ActualWidth, user.ActualHeight));
        var authorized = Find(banner, "ViewAsBannerAuthorized");
        var by = Seen(authorized) ? authorized.TransformToVisual(root).TransformBounds(new(0, 0, authorized.ActualWidth, authorized.ActualHeight)) : name;
        Check(Math.Abs(strip.Height - 49) < 1 && button.Right <= strip.Right - 15 && button.Left >= by.Right && by.Right >= name.Right - 1 && name.Width > 20,
            $"{width}px: the button is whole at the end and the names stop before it (strip {strip}, name {name}, by {by}, button {button})");
    }

    private static bool Seen(DependencyObject element)
    {
        for (var node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }
    private static FrameworkElement Find(DependencyObject root, string id) =>
        Descendants(root).OfType<FrameworkElement>().First(element => AutomationProperties.GetAutomationId(element) == id);
    private static string Shown(DependencyObject root, string id)
    {
        var block = (TextBlock)Find(root, id);
        return block.Text.Length > 0 ? block.Text : string.Concat(block.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(run => run.Text));
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }
    private static Task Capture(FrameworkElement element, string name) => MediaParityNativeFixture.CaptureAsync(element, name);
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static void Check(bool condition, string message)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + message);
        if (!condition) Failures.Add(message);
    }
    private static readonly List<string> Failures = [];
    private static async Task Until(Func<bool> ready, string what)
    {
        for (var attempt = 0; attempt < 400 && !ready(); attempt++) await Task.Delay(25);
        if (!ready()) throw new TimeoutException("Timed out: " + what);
    }
}
