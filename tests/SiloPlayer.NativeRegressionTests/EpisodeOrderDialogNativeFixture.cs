using System.Net;
using System.Net.Http.Headers;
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
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static partial class EpisodeOrderDialogNativeFixture
{
    private const string Series = "series-order";
    private const string Title = "The Gate";
    private const string LibraryOrder = "Episode order: TVDB aired order (library default)";
    private const string GenericConflict = "Someone else changed this series' episode order since you opened it.";
    private const string Refused = "Couldn't save the episode order.";
    private const string Saved = "The episode order is saved, but renumbering didn't start.";
    private const string Failed = "The order is saved, but renumbering The Gate failed. Refresh the series to try again.";

    internal static async Task RunAsync(bool preview = false, bool arranger = false)
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)slot.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://episode-order-native.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        var catalog = new CatalogApi(client);
        var maintenance = new MediaMaintenanceApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "episode-order-settings"));
        var settingsApi = new SettingsApi(client);
        var cache = new ItemDetailPrefetchCache(catalog, auth);
        DetailCacheInvalidation.Attach(cache);
        var toast = new ToastService();
        var frame = new Frame();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var toasts = new ToastContainer();
        root.Children.Add(frame);
        root.Children.Add(toasts);
        var window = new Window { Content = root };
        var activity = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Services.EpisodeOrderActivity")!;
        using var local = new ServiceCollection()
            .AddSingleton(client).AddSingleton(auth).AddSingleton(catalog).AddSingleton(maintenance).AddSingleton(http)
            .AddSingleton(_ => new ImageService(Path.Combine(Program.ResultDirectory, "episode-order-artwork")))
            .AddSingleton(new EpisodeOrderApi(client, maintenance))
            .AddSingleton(activity, Activator.CreateInstance(activity, nonPublic: true)!)
            .AddSingleton(new DetailMetadataChangeHub(cache, coalesceWindow: TimeSpan.FromMilliseconds(40)))
            .AddSingleton(cache).AddSingleton(settings).AddSingleton(settingsApi).AddSingleton(toast)
            .AddSingleton(new UICustomizationService(settingsApi))
            .AddSingleton(new AccessibilityService(settings, new ThemeService(settings, settingsApi)))
            .AddSingleton(new NavigationService { Frame = frame })
            .AddTransient(_ => new ItemDetailViewModel(catalog, cache)).BuildServiceProvider();
        slot.SetValue(null, new Services(local, original));
        toast.Register(toasts, root.DispatcherQueue);
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1240, 830));
            window.AppWindow.Show(false);
            await Until(() => frame.XamlRoot != null, "fixture root");

            auth.SetCurrentUser(new() { Id = "admin", Role = "admin" });
            if (preview || arranger)
            {
                wire.CapabilitySupported = true;
                wire.PreviewFixture = true;
                var target = await Navigate(Series);
                Task<ContentDialog> OpenFixtureAsync(bool ready) => OpenAsync(target, waitForFit: ready);
                if (preview) await RunPreviewAsync(root, window, settings, wire, OpenFixtureAsync);
                else
                {
                    await CheckShortWidePreviewAsync(root, window, settings, OpenFixtureAsync);
                    wire.PreviewFixture = false;
                    wire.ArrangerFixture = true;
                    await RunArrangerAsync(root, window, settings, wire, target, toasts, OpenFixtureAsync);
                    await RunSeasonDetailsAsync(root, window, settings, wire, toasts, OpenFixtureAsync);
                    await RunSeasonDragAsync(root, window, settings, wire, OpenFixtureAsync);
                }
                return;
            }
            var page = await Navigate("series-legacy");
            await Until(() => wire.CapabilityReads >= 2, "legacy capability response");
            Check(Entry(page) == null && !SummaryVisible(page), "A missing capability shows Episode Order.");
            wire.CapabilitySupported = true;
            page = await Navigate("series-no-route");
            await Until(() => wire.MissingRouteReads > 0, "old episode-order route");
            Check(Entry(page) == null && !SummaryVisible(page), "An old route shows Episode Order.");
            await CaptureHiddenSummaryAsync(page, "episode-order-unsupported");
            client.SetBaseUrl("http://episode-order-native.invalid");
            page = await Navigate("series-http");
            Check(Entry(page) == null && !SummaryVisible(page), "An HTTP server shows Episode Order.");
            client.SetBaseUrl("https://episode-order-native.invalid");
            auth.SetCurrentUser(new() { Id = "viewer", Role = "user" });
            var beforeViewer = wire.OrderReads;
            page = await Navigate("series-viewer");
            var viewerMenu = Entry(page) != null;
            var viewerSummary = SummaryVisible(page);
            Check(!viewerMenu && !viewerSummary && wire.OrderReads == beforeViewer,
                $"A viewer sees or requests Episode Order. Menu={viewerMenu}, summary={viewerSummary}, " +
                $"reads={beforeViewer}->{wire.OrderReads}, last item={wire.LastOrderItem}.");
            await CaptureHiddenSummaryAsync(page, "episode-order-viewer");
            auth.SetCurrentUser(new() { Id = "curator", Role = "user", Permissions = ["metadata_curation"] });
            wire.Curator = true;
            page = await Navigate("series-curator");
            await Until(() => Entry(page) != null && HasText(Summary(page), LibraryOrder), "curator entry and summary");
            wire.Curator = false;
            auth.SetCurrentUser(new() { Id = "admin", Role = "admin" });
            page = await Navigate("series-many");
            await Until(() => page.ViewModel.Seasons.Count == 2 && HasText(Summary(page), LibraryOrder), "multi-season summary");
            await CaptureSummaryAsync(page, "episode-order-series-summary-multiple");
            page = await Navigate(Series);
            await Until(() => Entry(page) != null && HasText(Summary(page), LibraryOrder), "admin entry and summary");
            var manage = Manage(page);
            var ranked = manage.Items.OfType<MenuFlyoutItem>().Select(AutomationProperties.GetAutomationId).ToList();
            Check(ranked.IndexOf("episode-order") == ranked.IndexOf("split") + 1, "Episode Order is outside its Manage position.");
            await CaptureSummaryAsync(page, "episode-order-series-summary-single");
            Program.Log("PASS: Episode Order is under Manage after Split, visible to admins and curators, hidden from viewers and unsupported servers.");

            var dialog = await OpenAsync(page, fromMenu: true);
            Check(!Primary(dialog).IsEnabled && Radio(dialog, "episode-order-layout-custom").IsEnabled,
                "An untouched order permits Apply or Arrange myself is unavailable.");
            await CaptureDialogAsync(dialog, "episode-order-wide");
            CheckLayoutSwitch(dialog, wide: true);
            var popup = await OpenPickerAsync(dialog, "episode-order-picker", "episode-order-source-library");
            Check(!Radio(popup, "episode-order-option-dvd").IsEnabled && !Radio(popup, "episode-order-source-tmdb").IsEnabled,
                "Library order or absent provider is selectable.");
            CheckPlainChoice(Radio(popup, "episode-order-source-library"));
            CheckPlainChoice(Radio(popup, "episode-order-option-dvd"));
            await MediaParityNativeFixture.CaptureAsync(popup, "episode-order-source-wide.png");
            Select(Radio(popup, "episode-order-source-tvdb"));
            await Until(() => Find<RadioButton>(popup, "episode-order-option-dvd")?.IsEnabled == true, "DVD option");
            Select(Radio(popup, "episode-order-option-dvd"));
            await Until(() => wire.FitQueries.Any(query => query.Contains("file_order=tmdb")) &&
                HasText(dialog, "TMDB aired order") && HasText(dialog, "6 of 6 file titles match") && Primary(dialog).IsEnabled,
                "automatic title-matching file naming and preview");
            popup = await OpenPickerAsync(dialog, "episode-order-files", "episode-order-file-option-order");
            Check(HasText(popup, "Every file placed") && HasText(popup, "How Silo reads file names:"), "File picker omits fits or its explanation.");
            CheckPlainChoice(Radio(popup, "episode-order-file-option-tmdb"));
            Check(Find<FrameworkElement>(popup, "episode-order-file-option-indicator") != null, "File picker lacks the selected check.");
            await MediaParityNativeFixture.CaptureAsync(popup, "episode-order-files-wide.png");
            Select(Radio(popup, "episode-order-file-option-tvdb"));
            await Until(() => HasText(dialog, "TVDB aired order"), "explicit file naming");
            Click(Command(dialog, "CloseButton"));
            await Until(() => dialog.PrimaryButtonText == "Discard" && VisibleText(dialog, "Discard your changes?")
                && VisibleText(dialog, "The series keeps its current episode order."), "visible discard confirmation");
            await CaptureDialogAsync(dialog, "episode-order-discard");
            Click(Command(dialog, "CloseButton"));
            await Until(() => dialog.PrimaryButtonText == "Apply order", "keep editing");
            Check(Primary(dialog).IsEnabled, "Keep editing dropped the draft.");
            Click(Command(dialog, "CloseButton"));
            await Until(() => dialog.PrimaryButtonText == "Discard", "second discard confirmation");
            Click(Primary(dialog));
            await Until(() => PopupDialog(root) == null, "discarded editor closed");
            Check(wire.Writes == 0, "Discard sent a save.");
            Program.Log("PASS: source, order and file pickers keep the draft, choose the best title match, and discard without writing.");

            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740));
            await Until(() => root.XamlRoot.Size.Width < 500, "narrow viewport");
            dialog = await OpenAsync(page);
            await CaptureDialogAsync(dialog, "episode-order-narrow");
            CheckLayoutSwitch(dialog, wide: false);
            dialog.Hide();
            await Until(() => PopupDialog(root) == null, "narrow editor closed");
            var style = settings.Load(); style.UiTextScale = "large"; settings.Save(style);
            dialog = await OpenAsync(page);
            await CaptureDialogAsync(dialog, "episode-order-large");
            CheckTextScale(dialog, 1.125);
            dialog.Hide();
            await Until(() => PopupDialog(root) == null, "large editor closed");
            style.UiTextScale = "x-large"; settings.Save(style);
            dialog = await OpenAsync(page);
            await CaptureDialogAsync(dialog, "episode-order-extra-large");
            CheckTextScale(dialog, 1.25);
            popup = await OpenPickerAsync(dialog, "episode-order-picker", "episode-order-source-library");
            await MediaParityNativeFixture.CaptureAsync(popup, "episode-order-source-extra-large.png");
            var sourceText = Desc<TextBlock>(popup).First(t => t.Text == "Library default · TVDB");
            Check(Math.Abs(sourceText.FontSize - 17.5) < .1, "The picker label has the wrong Extra Large size.");
            ((Flyout)Find<Button>(dialog, "episode-order-picker")!.Flyout).Hide();
            Click(Find<Button>(dialog, "episode-order-files-compact")!);
            await Until(() => Find<Button>(dialog, "episode-order-files")?.Visibility == Visibility.Visible
                && VisibleText(dialog, "Provider seasons"), "recomputed Extra Large header");
            CheckTextScale(dialog, 1.25);
            dialog.Hide();
            await Until(() => PopupDialog(root) == null, "extra-large editor closed");
            style.UiTextScale = "default"; settings.Save(style);
            Program.Log("PASS: available pickers and pinned commands fit wide, narrow, Large and Extra Large layouts.");

            wire.NextWrite = "conflict";
            wire.ConflictReadGate = Gate();
            dialog = await OpenAsync(page);
            Select(Radio(dialog, "episode-order-layout-absolute"));
            Click(Primary(dialog));
            await Until(() => HasText(dialog, GenericConflict) && !HasText(dialog, "It's now"), "generic conflict");
            await CaptureDialogAsync(dialog, "episode-order-conflict-pending");
            wire.ConflictReadGate.SetResult();
            await Until(() => HasText(dialog, "It's now TVDB \u201cDVD Order\u201d"), "named conflict");
            await CaptureDialogAsync(dialog, "episode-order-conflict-current");
            Check(Primary(dialog).IsEnabled, "The stale validator did not leave an explicit retry.");
            wire.JobGate = Gate();
            var detailReads = wire.DetailReads;
            var seasonReads = wire.SeasonReads;
            var episodeReads = wire.EpisodeReads;
            Click(Primary(dialog));
            await Until(() => PopupDialog(root) == null && Toast(toasts, "Renumbering The Gate…") != null
                && HasText(Summary(page), "Renumbering…"), "accepted job and pending summary");
            var progress = Toast(toasts, "Renumbering The Gate…")!;
            Check(HasText(progress, "Watch history stays with each episode.") && wire.LastIfMatch == "\"rev-2\"", "Retry used a stale validator or progress lost its explanation.");
            await MediaParityNativeFixture.CaptureAsync(progress, "episode-order-renumbering.png");
            await CaptureSummaryAsync(page, "episode-order-pending-summary");
            wire.JobGate.SetResult();
            await Until(() => Toast(toasts, "Renumbered The Gate") != null && HasText(Summary(page), "one season") &&
                wire.DetailReads > detailReads && wire.SeasonReads > seasonReads && wire.EpisodeReads > episodeReads, "renumbered toast and reloaded series");
            Check(ReferenceEquals(progress, Toast(toasts, "Renumbered The Gate")), "Renumbering completion added a second toast.");
            await MediaParityNativeFixture.CaptureAsync(progress, "episode-order-renumbered.png");
            Program.Log("PASS: a conflict names the current order, retries with its validator and applies. The same toast changes to done and detail, seasons and episodes reload.");

            dialog = await OpenAsync(page);
            Select(Radio(dialog, "episode-order-layout-seasons"));
            foreach (var refusal in new[] { "refused409", "refused422", "required428", "failed500" })
            {
                wire.NextWrite = refusal;
                var attempts = wire.Writes;
                var previousToast = Toast(toasts, Refused);
                Click(Primary(dialog));
                await Until(() => wire.Writes == attempts + 1 && Primary(dialog).IsEnabled && Toast(toasts, Refused) is { } fresh
                    && !ReferenceEquals(fresh, previousToast), refusal);
            }
            await MediaParityNativeFixture.CaptureAsync(Toast(toasts, Refused)!, "episode-order-save-refused.png");
            wire.NextWrite = "stored";
            Click(Primary(dialog));
            await Until(() => VisibleText(dialog, Saved) && Find<Button>(dialog, "episode-order-refresh") is { ActualWidth: > 0 }, "saved without refresh");
            var refreshSeries = Find<Button>(dialog, "episode-order-refresh")!;
            Check(refreshSeries.Content is TextBlock { Text: "Refresh series" } refreshLabel &&
                refreshLabel.Foreground is SolidColorBrush foreground &&
                foreground.Color.Equals(((SolidColorBrush)Application.Current.Resources["AccentForegroundBrush"]).Color),
                "Refresh series does not have a readable label on the accent background.");
            await CaptureDialogAsync(dialog, "episode-order-saved-not-applied");
            Click(Find<Button>(dialog, "episode-order-refresh")!);
            await Until(() => wire.Refreshes == 1 && PopupDialog(root) == null, "quick series refresh");
            Program.Log("PASS: refused saves retain the draft and show the catalog error. A stored order without a job offers Refresh series.");

            wire.PreviewFails = true;
            wire.PreviewGate = Gate();
            dialog = await OpenAsync(page, waitForFit: false);
            await Until(() => HasText(dialog, "Loading the preview…"), "preview loading");
            await CaptureDialogAsync(dialog, "episode-order-preview-loading");
            wire.PreviewGate.SetResult();
            await Until(() => HasText(dialog, "Couldn't load the preview."), "preview failure");
            await CaptureDialogAsync(dialog, "episode-order-preview-failed");
            dialog.Hide();
            await Until(() => PopupDialog(root) == null, "preview error closed");
            wire.PreviewFails = false;
            wire.OrderLoadFails = true;
            dialog = await OpenAsync(page, waitForFit: false);
            await Until(() => HasText(dialog, "Couldn't load this provider's orders."), "order load failure");
            Check(!Primary(dialog).IsEnabled, "Load failure permits Apply.");
            await CaptureDialogAsync(dialog, "episode-order-load-failed");
            dialog.Hide();
            await Until(() => PopupDialog(root) == null, "load error closed");
            wire.OrderLoadFails = false;
            foreach (var provider in new[] { (Mode: "failed", Text: "Couldn't load this provider's orders."),
                         (Mode: "limited", Text: "This provider's plugin offers only its default order.") })
            {
                wire.ProviderMode = provider.Mode;
                dialog = await OpenAsync(page);
                popup = await OpenPickerAsync(dialog, "episode-order-picker", "episode-order-source-library");
                Check(HasText(popup, provider.Text), "The provider's status help did not match its response.");
                await MediaParityNativeFixture.CaptureAsync(popup, "episode-order-provider-" + provider.Mode + ".png");
                ((Flyout)Find<Button>(dialog, "episode-order-picker")!.Flyout).Hide();
                dialog.Hide();
                await Until(() => PopupDialog(root) == null, "provider help closed");
            }
            wire.ProviderMode = "";
            wire.JobFails = true;
            dialog = await OpenAsync(page);
            Select(Radio(dialog, "episode-order-layout-absolute"));
            Click(Primary(dialog));
            await Until(() => Toast(toasts, Failed) != null, "failed renumbering toast");
            await MediaParityNativeFixture.CaptureAsync(Toast(toasts, Failed)!, "episode-order-renumber-failed.png");
            Program.Log("PASS: order and fit read errors, refresh refusal and accepted job failure show their catalog messages.");

            var earlierCompletion = Toast(toasts, "Renumbered The Gate");
            wire.JobFails = false;
            wire.JobGate = Gate();
            dialog = await OpenAsync(page);
            Select(Radio(dialog, "episode-order-layout-seasons"));
            Click(Primary(dialog));
            await Until(() => Toast(toasts, "Renumbering The Gate…") != null, "progress before profile change");
            auth.SelectProfile("other", profile: new() { Id = "other", IsPrimary = true });
            await Until(() => Toast(toasts, "Renumbering The Gate…") == null, "retired toast cleared");
            wire.JobGate.SetResult();
            Check(Toast(toasts, "Renumbered The Gate") is not { } completion || ReferenceEquals(earlierCompletion, completion),
                "A later profile saw the prior renumbering result.");
            Program.Log("PASS: a profile switch dismisses the old progress toast without reporting completion.");
        }
        finally
        {
            wire.JobGate?.TrySetResult();
            wire.ConflictReadGate?.TrySetResult();
            wire.PreviewGate?.TrySetResult();
            wire.StoredGate?.TrySetResult();
            wire.FreshGate?.TrySetResult();
            frame.Navigate(typeof(Page));
            frame.BackStack.Clear();
            toast.Unregister();
            window.Close();
            await Task.Delay(120);
            slot.SetValue(null, original);
        }

        async Task<ItemDetailPage> Navigate(string id)
        {
            frame.Navigate(typeof(ItemDetailPage), id, PageTransitionHelper.ForPageChange());
            var page = (ItemDetailPage)frame.Content;
            await Until(() => page.IsLoaded && page.ViewModel.Item?.ContentId == id && page.ViewModel.Seasons.Count > 0, "detail " + id);
            return page;
        }

        async Task<ContentDialog> OpenAsync(ItemDetailPage page, bool fromMenu = false, bool waitForFit = true)
        {
            if (fromMenu)
            {
                var entry = Entry(page)!;
                var peer = new MenuFlyoutItemAutomationPeer(entry);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            }
            else
            {
                await Until(() => Desc<HyperlinkButton>(Summary(page)).Any(), "Change link");
                var link = Desc<HyperlinkButton>(Summary(page)).Single();
                ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(link).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            await Until(() => PopupDialog(root) is { } opened && (!waitForFit ||
                HasText(opened, "file titles match") && Find<Button>(opened, "episode-order-picker") is { ActualWidth: > 0 }), "episode order opening");
            return PopupDialog(root)!;
        }
    }

    private static async Task<FrameworkElement> OpenPickerAsync(ContentDialog dialog, string id, string radio)
    {
        var button = Find<Button>(dialog, id)!;
        var flyout = (Flyout)button.Flyout;
        flyout.ShowAt(button);
        var scroll = (ScrollViewer)flyout.Content;
        await Until(() => scroll.IsLoaded && Find<RadioButton>(scroll, radio) is { ActualWidth: > 0 }, id);
        Check(scroll.ActualWidth < dialog.XamlRoot.Size.Width && scroll.ScrollableWidth < 1, "Picker clips at the viewport edge.");
        return scroll;
    }

    private static async Task CaptureDialogAsync(ContentDialog dialog, string name)
    {
        var surface = Desc<Border>(dialog).Single(border => border.Name == "BackgroundElement");
        dialog.UpdateLayout();
        if (name.StartsWith("arranger-", StringComparison.Ordinal))
        {
            await Until(() =>
            {
                dialog.UpdateLayout();
                return surface is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 }
                    && Desc<Button>(surface).Any(button => button is { Name: "PrimaryButton", IsLoaded: true, ActualWidth: > 0 })
                    && Desc<Button>(surface).Any(button => button is { Name: "CloseButton", IsLoaded: true, ActualWidth: > 0 });
            }, name + " has laid-out dialog and footer", () => $"surface={surface.ActualWidth}×{surface.ActualHeight}");
        }
        else await Task.Delay(70);
        await MediaParityNativeFixture.CaptureAsync(surface, name + ".png");
        if (dialog.XamlRoot.Size.Width >= 680 &&
            (name.StartsWith("arranger-", StringComparison.Ordinal) || name.StartsWith("preview-", StringComparison.Ordinal)))
        {
            if (VisiblePart<FrameworkElement>(dialog, "episode-order-confirmation") is { } confirmation)
                CheckConfirmationBounds(dialog, confirmation, surface, name);
            else
                CheckWideChrome(dialog, name);
        }
        var primary = Primary(dialog);
        var cancel = Command(dialog, "CloseButton");
        foreach (var button in new[] { primary, cancel })
            Inside(button, surface);
        var origin = new Windows.Foundation.Point();
        var primaryPoint = primary.TransformToVisual(surface).TransformPoint(origin);
        var cancelPoint = cancel.TransformToVisual(surface).TransformPoint(origin);
        Check(cancelPoint.X < primaryPoint.X && cancelPoint.X >= 12
            && primaryPoint.X + primary.ActualWidth <= surface.ActualWidth - 12
            && primaryPoint.Y + primary.ActualHeight <= surface.ActualHeight - 8,
            "Native command layout replaced the editor's order or padding.");
        Check(Desc<Button>(surface).Any(button => AutomationProperties.GetName(button) == "Close"
            && button.ActualWidth > 0 && VisibleIn(button, surface)),
            "The corner close button is missing from the realized dialog.");
        var checkAllText = name is "episode-order-large" or "episode-order-extra-large" ||
            name.StartsWith("preview-", StringComparison.Ordinal) || name.StartsWith("arranger-", StringComparison.Ordinal);
        foreach (var text in Desc<TextBlock>(surface).Where(t => t.ActualWidth > 0 && t.ActualHeight > 0 && VisibleIn(t, surface) &&
            (checkAllText && InScrollViewport(t, surface) || !checkAllText && (t.Text.Contains("Watch history, progress") ||
                t.Text.Contains("Discard your changes")
                || t.Text.Contains("The series keeps its current episode order.")))))
            Inside(text, surface);
        var body = Desc<ScrollViewer>(surface).FirstOrDefault(view => view.ActualHeight > 0 && VisibleIn(view, surface));
        if (body != null)
        {
            var bottom = body.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point()).Y + body.ActualHeight;
            Check(bottom <= Primary(dialog).TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point()).Y + 1,
                "Apply is inside the scroll area.");
            Check(body.ScrollableWidth < 1, "Dialog scrolls horizontally.");
        }
    }

    private static T? VisiblePart<T>(ContentDialog dialog, string id) where T : FrameworkElement =>
        Desc<T>(dialog).FirstOrDefault(part => AutomationProperties.GetAutomationId(part) == id
            && part is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } && VisibleIn(part, dialog));

    private static Windows.Foundation.Rect Bounds(FrameworkElement item, FrameworkElement ancestor)
    {
        var origin = item.TransformToVisual(ancestor).TransformPoint(default);
        return new(origin.X, origin.Y, item.ActualWidth, item.ActualHeight);
    }

    private static void CheckConfirmationBounds(ContentDialog dialog, FrameworkElement confirmation, Border surface, string phase)
    {
        var body = Bounds(confirmation, surface);
        var header = Bounds(VisiblePart<FrameworkElement>(dialog, "episode-order-header")!, surface);
        var commands = Bounds(Primary(dialog), surface);
        Check(body.Top >= header.Bottom - 1 && body.Bottom <= commands.Top + 1,
            $"{phase}: confirmation {body} intersects header {header} or commands {commands}.");
        foreach (var text in Desc<TextBlock>(confirmation)) Inside(text, confirmation);
    }

    private static Dictionary<string, Windows.Foundation.Rect> CheckWideChrome(ContentDialog dialog, string phase,
        bool expectArrangement = false, bool expectSeasons = false)
    {
        dialog.UpdateLayout();
        var surface = Desc<Border>(dialog).Single(border => border.Name == "BackgroundElement");
        var body = VisiblePart<FrameworkElement>(dialog, "episode-order-body")!;
        var header = Bounds(VisiblePart<FrameworkElement>(dialog, "episode-order-header")!, surface);
        var viewport = Bounds(body, surface);
        var commands = Bounds(Primary(dialog), surface);
        var parts = new Dictionary<string, Windows.Foundation.Rect>();
        var file = VisiblePart<Button>(dialog, "episode-order-files") ?? VisiblePart<Button>(dialog, "episode-order-files-compact");
        Add("episode order", VisiblePart<Button>(dialog, "episode-order-picker"));
        Add("file naming", file);
        foreach (var layout in new[] { "seasons", "absolute", "custom" })
            Add(layout, VisiblePart<RadioButton>(dialog, "episode-order-layout-" + layout));
        if (VisiblePart<FrameworkElement>(dialog, "episode-order-notice") is { } notice) Add("notice", notice);
        var summary = VisiblePart<FrameworkElement>(dialog, "arranger-summary");
        if (summary != null || expectArrangement)
        {
            Add("summary and Start over", summary);
            Inside(VisiblePart<Button>(dialog, "arranger-start-over")!, summary!);
        }
        var seasons = VisiblePart<TextBlock>(dialog, "episode-order-seasons-heading");
        if (seasons != null || expectArrangement || expectSeasons) Add("Seasons heading", seasons);
        return parts;

        void Add(string name, FrameworkElement? item)
        {
            Check(item != null, $"{phase}: fixed {name} was missing.");
            var bounds = Bounds(item!, surface);
            Check(bounds.Left >= viewport.Left - 1 && bounds.Right <= viewport.Right + 1
                && bounds.Top >= Math.Max(viewport.Top, header.Bottom) - 1
                && bounds.Bottom <= Math.Min(viewport.Bottom, commands.Top) + 1,
                $"{phase}: {name} {bounds} clips against body {viewport}, header {header} or commands {commands}.");
            foreach (var previous in parts)
                Check(bounds.Left + 1 >= previous.Value.Right || bounds.Right - 1 <= previous.Value.Left
                    || bounds.Top + 1 >= previous.Value.Bottom || bounds.Bottom - 1 <= previous.Value.Top,
                    $"{phase}: {name} {bounds} overlaps {previous.Key} {previous.Value}.");
            for (var parent = VisualTreeHelper.GetParent(item!); parent != surface && parent != null; parent = VisualTreeHelper.GetParent(parent))
                Check(parent is not ScrollViewer { ScrollableHeight: > 1 },
                    $"{phase}: fixed {name} is inside a scrolling viewport.");
            parts.Add(name, bounds);
        }
    }

    private static void CheckUnmoved(IReadOnlyDictionary<string, Windows.Foundation.Rect> before,
        IReadOnlyDictionary<string, Windows.Foundation.Rect> after, string phase)
    {
        foreach (var (name, old) in before)
        {
            Check(after.TryGetValue(name, out var current), $"{phase}: {name} disappeared.");
            Check(Math.Abs(old.X - current.X) <= 1 && Math.Abs(old.Y - current.Y) <= 1
                && Math.Abs(old.Width - current.Width) <= 1 && Math.Abs(old.Height - current.Height) <= 1,
                $"{phase}: {name} moved or resized from {old} to {current}.");
        }
    }

    private static bool InScrollViewport(FrameworkElement item, FrameworkElement surface)
    {
        for (var parent = VisualTreeHelper.GetParent(item); parent != null && parent != surface; parent = VisualTreeHelper.GetParent(parent))
        {
            // The ScrollBar's arrow glyphs are native chrome inside the gutter.
            if (parent is Microsoft.UI.Xaml.Controls.Primitives.ScrollBar) return false;
            if (parent is not ScrollViewer scroll) continue;
            var at = item.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point());
            if (at.Y < 0 || at.Y + item.ActualHeight > scroll.ActualHeight) return false;
            Check(at.X >= -1 && at.X + item.ActualWidth <= scroll.ActualWidth - scroll.Padding.Right + 1,
                $"Dialog text '{(item as TextBlock)?.Text}' overlaps the scrollbar gutter in " +
                $"{AutomationProperties.GetAutomationId(scroll)}: x={at.X:0.##}, width={item.ActualWidth:0.##}, " +
                $"scroll width={scroll.ActualWidth:0.##}, gutter={scroll.Padding.Right:0.##}.");
        }
        return true;
    }

    private static async Task CaptureSummaryAsync(ItemDetailPage page, string name)
    {
        var summary = Summary(page);
        var scroll = (ScrollViewer)page.FindName("ContentScroll");
        await Until(() => SeriesSection(page) is { Visibility: Visibility.Visible } && summary.ActualHeight > 0 && scroll.ViewportHeight > 0,
            "summary layout");
        var section = SeriesSection(page)!;
        Check(section.Children.Contains(summary), "The episode order summary is outside the active series episode navigation.");
        double Top() => summary.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
        var offset = Math.Clamp(scroll.VerticalOffset + Top() - scroll.ViewportHeight * .70, 0, scroll.ScrollableHeight);
        scroll.ChangeView(null, offset, null, disableAnimation: true);
        await Until(() => Top() >= 0 && Top() + summary.ActualHeight <= Math.Min(scroll.ActualHeight, scroll.ViewportHeight) + 1, "summary in view");
        await MediaParityNativeFixture.CaptureAsync(section, name + ".png");
    }

    private static async Task CaptureHiddenSummaryAsync(ItemDetailPage page, string name)
    {
        await Until(() => SeriesSection(page) is { Visibility: Visibility.Visible } section && Desc<EpisodeCardCaption>(section).Any(),
            "visible episodes on a series without the summary");
        Check(!SummaryVisible(page) && Entry(page) == null, "Episode order appeared after the episode cards loaded.");
        await MediaParityNativeFixture.CaptureAsync(SeriesSection(page)!, name + ".png");
    }

    private static StackPanel? SeriesSection(ItemDetailPage page)
        => ((StackPanel)page.FindName("DetailContentPanel")).Children.OfType<StackPanel>()
            .SingleOrDefault(panel => panel.Name == "SeriesEpisodeNavigation");

    private static bool VisibleText(ContentDialog dialog, string value) =>
        Desc<TextBlock>(dialog).Any(text => text.Text == value && text.ActualHeight > 0 && VisibleIn(text, dialog));

    private static void CheckTextScale(ContentDialog dialog, double factor)
    {
        var heading = Desc<TextBlock>(dialog).First(text => text.Text == "Episode order");
        var layoutText = Desc<TextBlock>(Radio(dialog, "episode-order-layout-seasons")).First(text => text.Text == "Provider seasons");
        Check(Math.Abs(heading.FontSize - 15 * factor) < .1 && Math.Abs(layoutText.FontSize - 14 * factor) < .1
            && Math.Abs(Primary(dialog).FontSize - 14) < .1 && Math.Abs(Command(dialog, "CloseButton").FontSize - 14) < .1,
            "Text scaling changed a template-owned command or reapplied the scale.");
    }

    private static void CheckPlainChoice(RadioButton choice)
    {
        Check(choice != null && Desc<ContentPresenter>(choice).Any(presenter => presenter.Name == "ChoiceContent") &&
            !Desc<Microsoft.UI.Xaml.Shapes.Ellipse>(choice).Any(), "Choice displays a native radio glyph.");
    }

    private static void CheckLayoutSwitch(ContentDialog dialog, bool wide)
    {
        var cards = new[] { "seasons", "absolute", "custom" }.Select(key => Radio(dialog, "episode-order-layout-" + key)).ToArray();
        if (!wide)
        {
            Check(Find<Border>(dialog, "episode-order-layout-pill") == null && cards.All(card =>
                Desc<Microsoft.UI.Xaml.Shapes.Ellipse>(card).Any()), "Phone layout must show radio dots on its cards.");
            return;
        }
        var pill = Find<Border>(dialog, "episode-order-layout-pill");
        Check(pill != null && cards.All(card => Math.Abs(card.ActualWidth - cards[0].ActualWidth) <= 1 &&
            ArrangerChoiceInside(card, pill)), "Wide layout does not use three equal pill segments. " +
            $"Pill={pill?.ActualWidth}; widths={string.Join(", ", cards.Select(card => card.ActualWidth))}.");
        foreach (var card in cards) CheckPlainChoice(card);

        static bool ArrangerChoiceInside(FrameworkElement choice, FrameworkElement pill)
        {
            var point = choice.TransformToVisual(pill).TransformPoint(new Windows.Foundation.Point());
            return point.X >= 0 && point.X + choice.ActualWidth <= pill.ActualWidth + 1;
        }
    }

    private static bool VisibleIn(FrameworkElement item, FrameworkElement surface)
    {
        for (DependencyObject? current = item; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
            if (ReferenceEquals(current, surface)) return true;
        }
        return false;
    }

    private static void Inside(FrameworkElement item, FrameworkElement ancestor)
    {
        var at = item.TransformToVisual(ancestor).TransformPoint(new Windows.Foundation.Point());
        Check(at.X >= -1 && at.Y >= -1 && at.X + item.ActualWidth <= ancestor.ActualWidth + 1
            && at.Y + item.ActualHeight <= ancestor.ActualHeight + 1,
            $"Dialog content clips at the surface edge. Item {item.Name} {item.GetType().Name} at {at.X:0},{at.Y:0} " +
            $"size {item.ActualWidth:0}x{item.ActualHeight:0} within {ancestor.ActualWidth:0}x{ancestor.ActualHeight:0}.");
    }

    private static ContentDialog? PopupDialog(FrameworkElement root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
        .SelectMany(popup => Desc<ContentDialog>(popup.Child)).FirstOrDefault(dialog => dialog.GetType().Name == "EpisodeOrderDialog");
    private static ContentControl Summary(ItemDetailPage page)
        => SeriesSection(page)?.Children.OfType<ContentControl>().SingleOrDefault(control => control.Name == "SeriesEpisodeOrderSummary")
            ?? (ContentControl)page.FindName("EpisodeOrderSummaryHost");
    private static bool SummaryVisible(ItemDetailPage page) => Summary(page).Visibility == Visibility.Visible;
    private static MenuFlyout More(ItemDetailPage page) => (MenuFlyout)page.FindName("MoreFlyout");
    private static MenuFlyoutSubItem Manage(ItemDetailPage page) => More(page).Items.OfType<MenuFlyoutSubItem>().Single(item => item.Text == "Manage");
    private static MenuFlyoutItem? Entry(ItemDetailPage page) => More(page).Items.OfType<MenuFlyoutSubItem>()
        .SelectMany(item => item.Items).OfType<MenuFlyoutItem>().FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "episode-order");
    private static Border? Toast(ToastContainer host, string text) => ((Panel)host.FindName("ToastStack")).Children
        .OfType<Border>().FirstOrDefault(border => HasText(border, text));
    private static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement
        => Desc<T>(root).FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == id);
    private static Button Command(ContentDialog dialog, string name) => Desc<Button>(dialog).First(button => button.Name == name);
    private static Button Primary(ContentDialog dialog) => Command(dialog, "PrimaryButton");
    private static RadioButton Radio(DependencyObject root, string id) => Find<RadioButton>(root, id)!;
    private static bool HasText(DependencyObject root, string part) => Desc<TextBlock>(root).Any(text => text.Text.Contains(part, StringComparison.Ordinal));
    private static void Select(RadioButton button) => ((ISelectionItemProvider)new RadioButtonAutomationPeer(button).GetPattern(PatternInterface.SelectionItem)).Select();
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> ready, string phase, Func<string>? observed = null)
    {
        for (var i = 0; i < 250; i++) { if (ready()) return; await Task.Delay(20); }
        throw new TimeoutException("Episode Order did not settle: " + phase
            + (observed == null ? "" : Environment.NewLine + "Observed: " + observed()));
    }
    private static IEnumerable<T> Desc<T>(DependencyObject? node) where T : DependencyObject
    {
        if (node == null) yield break;
        if (node is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in Desc<T>(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Services(IServiceProvider local, IServiceProvider original) : IServiceProvider
    {
        public object? GetService(Type type) => local.GetService(type) ?? original.GetService(type);
    }

    private sealed partial class Wire : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        private EpisodeOrderChoice _choice = new();
        private int _revision = 1;
        internal int CapabilityReads, OrderReads, MissingRouteReads, DetailReads, SeasonReads, EpisodeReads, Refreshes, Writes;
        internal string? LastOrderItem;
        internal bool CapabilitySupported, Curator, OrderLoadFails, PreviewFails, JobFails;
        internal string NextWrite = "", LastIfMatch = "", ProviderMode = "";
        internal TaskCompletionSource? JobGate, ConflictReadGate, PreviewGate;
        internal System.Collections.Concurrent.ConcurrentQueue<string> FitQueries = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/libraries/capabilities")
            {
                CapabilityReads++;
                if (Curator) return Problem(403);
                return CapabilitySupported ? Json(new { episode_ordering = true }) : Json(new { });
            }
            if (path.StartsWith("/api/v2/admin/items/", StringComparison.Ordinal)
                && path.EndsWith("/episode-order", StringComparison.Ordinal))
            {
                LastOrderItem = path.Split('/')[^2];
                OrderReads++;
                if (path.Contains("series-no-route")) { MissingRouteReads++; return Problem(404); }
                if (request.Method == HttpMethod.Put)
                    return await WriteAsync(request, ct);
                var withOrders = request.RequestUri.Query.Contains("orders=true");
                if (withOrders && OrderLoadFails) return Problem(500);
                if (withOrders && _revision == 2 && ConflictReadGate != null) await ConflictReadGate.Task.WaitAsync(ct);
                var choice = path.Contains(Series + "/") ? _choice : new EpisodeOrderChoice();
                EpisodeOrderOption[] orders =
                [
                    new("aired", "Aired", "aired", null, 2, 10, true),
                    new("dvd", "DVD Order", "dvd", null, 2, 10, false),
                ];
                var providers = withOrders ? new[] { new EpisodeOrderProvider("tvdb", ProviderMode != "limited", ProviderMode == "failed",
                    ProviderMode switch { "failed" => [], "limited" => orders[..1], _ => orders }) } : [];
                return Tagged(Json(new AdminEpisodeOrder(choice, choice.Provider == "" && choice.Layout == "seasons", "tvdb",
                    choice.OrderId == "dvd" ? "DVD Order" : "", providers)));
            }
            if (ArrangerFixture && path.EndsWith("/custom-seasons/posters"))
                return await SeasonPosterRouteAsync(request, ct);
            if (path.EndsWith("/custom-seasons"))
            {
                FitQueries.Enqueue(request.RequestUri.Query);
                if (ArrangerFixture) return await ArrangerRouteAsync(request, ct);
                if (PreviewGate != null) await PreviewGate.Task.WaitAsync(ct);
                if (PreviewFails) return Problem(500);
                if (PreviewFixture) return Tagged(Json(PreviewResponse(request.RequestUri.Query)));
                var named = request.RequestUri.Query.Contains("order_id=dvd");
                var tmdb = request.RequestUri.Query.Contains("file_order=tmdb");
                var fits = new List<EpisodeOrderFileFit> { new("", 5, 5, 5), new("tmdb", 6, 6, 6) };
                if (named) fits.Add(new("order", 6, 6, 4));
                return Tagged(Json(new AdminCustomSeasons(false, _choice, "tvdb", [], 6, tmdb || named ? 6 : 5,
                    tmdb || named ? [] : ["No match.mkv"], fits)));
            }
            if (path.StartsWith("/preview-art/", StringComparison.Ordinal))
                return PreviewArtwork(path);
            if (path == "/api/v2/admin/jobs/renumber")
            {
                if (JobGate != null) await JobGate.Task.WaitAsync(ct);
                return Json(new { id = "renumber", kind = "item_refresh", state = JobFails ? "failed" : "succeeded", terminal = true });
            }
            if (path == "/api/v2/admin/jobs/quick")
                return Json(new { id = "quick", kind = "item_refresh", state = "succeeded", terminal = true });
            if (path.EndsWith("/refresh-metadata"))
            {
                Refreshes++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Check(body.RootElement.GetProperty("mode").GetString() == "quick", "Refresh series sent the wrong mode.");
                return Json(new { id = "quick", state = "succeeded" }, 202);
            }
            if (path.EndsWith("/seasons"))
            {
                SeasonReads++;
                var count = path.Contains("/series-many/") ? 2 : 1;
                return Json(new { items = Enumerable.Range(1, count).Select(n => new
                    { content_id = n == 1 ? "season-order" : "season-order-2", title = "Season " + n, season_number = n, episode_count = 1 }) });
            }
            if (path.EndsWith("/episodes"))
            {
                EpisodeReads++;
                return Json(new { items = new[] { new { content_id = "episode-order", title = "First episode", season_number = 1, episode_number = 1 } } });
            }
            if (path == "/api/v2/catalog/items/episode-order")
                return Json(new MediaItemDetail { ContentId = "episode-order", Type = "episode", Title = "First episode",
                    SeasonNumber = 1, EpisodeNumber = 1 });
            if (path.StartsWith("/api/v2/catalog/items/") && path.Count(c => c == '/') == 5)
            {
                DetailReads++;
                var count = path.EndsWith("/series-many") ? 2 : 1;
                return Json(new MediaItemDetail { ContentId = path.Split('/').Last(), Type = "series", Title = Title,
                    Overview = "The series follows its library's provider order.", SeasonCount = count, EpisodeCount = count, UserRating = 3,
                    UserState = new(), PlayContentId = "episode-order" });
            }
            if (path.Contains("/settings/")) return Json(new { settings = Array.Empty<object>() });
            return Json(new { items = Array.Empty<object>() });
        }

        private async Task<HttpResponseMessage> WriteAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Writes++;
            LastIfMatch = request.Headers.IfMatch.Single().ToString();
            var choice = JsonSerializer.Deserialize<EpisodeOrderChoice>(await request.Content!.ReadAsStringAsync(ct), JsonOptions)!;
            var next = NextWrite;
            NextWrite = "";
            if (next == "conflict")
            {
                _choice = new("tvdb", "dvd");
                _revision++;
                return Tagged(Problem(412));
            }
            if (next is "refused409" or "refused422" or "required428" or "failed500") return Problem(int.Parse(next[^3..]));
            _choice = choice;
            _revision++;
            if (next == "stored") return Problem(409);
            var reply = Json(new { id = "renumber", kind = "item_refresh", state = "queued", terminal = false }, 202);
            reply.Headers.Location = new Uri("/api/v2/admin/jobs/renumber", UriKind.Relative);
            reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return reply;
        }

        private HttpResponseMessage Tagged(HttpResponseMessage response)
        {
            response.Headers.ETag = new EntityTagHeaderValue($"\"rev-{_revision}\"");
            return response;
        }
        private static HttpResponseMessage Json(object value, int status = 200)
            => new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Problem(int status)
            => new((HttpStatusCode)status) { Content = new StringContent("""{"detail":"Synthetic refusal"}""", Encoding.UTF8, "application/problem+json") };
    }
}
