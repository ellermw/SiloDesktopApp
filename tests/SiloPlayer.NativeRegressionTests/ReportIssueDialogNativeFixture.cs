using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;

/// <summary>
/// "Report an issue" (official #5579, ReportProblemDialog.tsx and ActionBar.tsx at bc17dc056) on synthetic data: the More
/// menu entry on a movie, series, season and episode page, shown only while the viewer can report and gone when reporting
/// is off; the dialog for each kind (the version picker only for a movie or episode with two or more versions), the
/// categories, Other's required details, the 2000-character limit, every refusal, a retry keeping its submission id,
/// the failed status read with Try again, the tracker notice, Sending…, and the thanks with View issue. Captured wide and
/// narrow and at Extra Large text, with bounds checks for clipped text, the commands and the scrollbar.
/// </summary>
internal static partial class ReportIssueDialogNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Host = "https://report-issue.invalid";

    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Host);
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("fixture", "fixture", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("viewer", profile: new() { Id = "viewer", Name = "Viewer", IsPrimary = true });
        using var events = new EventChannelClient(client, auth);
        var api = new IssuesApi(client);
        using var store = new IssueStatusStore(api, client, auth);
        var settingsApi = new SettingsApi(client); var catalog = new CatalogApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "report-issue-settings"));
        var prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
        var accessibility = new AccessibilityService(settings, new ThemeService(settings, settingsApi));
        var toast = new ToastService();
        var frame = new Frame { Width = 1100, Height = 900 };
        var navigation = new NavigationService { Frame = frame };
        var requested = new List<(Type Page, object? Parameter)>();
        navigation.NavigationRequestHandler = (type, parameter) => { requested.Add((type, parameter)); return true; };
        var prefetch = new ItemDetailPrefetchCache((_, _) => new TaskCompletionSource<MediaItemDetail>().Task);
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = () => client, [typeof(AuthService)] = () => auth, [typeof(EventChannelClient)] = () => events,
            [typeof(IssuesApi)] = () => api, [typeof(IssueStatusStore)] = () => store, [typeof(AccessibilityService)] = () => accessibility,
            [typeof(SettingsService)] = () => settings, [typeof(SettingsApi)] = () => settingsApi, [typeof(CatalogApi)] = () => catalog,
            [typeof(ToastService)] = () => toast, [typeof(NavigationService)] = () => navigation, [typeof(ItemDetailPrefetchCache)] = () => prefetch,
            [typeof(CardOverlayService)] = () => new CardOverlayService(settingsApi), [typeof(UICustomizationService)] = () => new UICustomizationService(settingsApi),
        }));
        var window = new Window { Content = frame };
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            foreach (var (width, height) in new[] { (1100, 900), (460, 740) })
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height)); window.AppWindow.Show(false);
                frame.Width = width; frame.Height = height; await Task.Delay(250);
                await MenuAsync(frame, store, auth, wire, requested, width);
                if (width == 1100) await MediaInfoAsync(frame, store, auth, wire, extraLarge: false);
                await MovieAsync(frame, api, store, accessibility, wire, width, "");
                await KindsAsync(frame, api, store, accessibility, wire, width);
                await RefusalsAsync(frame, api, store, accessibility, wire, width);
                await StatusAsync(frame, api, store, accessibility, wire, width);
                await PlayerAsync(frame, api, store, accessibility, wire, width);
            }
            await LiveDisclosureAndLocaleAsync(frame, api, store, accessibility, wire);
            prefs = settings.Load(); prefs.UiTextScale = "x-large"; settings.Save(prefs);
            foreach (var (width, height) in new[] { (1100, 900), (460, 740) })
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height)); frame.Width = width; frame.Height = height; await Task.Delay(250);
                if (width == 1100) await MediaInfoAsync(frame, store, auth, wire, extraLarge: true);
                await MovieAsync(frame, api, store, accessibility, wire, width, "-xl");
                await PlayerAsync(frame, api, store, accessibility, wire, width, "-xl");
            }
            prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
        }
        finally
        {
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot)) popup.IsOpen = false;
            frame.Content = null; window.Content = null; window.Close();
            await Task.Delay(1500);
            navigation.NavigationRequestHandler = null; field.SetValue(null, previous);
        }
    }

    // --- the More menu on a title's page -----------------------------------------------------------------------------

    private static async Task MenuAsync(Frame frame, IssueStatusStore store, AuthService auth, Wire wire, List<(Type Page, object? Parameter)> requested, int width)
    {
        var page = new ItemDetailPage { Width = frame.Width, Height = frame.Height };
        frame.Content = page; await Task.Delay(200);
        using var visit = new CancellationTokenSource();
        typeof(ItemDetailPage).GetField("_navigationCts", Private)!.SetValue(page, visit);
        var flyout = (MenuFlyout)typeof(ItemDetailPage).GetField("MoreFlyout", Private)!.GetValue(page)!;
        var more = (Button)typeof(ItemDetailPage).GetField("MoreButton", Private)!.GetValue(page)!;
        MenuFlyoutItem? Entry() => Flatten(flyout.Items).OfType<MenuFlyoutItem>().FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "report-problem");
        void Show(MediaItemDetail item)
        {
            typeof(ItemDetailPage).GetField("_currentContentId", Private)!.SetValue(page, item.ContentId);
            page.ViewModel.Item = item;
            typeof(ItemDetailPage).GetMethod("BuildMoreFlyout", Private)!.Invoke(page, null);
        }
        var movie = new MediaItemDetail
        {
            ContentId = "m-1917", Type = "movie", Title = "1917",
            Versions = [new FileVersion { FileId = 11, Resolution = "1080p", CodecVideo = "h264", EditionRaw = "Theatrical" }],
        };

        // Reporting off: no entry. On: the entry directly follows Media Info in the same top-level group.
        wire.Status = "disabled"; store.Reset();
        Show(movie);
        await store.GetAsync();
        Require(Entry() == null, "reporting off offers no Report an issue");
        Require(flyout.Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Media Info"), "reporting off still offers Media Info");
        wire.Status = "available";
        await store.GetFreshAsync();
        await Until(() => Entry() != null);
        var entry = Entry()!;
        Require(entry.Text == "Report an Issue" && entry.Icon is ImageIcon, "the entry reads Report an Issue with the flag");
        var top = flyout.Items.ToList();
        var at = top.IndexOf(entry);
        Require(at >= 2 && top[at - 1] is MenuFlyoutItem mediaInfo && mediaInfo.Text == "Media Info" && top[at - 2] is MenuFlyoutSeparator,
            "the top-level info group starts with Media Info, followed by Report an issue");
        wire.Status = "fail-menu"; store.Reset();
        Show(movie);
        try { await store.GetAsync(); throw new InvalidOperationException("Expected the initial status probe to fail."); }
        catch (ApiException error) when (error.StatusCode == 400) { }
        Require(Entry() == null, "a failed initial probe does not offer reporting");
        wire.Status = "available";
        flyout.ShowAt(more);
        await Until(() => Entry() != null);
        flyout.Hide(); await Task.Delay(200);
        foreach (var (kind, item) in new[]
        {
            ("series", new MediaItemDetail { ContentId = "s-sev", Type = "series", Title = "Severance" }),
            ("season", new MediaItemDetail { ContentId = "s-sev-2", Type = "season", Title = "Season 2", SeriesTitle = "Severance", SeasonNumber = 2 }),
            ("episode", new MediaItemDetail { ContentId = "e-1883", Type = "episode", Title = "Behind Us, a Cliff", SeriesTitle = "1883", SeasonNumber = 1, EpisodeNumber = 2 }),
        })
        {
            Show(item); await Task.Delay(100);
            Require(Entry() != null, kind + " offers Report an issue");
        }
        Show(new MediaItemDetail { ContentId = "a-book", Type = "audiobook", Title = "A book" }); await Task.Delay(100);
        Require(Entry() == null, "an audiobook offers no Report an issue");

        // The entry as the menu shows it.
        Show(movie); await Task.Delay(100);
        flyout.ShowAt(more); await Task.Delay(400);
        var presenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).Select(popup => popup.Child).OfType<FrameworkElement>()
            .SelectMany(child => Descendants(child).Prepend(child)).OfType<MenuFlyoutPresenter>().FirstOrDefault();
        if (presenter != null) await Capture(presenter, $"report-issue-menu-{width}.png");
        flyout.Hide(); await Task.Delay(200);

        // Paint a different /watch inventory, then pin a file through the real playback menu.
        var watch = new WatchDetailResponse { ContentId = movie.ContentId, Versions =
        [
            new() { FileId = 12, Resolution = "2160p", Hdr = true, CodecVideo = "hevc", EditionRaw = "Director's Cut", FileSize = 5_000_000_000, FileName = "1917.WEB-DL.mkv" },
            new() { FileId = 13, Resolution = "2160p", Hdr = true, CodecVideo = "hevc", EditionRaw = "Director's Cut", FileSize = 25_000_000_000, FileName = "1917.Remux.mkv" },
        ] };
        await (Task)typeof(ItemDetailPage).GetMethod("RefreshWatchDetailPresentationAsync", Private)!.Invoke(page, [watch])!;
        var versions = (MenuFlyout)typeof(ItemDetailPage).GetField("VersionFlyout", Private)!.GetValue(page)!;
        var picked = width >= 640 ? 13 : 12;
        var fileAction = versions.Items.OfType<MenuFlyoutItem>().Single(item => Equals(item.Tag, picked));
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(fileAction).GetPattern(PatternInterface.Invoke)).Invoke();
        var selected = typeof(ItemDetailPage).GetField("_selectedVersion", Private)!;
        var pinned = typeof(ItemDetailPage).GetProperty("IsSelectedVersionPinned", Private)!;
        await Until(() => (bool)pinned.GetValue(page)! && selected.GetValue(page) is FileVersion file && file.FileId == picked);
        var fileId = picked.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(Entry()!).GetPattern(PatternInterface.Invoke)).Invoke();
        ReportIssueDialog? dialog = null;
        await Until(() => NativeDialogs.IsRealized(dialog = FindDialog(frame)) && dialog.Model.StatusState == ReportIssueStatusState.Ready);
        Require(dialog!.Model.Kind == "movie" && dialog.Model.ContentId == "m-1917" && dialog.Model.SubjectText == "1917", "the dialog reports this movie");
        var labels = Descendants(dialog).OfType<ComboBox>().Single().Items.Cast<string>().ToArray();
        Require(dialog.Model.ShowVersionPicker && dialog.Model.FileId == fileId && dialog.Model.Versions.Count == 2 &&
            labels[2].StartsWith("Director's Cut · ", StringComparison.Ordinal), "the picker starts on the picked /watch version: " + string.Join(" | ", labels));
        Require(labels[1].Contains("WEB-DL") && labels[2].Contains("Remux"), "matching quality labels are distinguished by the playback menu's release hints");
        Press(dialog, "Video");
        wire.Created.Clear();
        Invoke(Command(dialog, "PrimaryButton"));
        await Until(() => dialog.Model.Created != null);
        Require(wire.Created.Single().GetProperty("media_file_id").GetString() == fileId, "the picked version is sent");
        requested.Clear();
        Invoke(Command(dialog, "PrimaryButton")); // View issue
        await Until(() => requested.Count == 1);
        Require(requested[0].Page == typeof(IssueDetailPage) && Equals(requested[0].Parameter, "rep-new"), "View issue opens the report");

        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(Entry()!).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => NativeDialogs.IsRealized(dialog = FindDialog(frame)) && dialog.Model.StatusState == ReportIssueStatusState.Ready);
        Press(dialog!, "Video");
        if (width >= 640) visit.Cancel();
        else auth.SelectProfile("other", profile: new() { Id = "other", Name = "Other" });
        await Until(() => FindDialog(frame) == null);
        Require(wire.Created.Count == 1 && requested.Count == 1, "leaving the visit or switching profiles retires the unsent draft");
        frame.Content = null; await Task.Delay(200);
        if (width < 640) auth.SelectProfile("viewer", profile: new() { Id = "viewer", Name = "Viewer", IsPrimary = true });
        Program.Log($"PASS: report issue at {width}px: the More menu offers it on a movie, series, season and episode only while reporting is on; it opens the dialog on the picked version, and View issue opens the report.");
    }

    private static async Task MediaInfoAsync(Frame frame, IssueStatusStore store, AuthService auth, Wire wire, bool extraLarge)
    {
        wire.Reset();
        var page = new ItemDetailPage { Width = frame.Width, Height = frame.Height };
        frame.Content = page; await Task.Delay(200);
        using var lifetime = new CancellationTokenSource();
        typeof(ItemDetailPage).GetField("_navigationCts", Private)!.SetValue(page, lifetime);
        var flyout = (MenuFlyout)page.FindName("MoreFlyout");
        MenuFlyoutItem[] MediaInfoEntries() => Flatten(flyout.Items).OfType<MenuFlyoutItem>()
            .Where(item => item.Text == "Media Info").ToArray();
        var movie = new MediaItemDetail { ContentId = "info-fixture", Type = "movie", Title = "1917" };
        page.ViewModel.Item = movie;
        typeof(ItemDetailPage).GetField("_currentContentId", Private)!.SetValue(page, movie.ContentId);
        void Build() => typeof(ItemDetailPage).GetMethod("BuildMoreFlyout", Private)!.Invoke(page, null);

        Require(!AuthorizationPolicy.CanCurateMetadata(auth), "Media Info starts with an unprivileged viewer");
        Build();
        Require(MediaInfoEntries().Length == 0, "a viewer sees no Media Info when the catalog offers no versions");
        const string mediaPath = "/fixture/private/feature.mkv";
        const string subtitleFileName = "feature.private.eng.srt";
        movie.Versions =
        [
            new FileVersion { FileId = 11, Resolution = "1080p", CodecVideo = "h264" },
            new FileVersion
            {
                FileId = 12, Resolution = "2160p", CodecVideo = "hevc", Container = "mkv", FileSize = 9000000000, Duration = 7140,
                FilePath = mediaPath,
                VideoTracks = [new VersionVideoTrack { Codec = "hevc", Width = 3840, Height = 2160, ColorRange = "tv" }],
                AudioTracks = [new AudioTrackInfo { Codec = "aac", Language = "eng", Channels = 2 }],
                SubtitleTracks = [new VersionSubtitleTrack { Codec = "srt", Language = "eng", External = true, FileName = subtitleFileName }],
            },
        ];
        await store.GetFreshAsync();
        Build();
        var mediaInfo = MediaInfoEntries().Single();
        Require(mediaInfo.Icon is ImageIcon { Source: Microsoft.UI.Xaml.Media.Imaging.SvgImageSource icon } &&
            icon.UriSource.AbsolutePath == "/Assets/Icons/info.svg", "Media Info uses the WebUI info icon");
        var menu = flyout.Items.Where(item => item.Visibility == Visibility.Visible).ToList();
        var index = menu.IndexOf(mediaInfo);
        Require(index >= 2 && index + 2 == menu.Count && menu[index - 1] is MenuFlyoutSeparator &&
            Localized.GetText(menu[index - 2]) == "web.detail.actions.startWatchParty" && menu[index + 1] is MenuFlyoutItem { Text: "Report an Issue" },
            "the viewer's info group follows the party group and ends with Report an issue");

        var suffix = extraLarge ? "extra-large" : "default";
        flyout.ShowAt((Button)page.FindName("MoreButton"));
        MenuFlyoutPresenter? presenter = null;
        await Until(() => (presenter = PopupElements<MenuFlyoutPresenter>(frame).FirstOrDefault()) is { ActualWidth: > 0 });
        var menuLabel = Descendants(presenter!).OfType<TextBlock>().Single(text => text.Text == "Media Info" && Shown(text));
        Require(Math.Abs(menuLabel.FontSize - (extraLarge ? 17.5 : 14)) < 0.1, $"Media Info follows the rendered menu text scale (measured {menuLabel.FontSize})");
        await MediaParityNativeFixture.CaptureAsync(presenter!, $"media-info-viewer-menu-{suffix}.png");
        flyout.Hide(); await Task.Delay(200);

        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(mediaInfo).GetPattern(PatternInterface.Invoke)).Invoke();
        ContentDialog? dialog = null;
        await Until(() => (dialog = PopupElements<ContentDialog>(frame).FirstOrDefault(candidate => Equals(candidate.Title, "Media Info"))) is { ActualWidth: > 0 });
        var sheet = dialog!;
        var headers = Descendants(sheet).OfType<Expander>().ToArray();
        Require(headers.Length == 2 && headers[0].IsExpanded && !headers[1].IsExpanded, "the highest-resolution version opens by default");
        var surface = Surface(sheet);
        Require(headers[0].ActualWidth >= surface.ActualWidth - 64, "the version sheet fills the dialog content area");
        var rows = Descendants(sheet).OfType<TextBlock>().Where(Shown).ToArray();
        foreach (var expected in new[] { "1917", "GENERAL", "MKV", "VIDEO", "HEVC", "3840x2160", "AUDIO", "SUBTITLE", "External", "SRT" })
            Require(rows.Any(text => text.Text == expected), "the viewer's Media Info sheet shows " + expected);
        var omittedRows = new HashSet<string>(["File", "File Path", "Color Range"], StringComparer.OrdinalIgnoreCase);
        Require(rows.All(text => !omittedRows.Contains(text.Text)) && string.IsNullOrEmpty(sheet.PrimaryButtonText) && string.IsNullOrEmpty(sheet.SecondaryButtonText),
            "the viewer sees a read-only technical sheet without file location rows or Color Range");
        Require(rows.All(text => !text.Text.Contains(mediaPath, StringComparison.Ordinal) && !text.Text.Contains(subtitleFileName, StringComparison.Ordinal)),
            "the viewer cannot see the media path or external subtitle filename even when present in the version data");
        Require(Math.Abs(rows.First(text => text.Text == "MKV").FontSize - (extraLarge ? 15 : 12)) < 0.1, "Media Info follows the dialog text scale");
        await MediaParityNativeFixture.CaptureAsync(surface, $"media-info-viewer-dialog-{suffix}.png");
        sheet.Hide(); await Until(() => !PopupElements<ContentDialog>(frame).Any(candidate => ReferenceEquals(candidate, sheet)));

        movie.Type = "series"; Build(); Require(MediaInfoEntries().Length == 0, "a series does not offer Media Info");
        movie.Type = "season"; Build(); Require(MediaInfoEntries().Length == 0, "a season does not offer Media Info");
        movie.Type = "episode"; Build(); Require(MediaInfoEntries().Length == 1, "an episode with versions offers Media Info");
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user", Permissions = [AuthorizationPolicy.MetadataCuration] });
        Build();
        Require(AuthorizationPolicy.CanCurateMetadata(auth) && flyout.Items.Contains(MediaInfoEntries().Single()) &&
            flyout.Items.OfType<MenuFlyoutSubItem>().Any(item => item.Text == "Manage"), "a curator gets one Media Info entry, outside Manage");
        frame.Content = null;
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        Program.Log($"PASS: Media Info at {suffix} text: viewer version gating, info-group position, read-only technical sheet and one curator entry outside Manage.");
    }

    private static IEnumerable<T> PopupElements<T>(Frame frame) => VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot)
        .Select(popup => popup.Child).OfType<FrameworkElement>().SelectMany(child => Descendants(child).Prepend(child)).OfType<T>();

    // --- one movie through every form state ---------------------------------------------------------------------------

    private static async Task MovieAsync(Frame frame, IssuesApi api, IssueStatusStore store, AccessibilityService accessibility, Wire wire, int width, string suffix)
    {
        wire.Reset();
        var (dialog, showing) = await Open(frame, api, store, accessibility, "movie", Versions(), null);
        try
        {
            Require(Texts(dialog).Contains("Report an issue") && Texts(dialog).Contains("1917") &&
                Texts(dialog).Contains("Details about this title are included. Only you and the admins can see your report.") && Texts(dialog).Contains("What's wrong?"), "the dialog's heading and its note: " + string.Join(" | ", Texts(dialog)));
            Require(Pills(dialog).Select(pill => Label(pill)).SequenceEqual(new[] { "Video", "Audio", "Subtitles", "Details or artwork", "Wrong version or edition", "Other" }), "categories in the server's order");
            Require(Pills(dialog).All(pill => !Pressed(pill)), "nothing is chosen at first");
            var picker = Descendants(dialog).OfType<ComboBox>().Single();
            Require(Shown(picker) && picker.Items.Cast<string>().First() == "All versions" && picker.SelectedIndex == 0, "a movie with two versions offers the picker, on All versions");
            Require(Texts(dialog).Contains("Details (optional)") && Descendants(dialog).OfType<TextBox>().First(field => field.AcceptsReturn).PlaceholderText == "For example, the audio is out of sync after the opening credits", "the details field");
            Require(!Command(dialog, "PrimaryButton").IsEnabled && Text(Command(dialog, "PrimaryButton")) == "Report issue" && Text(Command(dialog, "CloseButton")) == "Cancel", "Report issue waits for a category");
            await RequireLayout(frame, dialog, width, "form");
            if (suffix.Length > 0)
            {
                Require(Descendants(dialog).OfType<TextBlock>().First(text => text.Text == "What's wrong?").FontSize >= 17.4, "Extra Large scales the form");
                Require(Label(Pills(dialog).First()) == "Video" && Math.Abs(((TextBlock)Pills(dialog).First().Content).FontSize - 17.5) < 0.1, "pill text is scaled once");
            }
            await Capture(dialog, $"report-issue-movie{suffix}-{width}.png");

            Press(dialog, "Other");
            await Until(() => Texts(dialog).Contains("Describe the issue to report it under Other."));
            Require(Pressed(Pills(dialog).Last()) && Texts(dialog).Contains("Details") && !Command(dialog, "PrimaryButton").IsEnabled, "Other needs details");
            await Capture(dialog, $"report-issue-other{suffix}-{width}.png");
            if (suffix.Length > 0) return;

            var box = Descendants(dialog).OfType<TextBox>().First(field => field.AcceptsReturn);
            box.Text = new string('a', 2001);
            await Until(() => Texts(dialog).Contains("Keep it under 2000 characters."));
            Require(!Command(dialog, "PrimaryButton").IsEnabled && !Texts(dialog).Contains("Describe the issue to report it under Other."), "over 2000 characters");
            await RequireLayout(frame, dialog, width, "too long");
            await Capture(dialog, $"report-issue-too-long-{width}.png");

            Press(dialog, "Video");
            box.Text = "  Green blocks after twenty minutes.  ";
            picker.SelectedIndex = 2;
            await Until(() => Command(dialog, "PrimaryButton").IsEnabled);
            await RequireLayout(frame, dialog, width, "filled");
            await Capture(dialog, $"report-issue-movie-filled-{width}.png");

            var hold = wire.Hold = new TaskCompletionSource();
            Invoke(Command(dialog, "PrimaryButton"));
            try
            {
                await Until(() => wire.Created.Count == 1 && Text(Command(dialog, "PrimaryButton")) == "Sending…" && !box.IsEnabled && Pills(dialog).All(pill => !pill.IsEnabled) && !picker.IsEnabled);
                var corner = ((Grid)Surface(dialog).Child).Children.OfType<Button>().Single();
                Require(!corner.IsEnabled && !Command(dialog, "CloseButton").IsEnabled, "the close controls are disabled until the POST answers");
                dialog.Hide(); // Same dismissal path as the corner button; Closing must veto it while sending.
                await Task.Delay(100);
                Require(FindDialog(frame) == dialog, "dismissal cannot discard a pending receipt");
                await Capture(dialog, $"report-issue-sending-{width}.png");
            }
            finally { hold.TrySetResult(); }
            await Until(() => dialog.Model.Created != null);
            var body = wire.Created.Single();
            Require(body.GetProperty("target").GetProperty("kind").GetString() == "movie" && body.GetProperty("target").GetProperty("content_id").GetString() == "c-movie" &&
                body.GetProperty("category").GetString() == "video" && body.GetProperty("description").GetString() == "Green blocks after twenty minutes." &&
                body.GetProperty("media_file_id").GetString() == "12" && Guid.TryParse(body.GetProperty("submission_id").GetString(), out _), "the sent body: " + body);
            await Until(() => Texts(dialog).Contains("Issue reported") && Text(Command(dialog, "PrimaryButton")) == "View issue" && Text(Command(dialog, "CloseButton")) == "Done");
            Require(Texts(dialog).Contains("Thanks. You'll be notified when an admin replies or updates it."), "the thanks");
            var view = Command(dialog, "PrimaryButton"); var done = Command(dialog, "CloseButton");
            var surface = Surface(dialog);
            var viewAt = view.TransformToVisual(surface).TransformPoint(new()); var doneAt = done.TransformToVisual(surface).TransformPoint(new());
            Require(width >= 640 ? viewAt.X < doneAt.X : doneAt.Y < viewAt.Y, $"View issue then Done (stacked: Done first): view {viewAt}, done {doneAt}");
            await RequireLayout(frame, dialog, width, "sent");
            await Capture(dialog, $"report-issue-sent-{width}.png");
            Invoke(done);
            await showing;
            Require(dialog.ViewReportId == null, "Done opens nothing");
            Program.Log($"PASS: report issue at {width}px: a movie's form, Other's details, the limit, Sending…, the sent body and the thanks.");
        }
        finally { dialog.Hide(); await Task.Delay(150); }
    }

    // --- series, season and episode ---------------------------------------------------------------------------------

    private static async Task KindsAsync(Frame frame, IssuesApi api, IssueStatusStore store, AccessibilityService accessibility, Wire wire, int width)
    {
        foreach (var (kind, subject, versions) in new[]
        {
            ("series", "Severance", Versions()), ("season", "Severance · Season 2", Versions()),
            ("episode", "1883 · S01E02 · Behind Us, a Cliff", Versions()), ("episode-single", "1883 · S01E02 · Behind Us, a Cliff", Versions().Take(1).ToArray()),
        })
        {
            wire.Reset();
            var realKind = kind == "episode-single" ? "episode" : kind;
            var (dialog, showing) = await Open(frame, api, store, accessibility, realKind, versions, null);
            try
            {
                Require(dialog.Model.SubjectText == subject && Texts(dialog).Contains(subject), kind + " subject: " + dialog.Model.SubjectText);
                var picker = Descendants(dialog).OfType<ComboBox>().Single();
                Require(Shown(picker) == (kind == "episode"), kind + " version picker " + Shown(picker));
                await RequireLayout(frame, dialog, width, kind);
                await Capture(dialog, $"report-issue-{kind}-{width}.png");
                Press(dialog, "Subtitles");
                Invoke(Command(dialog, "PrimaryButton"));
                await Until(() => dialog.Model.Created != null);
                var body = wire.Created.Single();
                Require(body.GetProperty("target").GetProperty("kind").GetString() == realKind && !body.TryGetProperty("media_file_id", out _), kind + " body: " + body);
                Invoke(Command(dialog, "CloseButton")); await showing;
            }
            finally { dialog.Hide(); await Task.Delay(150); }
        }
        Program.Log($"PASS: report issue at {width}px: a series and a season name themselves without a picker; an episode with two versions has one, with one version none.");
    }

    // --- every refusal, and a retry keeping its submission id -------------------------------------------------------------

    private static async Task RefusalsAsync(Frame frame, IssuesApi api, IssueStatusStore store, AccessibilityService accessibility, Wire wire, int width)
    {
        wire.Reset();
        var (dialog, showing) = await Open(frame, api, store, accessibility, "movie", Versions(), null);
        try
        {
            Press(dialog, "Audio");
            foreach (var (mode, text) in new[]
            {
                ("later", "You can't report more issues right now. Try again later."),
                ("quota", "You have too many open issues. You can report more once some are resolved."),
                ("disabled", "Issues are turned off on this server."),
                ("unavailable", "This title isn't available to you anymore."),
                ("words", "This report needs a version."),
                ("generic", "Couldn't report this issue. Try again."),
            })
            {
                wire.Refuse = mode;
                Invoke(Command(dialog, "PrimaryButton"));
                await Until(() => dialog.Model.Error == text && Texts(dialog).Contains(text) && Command(dialog, "PrimaryButton").IsEnabled);
                if (mode == "later") { await RequireLayout(frame, dialog, width, "refused"); await Capture(dialog, $"report-issue-refused-{width}.png"); }
            }
            var ids = wire.Created.Select(body => body.GetProperty("submission_id").GetString()).Distinct().ToArray();
            Require(wire.Created.Count == 6 && ids.Length == 1, "retries of the same report keep its submission id: " + string.Join(",", ids));
            Descendants(dialog).OfType<TextBox>().First(field => field.AcceptsReturn).Text = "Now with details";
            wire.Refuse = null;
            await Until(() => Command(dialog, "PrimaryButton").IsEnabled);
            Invoke(Command(dialog, "PrimaryButton"));
            await Until(() => dialog.Model.Created != null);
            Require(wire.Created.Last().GetProperty("submission_id").GetString() != ids[0], "a changed report is a new submission");
            Invoke(Command(dialog, "CloseButton")); await showing;
            Program.Log($"PASS: report issue at {width}px: the daily limit, the open-report limit, turned off, unavailable, the server's words and the generic line; a retry keeps its submission id and a change does not.");
        }
        finally { dialog.Hide(); await Task.Delay(150); }
    }

    // --- the dialog's own status read: failed with Try again; the tracker notice ------------------------------------------

    private static async Task StatusAsync(Frame frame, IssuesApi api, IssueStatusStore store, AccessibilityService accessibility, Wire wire, int width)
    {
        wire.Reset(); wire.Status = "fail";
        var (dialog, showing) = await Open(frame, api, store, accessibility, "movie", Versions(), null, ReportIssueStatusState.Failed);
        try
        {
            Press(dialog, "Video");
            var retry = Descendants(dialog).OfType<Button>().First(button => Text(button) == "Try again");
            Require(Shown(retry) && !Command(dialog, "PrimaryButton").IsEnabled, "a failed status read offers Try again and keeps Report issue off");
            await RequireLayout(frame, dialog, width, "status failed");
            await Capture(dialog, $"report-issue-status-failed-{width}.png");
            wire.Status = "tracker";
            Invoke(retry);
            await Until(() => dialog.Model.StatusState == ReportIssueStatusState.Ready && Command(dialog, "PrimaryButton").IsEnabled);
            Require(Texts(dialog).Contains("Details about this title are included. Only you and the admins can see your report in Silo. It's also sent, with your name, to the issue tracker the admins use."), "the tracker notice");
            await RequireLayout(frame, dialog, width, "tracker");
            await Capture(dialog, $"report-issue-tracker-{width}.png");
            Invoke(Command(dialog, "CloseButton")); await showing;
            Program.Log($"PASS: report issue at {width}px: a failed status read with Try again, then the tracker notice.");
        }
        finally { dialog.Hide(); await Task.Delay(150); wire.Status = "available"; }
    }

    private static async Task LiveDisclosureAndLocaleAsync(Frame frame, IssuesApi api, IssueStatusStore store, AccessibilityService accessibility, Wire wire)
    {
        wire.Reset();
        var versions = Versions();
        versions[1].PresentationPartIndex = 2;
        versions[1].PresentationPartTotal = 2;
        var (dialog, showing) = await Open(frame, api, store, accessibility, "movie", versions, "12");
        var locales = LocaleService.Shared;
        var previous = locales.Current.Resolution;
        try
        {
            Press(dialog, "Audio");
            var note = Descendants(dialog).OfType<TextBox>().First(field => field.AcceptsReturn);
            note.Text = "Audio drops in the second part.";
            var picker = Descendants(dialog).OfType<ComboBox>().Single();
            var originalLabel = (string)picker.SelectedItem;
            Require(originalLabel.EndsWith(" · Part 2", StringComparison.Ordinal), "the chosen file is a multipart version");

            wire.Status = "tracker";
            await store.GetFreshAsync();
            await Until(() => Texts(dialog).Any(text => text.EndsWith(AppStrings.Get("web.issues.report.descriptionTracker"), StringComparison.Ordinal)) && Command(dialog, "PrimaryButton").IsEnabled);
            Require(note.Text == "Audio drops in the second part." && wire.Created.Count == 0, "the disclosure changes without losing or sending the draft");

            wire.Refuse = "quota";
            Invoke(Command(dialog, "PrimaryButton"));
            var originalError = AppStrings.Get("web.issues.report.error.quota");
            await Until(() => Texts(dialog).Contains(originalError) && !dialog.Model.IsSending);

            locales.Apply(locales.Create(AppLocaleResolution.Resolve("de", [], "en-US")));
            await Until(() => Texts(dialog).Contains(AppStrings.Get("web.issues.report.error.quota")) && (string)picker.SelectedItem != originalLabel);
            Require(!Texts(dialog).Contains(originalError) && ((string)picker.SelectedItem).EndsWith(" · Teil 2", StringComparison.Ordinal), "the refusal and part label use the new locale");
            Require(dialog.Model.FileId == "12" && note.Text == "Audio drops in the second part.", "relocalizing preserves the file and draft");
            Invoke(Command(dialog, "CloseButton")); await showing;
        }
        finally
        {
            dialog.Hide();
            locales.Apply(locales.Create(previous));
            wire.Reset();
            await Task.Delay(150);
        }
    }

    // --- helpers -----------------------------------------------------------------------------------------------------------

    private static FileVersion[] Versions() =>
        [new() { FileId = 11, EditionRaw = "Theatrical", Resolution = "1080p" }, new() { FileId = 12, EditionRaw = "Director's Cut", Resolution = "2160p", Hdr = true, CodecVideo = "hevc" }];

    private static IssueTarget Subject(string kind) => kind switch
    {
        "series" => new() { Kind = kind, Title = "Severance" },
        "season" => new() { Kind = kind, Title = "Severance", SeasonNumber = 2 },
        "episode" => new() { Kind = kind, Title = "1883", SeasonNumber = 1, EpisodeNumber = 2, EpisodeTitle = "Behind Us, a Cliff" },
        _ => new() { Kind = kind, Title = "1917" },
    };

    private static async Task<(ReportIssueDialog Dialog, Windows.Foundation.IAsyncOperation<ContentDialogResult> Showing)> Open(Frame frame, IssuesApi api,
        IssueStatusStore store, AccessibilityService accessibility, string kind, FileVersion[] versions, string? defaultFileId,
        ReportIssueStatusState settle = ReportIssueStatusState.Ready)
    {
        var model = new ReportIssueViewModel(api, store, kind, "c-" + kind, Subject(kind), versions, defaultFileId);
        var dialog = new ReportIssueDialog(model, accessibility) { XamlRoot = frame.XamlRoot };
        var showing = dialog.ShowAsync();
        await Until(() => model.StatusState == settle && dialog.IsLoaded);
        await Task.Delay(250); dialog.UpdateLayout();
        return (dialog, showing);
    }

    private static ReportIssueDialog? FindDialog(Frame frame) => VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot)
        .Select(popup => popup.Child).OfType<FrameworkElement>().SelectMany(child => Descendants(child).Prepend(child)).OfType<ReportIssueDialog>().FirstOrDefault();

    private static PillButton[] Pills(ReportIssueDialog dialog) => Descendants(dialog).OfType<PillButton>().ToArray();
    private static string Label(PillButton pill) => ((TextBlock)pill.Content).Text;
    private static bool Pressed(PillButton pill) =>
        ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(pill).GetPattern(PatternInterface.Toggle)).ToggleState == ToggleState.On;
    private static void Press(ReportIssueDialog dialog, string label) => Invoke(Pills(dialog).Single(pill => Label(pill) == label));

    private static Button Command(ReportIssueDialog dialog, string name) => Descendants(dialog).OfType<Button>().Single(button => button.Name == name);
    private static Border Surface(ContentDialog dialog) => Descendants(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement");
    private static string Text(Button button) => button.Content switch
    {
        string text => text,
        TextBlock block => block.Text,
        _ => string.Join("", Descendants(button).OfType<TextBlock>().Select(block => block.Text)),
    };
    private static List<string> Texts(ReportIssueDialog dialog) => Descendants(dialog).OfType<TextBlock>().Where(text => Shown(text)).Select(text => text.Text).ToList();

    private static bool Shown(FrameworkElement element)
    {
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return element.ActualHeight > 0;
    }

    /// <summary>
    /// The dialog fits the window with its 16px margin; the commands sit fully inside it, below the content; every shown text
    /// ends inside the surface and keeps every line; the content's scrollbar sits past the form.
    /// </summary>
    private static async Task RequireLayout(Frame frame, ReportIssueDialog dialog, int width, string where)
    {
        dialog.UpdateLayout(); await Task.Delay(120);
        var surface = Surface(dialog);
        var root = frame.XamlRoot.Size;
        var surfaceAt = surface.TransformToVisual(null).TransformPoint(new());
        Require(surface.ActualWidth <= Math.Min(448, root.Width - 32) + 1 && surfaceAt.X >= 15 && surfaceAt.X + surface.ActualWidth <= root.Width - 15 &&
            surfaceAt.Y >= 0 && surfaceAt.Y + surface.ActualHeight <= root.Height + 1, $"{where}: the dialog ({surfaceAt.X:0},{surfaceAt.Y:0} {surface.ActualWidth:0}x{surface.ActualHeight:0}) fits the {root.Width}x{root.Height} window");
        var scroll = Descendants(surface).OfType<ScrollViewer>().First(viewer => viewer.Content is StackPanel);
        var scrollBottom = scroll.TransformToVisual(surface).TransformPoint(new(0, scroll.ActualHeight)).Y;
        foreach (var name in new[] { "PrimaryButton", "CloseButton" })
        {
            var button = Command(dialog, name);
            var at = button.TransformToVisual(surface).TransformPoint(new());
            Require(at.X >= 0 && at.Y >= scrollBottom - 1 && at.X + button.ActualWidth <= surface.ActualWidth + 1 && at.Y + button.ActualHeight <= surface.ActualHeight + 1,
                $"{where}: {name} sits fully inside the dialog, below its content");
        }
        foreach (var text in Descendants(surface).OfType<TextBlock>().Where(text => Shown(text) && text.Text.Length > 0))
        {
            var bounds = text.TransformToVisual(surface).TransformBounds(new Windows.Foundation.Rect(0, 0, text.ActualWidth, text.ActualHeight));
            Require(bounds.Right <= surface.ActualWidth + 1, $"{where}: \"{text.Text}\" ends at {bounds.Right:0} past the dialog ({surface.ActualWidth:0})");
            if (text.TextTrimming != TextTrimming.None) continue;
            if (text.TextWrapping != TextWrapping.NoWrap)
            {
                var wanted = text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom;
                Require(text.ActualHeight + 1.5 >= wanted, $"{where}: \"{text.Text}\" is cut: {text.ActualHeight:0} of {wanted:0} high");
                continue;
            }
            var probe = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontWeight = text.FontWeight, FontFamily = text.FontFamily };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Require(text.ActualWidth + 1.5 >= probe.DesiredSize.Width, $"{where}: \"{text.Text}\" is cut: {text.ActualWidth:0} of {probe.DesiredSize.Width:0} wide");
        }
        var form = (FrameworkElement)scroll.Content;
        var formRight = form.TransformToVisual(surface).TransformPoint(new(form.ActualWidth, 0)).X;
        // Whichever scroller scrolls (the content's own, or the dialog template's), its bar sits past the form's fields.
        foreach (var viewer in Descendants(surface).OfType<ScrollViewer>().Where(viewer => viewer.ScrollableHeight > 0 && OwnerTextBox(viewer) == null))
        {
            VisualStateManager.GoToState(viewer, "MouseIndicator", false); await Task.Delay(250);
            foreach (var bar in Descendants(viewer).OfType<ScrollBar>().Where(candidate => candidate.Orientation == Orientation.Vertical && OwnScroller(candidate) == viewer && candidate.ActualWidth > 0))
            {
                var barLeft = bar.TransformToVisual(surface).TransformPoint(new()).X;
                Require(barLeft >= formRight - 1, $"{where}: the scrollbar ({barLeft:0}) sits past the form ({formRight:0})");
            }
        }
        RequireBody(dialog, $"{where} at {width}");
        Program.Log($"TRACE {where} at {width}: dialog {surface.ActualWidth:0}x{surface.ActualHeight:0}, form ends at {formRight:0}, scrollable {scroll.ScrollableHeight:0}.");
    }

    /// <summary>
    /// The body takes all the height between the header and the commands: it ends 16px (gap-4) above them. Every text in it is
    /// either wholly inside the visible area or beyond an edge the body can scroll toward; a scrolling body opens its 16px lane
    /// and fades its foot while there is more below, and a body that fits has neither.
    /// </summary>
    internal static void RequireBody(ReportIssueDialog dialog, string where)
    {
        var surface = Surface(dialog);
        var scroll = Descendants(surface).OfType<ScrollViewer>().First(viewer => viewer.Content is StackPanel);
        var body = (FrameworkElement)scroll.Content;
        var bottom = scroll.TransformToVisual(surface).TransformPoint(new(0, scroll.ActualHeight)).Y;
        var commandsTop = new[] { "PrimaryButton", "CloseButton" }.Min(name => Command(dialog, name).TransformToVisual(surface).TransformPoint(new()).Y);
        Require(Math.Abs(commandsTop - bottom - 16) <= 1.5, $"{where}: the body ends {commandsTop - bottom:0.#}px above the commands, not 16");
        var root = dialog.XamlRoot!.Size;
        Require(surface.ActualHeight <= Math.Max(160, root.Height - 64) + 1, $"{where}: the dialog ({surface.ActualHeight:0}) is taller than the {root.Height:0} window allows");
        var scrolls = scroll.ScrollableHeight > 0.5;
        foreach (var text in Descendants(body).OfType<TextBlock>().Where(text => text.Text.Length > 0 && Shown(text)))
        {
            var bounds = text.TransformToVisual(scroll).TransformBounds(new Windows.Foundation.Rect(0, 0, text.ActualWidth, text.ActualHeight));
            if (bounds.Top >= -1 && bounds.Bottom <= scroll.ActualHeight + 1) continue;
            var below = bounds.Bottom > scroll.ActualHeight + 1 && scroll.VerticalOffset < scroll.ScrollableHeight - 0.5;
            var above = bounds.Top < -1 && scroll.VerticalOffset > 0.5;
            Require(scrolls && (below || above), $"{where}: \"{text.Text}\" ({bounds.Top:0}-{bounds.Bottom:0}) is cut by the body's edge ({scroll.ActualHeight:0}) with nothing to scroll to");
        }
        var more = (FrameworkElement)typeof(ReportIssueDialog).GetField("_more", Private)!.GetValue(dialog)!;
        var expectMore = scrolls && scroll.VerticalOffset < scroll.ScrollableHeight - 0.5;
        Require(Math.Abs(body.Margin.Right - (scrolls ? 16 : 0)) < 0.5, $"{where}: the scroll lane is {body.Margin.Right} while scrollable {scrolls}");
        Require((more.Visibility == Visibility.Visible) == expectMore, $"{where}: the fade is {more.Visibility} with {scroll.ScrollableHeight - scroll.VerticalOffset:0}px below");
        var less = (FrameworkElement)typeof(ReportIssueDialog).GetField("_less", Private)!.GetValue(dialog)!;
        Require((less.Visibility == Visibility.Visible) == (scrolls && scroll.VerticalOffset > 0.5), $"{where}: the top fade is {less.Visibility} at offset {scroll.VerticalOffset:0}");
    }

    private static TextBox? OwnerTextBox(DependencyObject element)
    {
        for (var node = VisualTreeHelper.GetParent(element); node != null; node = VisualTreeHelper.GetParent(node))
            if (node is TextBox box) return box;
        return null;
    }

    private static ScrollViewer? OwnScroller(DependencyObject element)
    {
        for (var node = VisualTreeHelper.GetParent(element); node != null; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer viewer) return viewer;
        return null;
    }

    private static IEnumerable<MenuFlyoutItemBase> Flatten(IEnumerable<MenuFlyoutItemBase> items) =>
        items.SelectMany(item => item is MenuFlyoutSubItem sub ? Flatten(sub.Items).Prepend(item) : [item]);

    private static async Task Capture(FrameworkElement element, string name)
    {
        element.UpdateLayout(); await Task.Delay(120);
        try { await MediaParityNativeFixture.CaptureAsync(element, name); }
        catch (Exception error) { Program.Log($"Capture {name} unavailable: {error.Message}"); }
    }

    private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException("Report issue: " + message); }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> ready)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            await Task.Delay(20);
            if (ready()) { await Task.Delay(60); if (ready()) return; }
        }
        throw new InvalidOperationException("Report issue fixture did not settle.");
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var d in Descendants(child)) yield return d; }
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, Func<object>> factories) : IServiceProvider
    {
        public object? GetService(Type type) => factories.TryGetValue(type, out var factory) ? factory() : fallback.GetService(type);
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal string Status = "available";
        internal string? Refuse;
        internal TaskCompletionSource? Hold;
        internal readonly List<JsonElement> Created = [];

        internal void Reset() { Status = "available"; Refuse = null; Hold = null; Created.Clear(); }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(value as string ?? JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Problem(HttpStatusCode status, string type, string? detail, TimeSpan? retryAfter = null)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { type = "https://silo.invalid/docs/api/v2/problems/" + type, status = (int)status, detail }),
                    System.Text.Encoding.UTF8, "application/problem+json"),
            };
            if (retryAfter is { } delay) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(delay);
            return response;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var categories = new[] { "video", "audio", "subtitles", "metadata", "version", "other" };
            if (path == "/api/v2/issues/status")
                return Status switch
                {
                    "fail" => Problem(HttpStatusCode.InternalServerError, "internal", null),
                    "fail-menu" => Problem(HttpStatusCode.BadRequest, "bad_request", null),
                    "disabled" => Json(new { allowed = false, categories = Array.Empty<string>(), comments_supported = false, revision = "r-off", shared_with_tracker = false, state = "disabled" }),
                    _ => Json(new { allowed = true, categories, comments_supported = true, revision = "r-" + Status, shared_with_tracker = Status == "tracker", state = "available" }),
                };
            if (path == "/api/v2/issues" && request.Method == HttpMethod.Post)
            {
                var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
                Created.Add(sent);
                if (Hold is { } hold) await hold.Task.WaitAsync(ct);
                return Refuse switch
                {
                    "later" => Problem(HttpStatusCode.TooManyRequests, "rate_limited", "Daily limit reached.", TimeSpan.FromHours(3)),
                    "quota" => Problem(HttpStatusCode.TooManyRequests, "rate_limited", "Too many open issues."),
                    "disabled" => Problem(HttpStatusCode.Conflict, "capability_disabled", "Issues are off."),
                    "unavailable" => Problem(HttpStatusCode.NotFound, "not_found", "Not found."),
                    "words" => Problem(HttpStatusCode.UnprocessableEntity, "validation_failed", "This report needs a version."),
                    "generic" => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream") },
                    _ => Json(new
                    {
                        id = "rep-new", issue_id = "iss-new", status = "open", category = sent.GetProperty("category").GetString(), receipt = false,
                        target = new { kind = sent.GetProperty("target").GetProperty("kind").GetString(), content_id = sent.GetProperty("target").GetProperty("content_id").GetString(), title = "1917" },
                        version = (object?)null, description = "", playback_attached = false,
                        created_at = "2026-11-30T12:00:00Z", updated_at = "2026-11-30T12:00:00Z", resolved_at = (string?)null,
                    }, HttpStatusCode.Created),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
