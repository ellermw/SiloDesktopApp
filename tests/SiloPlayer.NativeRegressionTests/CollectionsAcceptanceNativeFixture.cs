using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;
using Windows.Graphics.Imaging;
using Windows.Storage;

// Finite original E05/E06 acceptance. Uses only a fake API and its own Window.
internal static class CollectionsAcceptanceNativeFixture
{
    private static readonly List<string> Failures = [];
    internal static async Task RunAsync(StackPanel unused)
    {
        Failures.Clear();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        await using var artwork = new ArtworkAsset(); Wire.PosterUrl = artwork.Url;
        using var artworkHttp = new HttpClient(new ArtworkOnlyHandler(artwork.Url));
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "collection-image-cache"));
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://collections-acceptance.invalid");
        Check(client.ResolveServerUrl("/artwork/template.png") == "https://collections-acceptance.invalid/artwork/template.png", "relative server artwork URI resolution changed");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("fixture", "fixture", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" }); auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Primary", IsPrimary = true });
        var catalog = new CatalogApi(client); var collections = new CollectionsApi(client); var settings = new SettingsApi(client);
        var navigation = new NavigationService(); var frame = new Frame { Width = 1280, Height = 900 }; var watchProviders = new WatchProvidersApi(client);
        var window = new Window { Content = frame }; navigation.Frame = frame;
        field.SetValue(null, new Services(previous, new()
        {
            [typeof(SiloApiClient)] = () => client, [typeof(AuthService)] = () => auth,
            [typeof(CatalogApi)] = () => catalog, [typeof(CollectionsApi)] = () => collections, [typeof(SettingsApi)] = () => settings,
            [typeof(NavigationService)] = () => navigation, [typeof(ToastService)] = () => new ToastService(), [typeof(WatchProvidersApi)] = () => watchProviders,
            [typeof(HttpClient)] = () => artworkHttp, [typeof(ImageService)] = () => images,
            [typeof(CollectionsViewModel)] = () => new CollectionsViewModel(collections, catalog),
            [typeof(CollectionEditorViewModel)] = () => new CollectionEditorViewModel(collections, catalog, settings, auth),
        }));
        try
        {
            window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.ResizeClient(new(1280, 900)); window.AppWindow.Show(false);
            await Task.Delay(160);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "library-selection")
            {
                frame.RequestedTheme = ElementTheme.Dark;
                foreach (var width in new[] { 1440, 460 }) await LibrarySelectionAsync(frame, window, wire, width);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collections-title-search")
            {
                await Case("manual title search keyboard/recovery and item-kind labels", () => ManualSearchAsync(frame, window, wire));
                await Case("collection editor title results keep clear of their scrollbar", () => GutterAsync(frame, window, wire));
                if (Failures.Count != 0) throw new InvalidOperationException(string.Join("; ", Failures));
                Program.Log("PASS: collection title search rows, keyboard, recovery and item-kind labels.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collections-mdblist-own")
            {
                foreach (var width in new[] { 1440, 560 }) await Case($"MDBList Your lists at {width}px", () => OwnListsAsync(frame, window, wire, watchProviders, width));
                if (Failures.Count != 0) throw new InvalidOperationException(string.Join("; ", Failures));
                Program.Log("PASS: MDBList Your lists, private rows, filter, failure, connect note and browse view.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "collections-mdblist-order")
            {
                foreach (var width in new[] { 1440, 560 }) await Case($"MDBList order (new & saved) at {width}px", () => MdbListOrderAsync(frame, window, wire, width));
                if (Failures.Count != 0) throw new InvalidOperationException(string.Join("; ", Failures));
                Program.Log("PASS: MDBList order segmented control, link rules and saved requests for new and saved lists.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "synced-sort-direction")
            {
                await SyncedSortDirectionAsync(frame, window);
                await SyncedSortCapabilitiesAsync(frame, window, wire);
                Program.Log("PASS: synced collection field/direction controls, capabilities and responsive layout.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_RETIREMENT") == "1")
            {
                await LockedSourcesAsync(frame, window);
                await ConvertedManualAsync(frame, window, wire);
                await RetiredHomeRecipeAsync(frame, window);
                Program.Log("PASS: Trakt retirement native manual/editor/recipe checks.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_QUEUED_ARTWORK") == "1")
            {
                var queued = new TaskCompletionSource<ImageSource>(TaskCreationOptions.RunContinuationsAsynchronously);
                frame.DispatcherQueue.TryEnqueue(() =>
                {
                    var context = SynchronizationContext.Current;
                    Program.Log("TRACE dispatcher artwork context=" + (context?.GetType().Name ?? "none"));
                    SynchronizationContext.SetSynchronizationContext(null);
                    try { queued.SetResult((ImageSource)new SiloPlayer.Converters.UrlToImageSourceConverter().Convert(artwork.Url, typeof(ImageSource), null!, "")); }
                    catch (Exception error) { queued.SetException(error); }
                    finally { SynchronizationContext.SetSynchronizationContext(context); }
                });
                var source = await queued.Task;
                var outcome = SiloPlayer.Converters.UrlToImageSourceConverter.GetLoadOutcome(source);
                Check(outcome != null && await outcome.WaitAsync(TimeSpan.FromSeconds(10)),
                    "artwork created by a UI dispatcher callback without a synchronization context failed to decode");
                Check(source is BitmapImage { PixelWidth: > 0 }, "queued decoded artwork has no pixels");
                Program.Log("PASS: dispatched artwork decode retains its owner UI thread.");
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_DISCOVERY_ONLY") == "1")
            {
                await DiscoveryAsync(frame, window, wire);
                Check(Failures.Count == 0, string.Join("; ", Failures));
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_REORDER_DRAFT") == "1")
            {
                await Viewport(frame, window, 1280);
                var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
                await (Task)Call(page, "InitializeNewEditorAsync", "manual")!;
                var writes = Wire.MutationCalls;
                await page.ViewModel.AddManualItemCommand.ExecuteAsync(new() { ContentId = "one", Title = "First", Type = "movie" });
                await page.ViewModel.AddManualItemCommand.ExecuteAsync(new() { ContentId = "two", Title = "Second", Type = "series" });
                await Layout();
                var rows = (StackPanel)page.FindName("ManualItemsPanel");
                Check(All<Button>(rows).Count(b => AutomationProperties.GetName(b).StartsWith("Move ") && b.Visibility == Visibility.Visible) == 2,
                    "new manual draft does not expose both drag handles");
                Check(rows.Children.OfType<Border>().All(b => b.Background is SolidColorBrush),
                    "manual drop rows have no hit-testable background across their empty space");
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_PHYSICAL_ORDER") == "1")
                {
                    foreach (var handle in All<Button>(rows).Where(b => AutomationProperties.GetName(b).StartsWith("Move ")))
                    {
                        handle.GotFocus += (_, _) => Program.Log("PHYSICAL focus " + AutomationProperties.GetName(handle));
                        handle.DragStarting += (_, _) => Program.Log("PHYSICAL drag " + AutomationProperties.GetName(handle));
                        handle.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, args) => Program.Log("PHYSICAL key " + args.Key + " handled=" + args.Handled)), true);
                    }
                    window.Title = "Manual collection physical verification";
                    window.AppWindow.Move(new(400, 160)); window.Activate();
                    var deadline = DateTime.UtcNow.AddSeconds(110);
                    while (page.ViewModel.ManualItems[0].MediaItemId != "two" && DateTime.UtcNow < deadline) await Task.Delay(100);
                    Check(page.ViewModel.ManualItems[0].MediaItemId == "two", "physical keyboard did not reorder the second title");
                    await Layout();
                    foreach (var handle in All<Button>(rows).Where(b => AutomationProperties.GetName(b).StartsWith("Move ")))
                    {
                        handle.DragStarting += (_, args) => Program.Log("PHYSICAL drag-start " + AutomationProperties.GetName(handle) + " allowed=" + args.AllowedOperations);
                        handle.DropCompleted += (_, args) => Program.Log("PHYSICAL drag-result " + args.DropResult);
                        handle.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) => Program.Log("PHYSICAL pointer-down " + AutomationProperties.GetName(handle) + " left=" + args.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)), true);
                        var moves = 0;
                        handle.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) => { if (args.GetCurrentPoint(handle).Properties.IsLeftButtonPressed && moves++ < 4) Program.Log("PHYSICAL pointer-move " + AutomationProperties.GetName(handle)); }), true);
                    }
                    foreach (var drop in rows.Children.OfType<Border>().Where(b => b.AllowDrop))
                    { drop.DragOver += (_, _) => Program.Log("PHYSICAL drag-over"); drop.Drop += (_, _) => Program.Log("PHYSICAL drop"); }
                    Program.Log("PHYSICAL keyboard order accepted; drag Second below First.");
                    while (page.ViewModel.ManualItems[0].MediaItemId != "one" && DateTime.UtcNow < deadline) await Task.Delay(100);
                    Check(page.ViewModel.ManualItems[0].MediaItemId == "one" && Wire.MutationCalls == writes, "physical drag did not restore local order or wrote remotely");
                    Program.Log("PASS: physical keyboard and drag manual reorder with no remote mutation."); return;
                }
                await page.ViewModel.MoveManualItemAsync(1, 0); await Layout();
                Check(page.ViewModel.ManualItems[0].MediaItemId == "two" && Wire.MutationCalls == writes, "draft reorder wrote remotely or retained the old order");
                Check(All<TextBlock>(rows).Any(t => t.Text == "Drag, or focus a handle and press Space, then ↑ or ↓."), "manual reorder keyboard help is absent");
                await Capture(frame, "manual-reorder-draft.png");
                Program.Log("PASS: manual draft handles, local order and keyboard help."); return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_LOOK") == "1")
            {
                foreach (var width in new[] { 1280, 460 })
                {
                    var page = await Editor(frame, window, "imported"); await Viewport(frame, window, width); await Layout();
                    var look = (Border)Read(page, "_lookPanel")!; look.StartBringIntoView(); await Layout();
                    var toggle = (Button)Read(page, "_lookToggle")!;
                    Program.Log($"TRACE: Look/{width}: panel={look.ActualWidth}x{look.ActualHeight}, alignment={toggle.HorizontalContentAlignment}.");
                    Probe(Math.Abs(look.ActualHeight - 82) < 1.1 && toggle.HorizontalContentAlignment == HorizontalAlignment.Stretch,
                        $"Look/{width}: collapsed artwork row must retain its82px frame and right-aligned Change action");
                    var sort = (ComboBox)page.FindName("ImportedDefaultSortCombo");
                    Probe((sort.SelectedItem as ComboBoxItem)?.Content as string == "List order", "saved Synced sort label must survive the final option rebuild");
                    await Capture(frame, $"collection-look-{width}.png");
                    frame.Content = null;
                }
                if (Failures.Count != 0) throw new InvalidOperationException(string.Join("; ", Failures));
                Program.Log("PASS: COLLECTION_LOOK_COMPLETED collapsed artwork spacing and saved list order.");
                return;
            }
            await Case("current chooser rendered contract", () => TemplateAsync(frame, window));
            await Case("current chooser capability states", () => ChooserStatesAsync(frame, window, wire));
            await Case("MDBList actual debounce/clear supersession", () => DiscoveryAsync(frame, window, wire));
            await Case("manual draft visible responsive actions", () => ManualDraftAsync(frame, window));
            await Case("manual title search keyboard/recovery", () => ManualSearchAsync(frame, window, wire));
            await Case("smart current rules and live preview", () => SmartDraftAsync(frame, window, wire));
            await Case("saved smart discard restores controls and preview", () => SmartDiscardAsync(frame, window, wire));
            await Case("saved smart legacy sort orders", () => SmartSavedSortAsync(frame, window, wire));
            await Case("saved smart legacy group matches", () => SmartSavedMatchAsync(frame, window, wire));
            await Case("manual actual failed add/remove retention", () => ManualAsync(frame, window, wire));
            await Case("imported successful Save stays clean", () => ImportedSaveAsync(frame, window, wire, navigation));
            await Case("locked Discover presentation", () => LockedSourcesAsync(frame, window));
            await Case("converted manual collection retains title and items", () => ConvertedManualAsync(frame, window, wire));
            await Case("synced sort direction and discard", () => SyncedSortDirectionAsync(frame, window));
            await Case("synced default sort capability guards", () => SyncedSortCapabilitiesAsync(frame, window, wire));
            await Case("artwork draft preview and Delete Cancel", () => ArtworkAsync(frame, window, wire));
            await Case("synced creation survives reconnect during reload", () => SyncedReconnectAsync(frame, wire, client));
            if (Failures.Count != 0) throw new InvalidOperationException(string.Join("; ", Failures));
            Program.Log("PASS: finite collection template, discovery, mutation, imported Save and artwork acceptance.");
        }
        finally { wire.SearchGate?.TrySetResult(Reply(new { configured = true, items = Array.Empty<object>() })); wire.PosterGate?.TrySetResult(Reply(new { message = "Fixture teardown" }, HttpStatusCode.UnprocessableEntity)); if (frame.Content is CollectionEditorPage pending) for (var n = 0; n < 40 && pending.ViewModel.IsSaving; n++) await Task.Delay(25); frame.Content = null; navigation.Frame = null; window.Close(); field.SetValue(null, previous); }
    }
    private static async Task Case(string name, Func<Task> action)
    { var previousFailures = Failures.Count; try { await action(); Program.Log((Failures.Count == previousFailures ? "PASS case " : "FAIL checks ") + name); } catch (Exception ex) { Failures.Add(name + ": " + ex.Message); Program.Log("FAIL case " + name + ": " + ex); } }
    private static async Task TemplateAsync(Frame frame, Window window)
    {
        var navigation = SiloPlayer.App.Services.GetRequiredService<NavigationService>();
        Type? destination = null; object? route = null;
        navigation.NavigationRequestHandler = (type, parameter) => { destination = type; route = parameter; return true; };
        try
        {
            foreach (var width in new[] { 1280, 460 })
            foreach (var kind in new[] { "manual", "smart", "synced" })
            {
                await Viewport(frame, window, width); var page = new CollectionsPage(); frame.Content = page; await Layout();
                var pageTitle = (TextBlock)page.FindName("CollectionsTitle");
                var pageSubtitle = (TextBlock)page.FindName("CollectionsSubtitle");
                var titleOrigin = pageTitle.TransformToVisual(page).TransformPoint(new(0, 0));
                var subtitleOrigin = pageSubtitle.TransformToVisual(page).TransformPoint(new(0, 0));
                Program.Log($"TRACE collection header {width}: title={titleOrigin.X},{titleOrigin.Y}/{pageTitle.ActualHeight}, subtitle={subtitleOrigin.X},{subtitleOrigin.Y}/{pageSubtitle.ActualHeight}, header={((Grid)page.FindName("CollectionsHeaderGrid")).ActualHeight}.");
                Probe(Math.Abs(titleOrigin.Y - (width >= 1024 ? 56 : 32)) < 1 && Math.Abs(titleOrigin.X - subtitleOrigin.X) < 1,
                    "collection page title/subtitle must share the left edge and current outer top gutter");
                Probe(Math.Abs(((Grid)page.FindName("CollectionsHeaderGrid")).ActualHeight - (pageTitle.ActualHeight + 12 + pageSubtitle.ActualHeight)) < 1,
                    "collection header reserves space for an unused row");
                destination = null; route = null;
                var initialWrites = Wire.MutationCalls;
                Click(width < 1024 ? All<Button>((DependencyObject)page.FindName("CreateCollectionDock")).Single() : (Button)page.FindName("CreateButton"));
                await Until(() => Read(page, "_creationDialog") is ContentDialog dialog && All<Button>(dialog).Any(button => AutomationProperties.GetName(button) == "Synced list"));
                var dialog = (ContentDialog)Read(page, "_creationDialog")!;
                try
                {
                    await Layout();
                    var shell = All<Border>(dialog).Single(border => border.Name == "BackgroundElement");
                    var dialogTitle = (TextBlock)dialog.Title;
                    var titleInset = dialogTitle.TransformToVisual(shell).TransformPoint(new(0, 0));
                    Program.Log($"TRACE collection chooser {width}: titleInset={titleInset.X},{titleInset.Y}/{dialogTitle.ActualHeight}, shell={shell.ActualWidth}x{shell.ActualHeight}.");
                    Probe(Math.Abs(titleInset.Y - (width < 640 ? 21 : 25)) < 1 && Math.Abs(dialogTitle.ActualHeight - 28) < 1,
                        "collection chooser title must have the current20/24px top inset and28px line box");
                    Probe(Math.Abs(shell.ActualWidth - (width >= 1024 ? Math.Min(1000, width - 48) : width)) < 1 && shell.CornerRadius.TopLeft == 20, "current choice dialog width/corners differ from desktop1000px or narrow full-width source role");
                    var close = All<Button>(dialog).Single(button => AutomationProperties.GetName(button) == "Close");
                    Check(close.Width == (width >= 1024 ? 34 : 44), "current chooser corner close target does not follow its source breakpoint");
                    var buttons = All<Button>(dialog).Where(button => new[] { "Manual", "Smart", "Synced list" }.Contains(AutomationProperties.GetName(button))).ToArray();
                    Check(buttons.Length == 3 && buttons.All(button => button.IsEnabled), "current chooser did not expose all three capabilities-backed destinations");
                    Check(buttons.All(button => button.CornerRadius.TopLeft == 18), "current chooser card18px radius changed");
                    if (width >= 1024)
                        Probe(buttons.Max(button => button.ActualHeight) - buttons.Min(button => button.ActualHeight) < 1,
                            "desktop collection choices must fill one equally tall row");
                    foreach (var button in buttons)
                    {
                        Check(All<TextBlock>(button).Any(text => text.FontSize == 17 && text.FontWeight.Weight == 600), "current chooser title17px semibold missing");
                        Check(All<Border>(button).Any(border => border.Width == 32 && border.Height == 32 && border.CornerRadius.TopLeft == 9), "current chooser icon32px tile missing");
                        var stage = All<Border>(button).Single(border => border.Height == 168);
                        Check(stage.Visibility == (width >= 1024 ? Visibility.Visible : Visibility.Collapsed), "current chooser decorative stage does not follow desktop breakpoint");
                    }
                    if (kind == "manual") await Capture(dialog, $"collections-new-chooser-{width}.png");
                    var chosen = buttons.Single(button => AutomationProperties.GetName(button) == (kind == "manual" ? "Manual" : kind == "smart" ? "Smart" : "Synced list"));
                    Click(chosen); await Until(() => destination != null);
                    Check(Wire.MutationCalls == initialWrites && destination == typeof(CollectionEditorPage) && (kind == "manual" ? route == null : route is CollectionEditorNavigationArgs args && args.Kind == kind), "chooser did not navigate to the selected editor draft");
                }
                finally { dialog.Hide(); await Layout(); frame.Content = null; }
            }
        }
        finally { navigation.NavigationRequestHandler = null; }
    }
    private static async Task ChooserStatesAsync(Frame frame, Window window, Wire wire)
    {
        await Viewport(frame, window, 460); frame.Content = new Grid(); await Layout();
        async Task ShowState(bool reject, string[] sources, Func<ContentDialog, Task> inspect)
        {
            wire.RejectCapabilities = reject; wire.ImportSources = sources;
            var dialog = new SiloPlayer.Controls.NewCollectionDialog(SiloPlayer.App.Services.GetRequiredService<CollectionsApi>(), SiloPlayer.App.Services.GetRequiredService<SiloApiClient>()) { XamlRoot = frame.XamlRoot };
            var showing = dialog.ShowAsync().AsTask();
            try { await inspect(dialog); }
            finally { dialog.Hide(); await showing; }
        }
        try
        {
            await ShowState(false, [], async dialog =>
            {
                await Until(() => All<TextBlock>(dialog).Any(text => text.Text == "Synced lists are off on this server."));
                Check(!All<Button>(dialog).Any(button => AutomationProperties.GetName(button) == "Synced list"), "Synced off card remains an interactive destination");
                Check(All<Border>(dialog).Any(border => AutomationProperties.GetName(border) == "Synced list" && Math.Abs(border.Opacity - .6) < .000001 && border.CornerRadius.TopLeft == 18), "Synced off card does not use the current quiet disabled appearance");
            });
            await ShowState(true, ["mdblist"], async dialog =>
            {
                await Until(() => All<Button>(dialog).Any(button => Equals(button.Content, "Retry")));
                var retry = All<Button>(dialog).Single(button => Equals(button.Content, "Retry"));
                Check(retry.Height == 32 && retry.IsEnabled, "capability failure omitted the source retry action");
                wire.RejectCapabilities = false; Click(retry);
                await Until(() => All<Button>(dialog).Any(button => AutomationProperties.GetName(button) == "Synced list"));
            });
            await ShowState(false, ["future-source"], async dialog =>
            {
                await Until(() => All<Button>(dialog).Any(button => AutomationProperties.GetName(button) == "Synced list"));
                Check(All<Button>(dialog).Single(button => AutomationProperties.GetName(button) == "Synced list").IsEnabled, "chooser incorrectly treats an advertised import source as Synced off");
            });
        }
        finally { wire.RejectCapabilities = false; wire.ImportSources = ["tmdb", "mdblist", "tmdb_list"]; frame.Content = null; }
    }
    private static async Task DiscoveryAsync(Frame frame, Window window, Wire wire)
    {
        await Viewport(frame, window, 460); var page = new CollectionEditorPage(); frame.Content = page;
        Set(page, "_editorActive", true); await page.ViewModel.LoadReferenceDataCommand.ExecuteAsync(null);
        await (Task)Call(page, "ConfigureSyncedCreationAsync")!; await Layout();
        Probe(All<TextBlock>(page).Any(t => t.Text == "The list it follows") && All<TextBlock>(page).Any(t => t.Text == "Titles come from this list and update on its schedule."),
            "Synced editor uses the retired section heading and caption");
        Probe(All<ScrollViewer>(page).Any(s => s.MaxHeight == 420 && ReferenceEquals(s.Content, Read(page, "_syncedChoices"))),
            "Synced popular picks have no bounded420px scroll surface");
        Probe(All<TextBlock>(page).Any(t => t.Text == "Or paste any MDBList link") && All<TextBlock>(page).Any(t => t.Text.StartsWith("Blank takes the whole list: up to 10,000 titles")), // shared catalog wording (web.collections.copy.syncedOrderHelp)
            "Synced link and Order omit current visible labels/help");
        var pristine = (Dictionary<string, string>)Call(page, "CaptureDraft")!;
        All<RadioButton>(page).Single(button => Equals(button.Content, "TMDB chart")).IsChecked = true;
        await Layout();
        Probe(All<RadioButton>(page).Single(button => Equals(button.Content, "TMDB chart")).ActualHeight == 29,
            "source tab does not use the current29px selected-tab rhythm");
        var chartPreset = (ComboBox)Read(page, "_chartPreset")!;
        var chartCards = (Grid)Read(page, "_syncedChartCards")!;
        Check(chartCards.Children.OfType<RadioButton>().Count() == 7 && chartCards.ColumnDefinitions.Count == 2,
            "narrow chart selection does not show all seven choices in two columns");
        chartPreset.SelectedIndex = 0;
        Check(Equals(((ComboBox)Read(page, "_chartMedia")!).SelectedItem is ComboBoxItem mediaChoice ? mediaChoice.Tag : null, "all"), "fresh Trending does not default to Both");
        chartPreset.SelectedIndex = 3; await Layout();
        Check(((ComboBoxItem)((ComboBox)Read(page, "_chartMedia")!).SelectedItem).Tag?.ToString() == "movie" &&
            All<RadioButton>((DependencyObject)Read(page, "_syncedChartUi")!).Any(b => AutomationProperties.GetName(b) == "TV shows" && !b.IsEnabled),
            "Now playing retains an invalid Both scope or permits TV");
        chartPreset.SelectedIndex = 0; await Layout();
        Check(((ComboBoxItem)((ComboBox)Read(page, "_chartMedia")!).SelectedItem).Tag?.ToString() == "movie", "chart change discarded the previous valid media selection");
        await Viewport(frame, window, 1280); await Layout();
        Check(chartCards.ColumnDefinitions.Count == 4, "wide chart cards did not adapt to four columns");
        await Viewport(frame, window, 460); await Layout();
        page.ViewModel.SyncSchedule = null;
        var chartDraft = (Dictionary<string, string>)Call(page, "CaptureDraft")!;
        Check(chartDraft["synced_source"] != pristine["synced_source"] && chartDraft["synced_chart"] != pristine["synced_chart"], "source/chart-only changes disappear from the unsaved draft");
        Check(page.ViewModel.Name == "Trending Movies Today" && !page.ViewModel.IsSaving, "chart selection did not fill the current suggested name or unexpectedly created the draft");
        page.ViewModel.Name = "My own name"; page.ViewModel.Description = "My own description"; page.ViewModel.MaxItemsText = "27"; page.ViewModel.SyncSchedule = "weekly";
        chartPreset.SelectedIndex = 1; await Layout();
        Probe(All<RadioButton>(page).Single(button => Equals(button.Content, "TMDB chart")).MinWidth == 0,
            "source tabs retain the native120px minimum instead of fitting their label");
        Probe(All<TextBlock>(page).Any(t => t.Text == "Kept your name and description" && t.Visibility == Visibility.Visible),
            "changing a source preserves editable drafts without the current kept-fields explanation");
        Check(page.ViewModel.Name == "My own name" && page.ViewModel.Description == "My own description" && page.ViewModel.MaxItemsText == "27" && page.ViewModel.SyncSchedule == "weekly",
            "changing chart overwrote user-entered draft fields");
        page.ViewModel.Name = page.ViewModel.Description = ""; page.ViewModel.MaxItemsText = ""; page.ViewModel.SyncSchedule = "";
        All<RadioButton>(page).Single(button => Equals(button.Content, "MDBList")).IsChecked = true;
        var search = (TextBox)Read(page, "_listSearch")!; var choices = (StackPanel)Read(page, "_syncedChoices")!;
        var imports = (CollectionsViewModel)Read(page, "_syncedImports")!;
        var extraGroup = new CollectionTemplateCategory { Category = "isolated", Label = "Isolated theme", Templates = [new() { Id = "other", Title = "Other pick", Source = "mdblist", Mdblist = new() { Url = "https://mdblist.com/lists/fixture/other" } }] };
        imports.TemplateGroups.Add(extraGroup); Call(page, "RenderSyncedSource"); await Layout();
        Click(All<Button>((DependencyObject)Read(page, "_syncedThemes")!).Single(b => Equals(b.Content, "Isolated theme"))); await Layout();
        Check(choices.Children.OfType<RadioButton>().Count() == 1 && All<TextBlock>(choices).Any(t => t.Text == "Other pick") && string.IsNullOrEmpty(page.ViewModel.Name),
            "theme selection did not filter picks or unexpectedly selected a list");
        Click(All<Button>((DependencyObject)Read(page, "_syncedThemes")!).Single(b => Equals(b.Content, "All")));
        imports.TemplateGroups.Remove(extraGroup); Call(page, "RenderSyncedSource"); await Layout();
        var titleLimit = (TextBox)Read(page, "_titleLimit")!; titleLimit.Text = "12"; Call(page, "CommitSyncedLimit"); titleLimit.Text = "1e2"; Call(page, "CommitSyncedLimit");
        Check(page.ViewModel.MaxItemsText == "12" && titleLimit.Text == "12", "invalid Synced limit replaced its previous whole-number value");
        titleLimit.Text = ""; Call(page, "CommitSyncedLimit"); Check(string.IsNullOrEmpty(page.ViewModel.MaxItemsText), "clearing Synced limit did not restore the whole list");
        Check(search.IsEnabled && choices.Children.OfType<RadioButton>().Any(), "capabilities-backed MDBList search/popular picks missing");
        var sourcePick = choices.Children.OfType<RadioButton>().First();
        sourcePick.IsChecked = true; await Layout();
        Program.Log($"TRACE selected template: name={page.ViewModel.Name}, poster={page.ViewModel.CurrentPosterUrl == Wire.PosterUrl}, override={string.IsNullOrWhiteSpace(page.ViewModel.PosterSourceUrl)}, selected={((CollectionTemplate?)Read(page, "_syncedPick"))?.Id}.");
        Check(page.ViewModel.CurrentPosterUrl == Wire.PosterUrl && string.IsNullOrWhiteSpace(page.ViewModel.PosterSourceUrl),
            "selecting a template must preview its suggested artwork without staging a user artwork override");
        var headerPoster = (Image)Read(page, "_headerPoster")!;
        await Until(() => headerPoster.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 });
        Check(headerPoster.ActualWidth > 0 && headerPoster.ActualHeight > 0,
            "decoded suggested header artwork has no visible layout area");
        sourcePick.StartBringIntoView(); await Layout();
        var poster = ((Grid)sourcePick.Content).Children.OfType<Border>().Single(border => border.Width == 30 && border.Height == 45 && border.Child is Image);
        poster.StartBringIntoView(); await Until(() => ((Image)poster.Child).Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 });
        var posterClip = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(poster).Clip as Microsoft.UI.Composition.CompositionGeometricClip;
        Check(posterClip?.Geometry is Microsoft.UI.Composition.CompositionRoundedRectangleGeometry geometry && geometry.Size.X == 30 && geometry.Size.Y == 45 && geometry.CornerRadius.X == 5, "current decoded source pick artwork lost its30x45/5px crop");
        var firstCalls = wire.SearchCalls; wire.SearchGate = new(TaskCreationOptions.RunContinuationsAsynchronously); var stale = wire.SearchGate;
        search.Text = "ab"; await Until(() => wire.SearchCalls == firstCalls + 1);
        Check(wire.SearchQuery == "?q=ab", "two-character typed search did not issue the exact scoped query");
        search.Text = ""; await Layout();
        Check(choices.Children.OfType<RadioButton>().Any(row => All<TextBlock>(row).Any(text => text.Text == "Popular pick")), "clearing search did not restore source popular picks");
        stale.TrySetResult(Reply(new { configured = true, items = new[] { Wire.List("stale", "Stale search") } }));
        await Until(() => !((CollectionsViewModel)Read(page, "_syncedImports")!).IsSearchingMdblist); await Layout();
        Check(!All<TextBlock>(choices).Any(text => text.Text.Contains("Stale search")), "late search replaced the empty-query popular picks");
        wire.SearchGate = new(TaskCreationOptions.RunContinuationsAsynchronously); search.Text = "xy";
        await Until(() => wire.SearchCalls == firstCalls + 2);
        wire.SearchGate.TrySetResult(Reply(new { configured = true, items = new[] { Wire.List("current", "Current search") } }));
        await Until(() => All<TextBlock>(choices).Any(text => text.Text == "Current search"));
        var pick = choices.Children.OfType<RadioButton>().Single(row => All<TextBlock>(row).Any(text => text.Text == "Current search"));
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(pick).GetPattern(PatternInterface.SelectionItem)).Select();
        Check(page.ViewModel.Name == "Current search" && ((TextBox)Read(page, "_syncedLink")!).Text == "https://mdblist.com/lists/fixture/current/json", "actual discovery selection did not fill current editor draft and source URL");
        await Capture(frame, "collections-current-synced-discovery-460.png"); wire.SearchGate = null; frame.Content = null;
    }
    // Official MDBListBrowser at silo-server 5d0006f6b (#5534/#5535): the profile's own MDBList lists beside browsing.
    private static async Task OwnListsAsync(Frame frame, Window window, Wire wire, WatchProvidersApi watchProviders, int width)
    {
        async Task<CollectionEditorPage> Open()
        {
            await Viewport(frame, window, width); var opened = new CollectionEditorPage(); frame.Content = opened;
            Set(opened, "_editorActive", true); await opened.ViewModel.LoadReferenceDataCommand.ExecuteAsync(null);
            await (Task)Call(opened, "ConfigureSyncedCreationAsync")!; await Layout(); return opened;
        }
        async Task Shot(CollectionEditorPage shown, string name)
        {
            ((FrameworkElement)Read(shown, "_syncedChoiceFrame")!).StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5, AnimationDesired = false });
            await Layout(); await Capture(frame, name);
        }
        void Inside(CollectionEditorPage shown, string what)
        {
            var choices = (StackPanel)Read(shown, "_syncedChoices")!; var bounds = ((FrameworkElement)Read(shown, "_syncedChoiceFrame")!).TransformToVisual(frame).TransformBounds(new(0, 0, ((FrameworkElement)Read(shown, "_syncedChoiceFrame")!).ActualWidth, ((FrameworkElement)Read(shown, "_syncedChoiceFrame")!).ActualHeight));
            Probe(bounds.Right <= width + .5 && bounds.Left >= 0, $"{what}/{width}: the list box runs past the window (right edge {bounds.Right:0.#})");
            foreach (var row in choices.Children.OfType<RadioButton>())
            {
                var box = row.TransformToVisual(frame).TransformBounds(new(0, 0, row.ActualWidth, row.ActualHeight));
                Probe(box.Right <= bounds.Right + .5 && row.ActualHeight >= 60, $"{what}/{width}: a list row is clipped or squashed ({box.Right:0.#} > {bounds.Right:0.#}, height {row.ActualHeight:0.#})");
                foreach (var text in All<TextBlock>(row).Where(text => text.ActualWidth > 0))
                {
                    var line = text.TransformToVisual(frame).TransformBounds(new(0, 0, text.ActualWidth, text.ActualHeight));
                    Probe(line.Right <= bounds.Right - 8, $"{what}/{width}: '{text.Text}' reaches the list's right edge ({line.Right:0.#} of {bounds.Right:0.#})");
                }
            }
        }
        string Texts(DependencyObject root) => string.Join(" | ", All<TextBlock>(root).Where(text => text.Visibility == Visibility.Visible && !string.IsNullOrEmpty(text.Text)).Select(text => text.Text));
        wire.AccountLists = true; wire.Connectable = false; wire.RejectMine = false;
        wire.MineItems = [
            new { name = "Weekend picks", url = "https://mdblist.com/lists/fixture/weekend", media_types = new[] { "movie" }, items = 42, @private = true, dynamic = false, owned = true },
            new { name = "Shows I liked from somebody else, a public list whose name keeps going well past one line", url = "https://mdblist.com/lists/someone/shows", media_types = new[] { "show" }, items = 7, @private = false, dynamic = true, owned = false },
            new { name = "Everything we keep coming back to on long winter weekends, movies and shows alike", url = "https://mdblist.com/lists/fixture/everything", media_types = new[] { "movie", "show" }, items = 1, @private = true, dynamic = false, owned = true }];
        var page = await Open();
        var choices = (StackPanel)Read(page, "_syncedChoices")!; var search = (TextBox)Read(page, "_listSearch")!;
        var own = (RadioButton)Read(page, "_ownListsTab")!; var browse = (RadioButton)Read(page, "_browseListsTab")!;
        await Until(() => choices.Children.OfType<RadioButton>().Count() == 3);
        Check(((FrameworkElement)Read(page, "_mdblistViewSwitch")!).Visibility == Visibility.Visible && own.IsChecked == true && browse.IsChecked != true, "Your lists is not offered first");
        Probe(Texts(choices).StartsWith("Your MDBList lists From this profile's MDBList connection, private ones too"), $"own lists heading/help: {Texts(choices)}");
        Probe(All<TextBlock>(own).Any(text => text.Text == "Your lists") && All<TextBlock>(own).Any(text => text.Text == "3"), "Your lists tab lacks its label or count");
        Probe(search.PlaceholderText == "Search your lists" && search.IsEnabled, $"own-lists search placeholder is '{search.PlaceholderText}'");
        Probe(((FrameworkElement)Read(page, "_syncedThemes")!).Visibility == Visibility.Collapsed, "themes show over Your lists");
        var rows = choices.Children.OfType<RadioButton>().ToArray();
        Probe(All<TextBlock>(rows[0]).Any(text => text.Text == "PRIVATE") && All<TextBlock>(rows[0]).Any(text => text.Text == "Movies · 42 titles") && All<Viewbox>(rows[0]).Any(), $"private row lacks tag, lock or meta: {Texts(rows[0])}");
        Probe(!All<TextBlock>(rows[1]).Any(text => text.Text == "PRIVATE") && All<TextBlock>(rows[1]).Any(text => text.Text == "Liked · TV · 7 titles"), $"liked row meta: {Texts(rows[1])}");
        Probe(All<TextBlock>(rows[2]).Any(text => text.Text == "1 title"), $"mixed row meta: {Texts(rows[2])}");
        Probe(All<TextBlock>(rows[0]).First().TextReadingOrder == TextReadingOrder.DetectFromContent, "list name does not detect its reading order");
        var help = (TextBlock)Read(page, "_syncedLinkHelp")!;
        Probe(help.Visibility == Visibility.Visible && help.Text == "Private lists work too if they belong to this profile's connected MDBList account.", $"link help: '{help.Text}'");
        Probe(((FrameworkElement)Read(page, "_connectOwnLists")!).Visibility == Visibility.Collapsed, "connect note shows for a connected profile");
        Inside(page, "own lists");
        await Shot(page, $"collections-own-lists-{width}.png");
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(rows[0]).GetPattern(PatternInterface.SelectionItem)).Select(); await Layout();
        var picked = (CollectionTemplate?)Read(page, "_syncedPick");
        Probe(((TextBox)Read(page, "_syncedLink")!).Text == "https://mdblist.com/lists/fixture/weekend/json" && page.ViewModel.Name == "Weekend picks" && picked?.MediaKind == "movie" && picked.Id == "mdblist-account:https://mdblist.com/lists/fixture/weekend",
            $"own-list pick: link={((TextBox)Read(page, "_syncedLink")!).Text}, name={page.ViewModel.Name}, kind={picked?.MediaKind}");
        var searches = wire.SearchCalls;
        search.Text = "zzz"; await Layout(); await Task.Delay(400);
        Probe(!choices.Children.OfType<RadioButton>().Any() && All<TextBlock>(choices).Any(text => text.Text == "None of your lists match “zzz”."), $"no-match: {Texts(choices)}");
        Probe(wire.SearchCalls == searches, "typing in Your lists searched MDBList");
        await Shot(page, $"collections-own-lists-nomatch-{width}.png");
        search.Text = "picks"; await Layout();
        Probe(choices.Children.OfType<RadioButton>().Count() == 1, "filter by name did not keep the one matching list");
        search.Text = "";
        browse.IsChecked = true; await Layout();
        Probe(own.IsChecked != true && search.PlaceholderText == "Search MDBList and popular picks" && All<TextBlock>(choices).Any(text => text.Text.StartsWith("Popular picks")) && !All<TextBlock>(choices).Any(text => text.Text.StartsWith("Your MDBList lists")),
            $"browse view: placeholder={search.PlaceholderText}, list={Texts(choices)}");
        Inside(page, "browse");
        await Shot(page, $"collections-own-lists-browse-{width}.png");
        frame.Content = null;

        wire.RejectMine = true; page = await Open(); choices = (StackPanel)Read(page, "_syncedChoices")!;
        await Until(() => All<TextBlock>(choices).Any(text => text.Text.StartsWith("Couldn't load your MDBList lists.")));
        Probe(((FrameworkElement)Read(page, "_mdblistViewSwitch")!).Visibility == Visibility.Visible, "a failed read hides Your lists");
        await Shot(page, $"collections-own-lists-failed-{width}.png");
        frame.Content = null; wire.RejectMine = false;

        wire.MineItems = []; page = await Open(); choices = (StackPanel)Read(page, "_syncedChoices")!;
        await Until(() => All<TextBlock>(choices).Any(text => text.Text.StartsWith("Popular picks")));
        Probe(((FrameworkElement)Read(page, "_mdblistViewSwitch")!).Visibility == Visibility.Collapsed, "an account without lists is offered Your lists");
        frame.Content = null;

        wire.AccountLists = false; wire.Connectable = true; page = await Open(); choices = (StackPanel)Read(page, "_syncedChoices")!;
        var note = (FrameworkElement)Read(page, "_connectOwnLists")!;
        Probe(note.Visibility == Visibility.Visible && All<TextBlock>(note).Any(text => string.Concat(text.Inlines.Select(inline => inline is Microsoft.UI.Xaml.Documents.Run run ? run.Text : inline is Microsoft.UI.Xaml.Documents.Hyperlink link ? string.Concat(link.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(r => r.Text)) : "")).StartsWith("Connect MDBList in Settings › Watch providers to pick from your own lists")),
            "connect note missing for a profile that could connect MDBList");
        Probe(All<Microsoft.UI.Xaml.Controls.TextBlock>(note).Any(text => text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>().Any()), "connect note has no Watch providers link");
        Probe(((FrameworkElement)Read(page, "_mdblistViewSwitch")!).Visibility == Visibility.Collapsed && ((TextBlock)Read(page, "_syncedLinkHelp")!).Visibility == Visibility.Visible, "connect state shows the switch or hides the private-link help");
        await Shot(page, $"collections-own-lists-connect-{width}.png");
        // Connecting MDBList elsewhere reads the capabilities and lists again.
        wire.AccountLists = true; wire.Connectable = false; wire.MineItems = [new { name = "Fresh list", url = "https://mdblist.com/lists/fixture/fresh", media_types = new[] { "movie" }, items = 3, @private = false, dynamic = false, owned = true }];
        await watchProviders.DeleteConnectionAsync("mdblist");
        await Until(() => All<TextBlock>(choices).Any(text => text.Text == "Fresh list"));
        Probe(note.Visibility == Visibility.Collapsed, "connect note stays after the connection changed");
        frame.Content = null;
        wire.AccountLists = false; wire.Connectable = false; wire.MineItems = [];
    }
    private static async Task ManualDraftAsync(Frame frame, Window window)
    {
        foreach (var width in new[] { 460, 1920, 2566, 3440, 3840, 5120 })
        {
            await Viewport(frame, window, width);
            var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
            await (Task)Call(page, "InitializeNewEditorAsync", "manual")!; await Layout();
            var shell = (FrameworkElement)page.FindName("CollectionEditorShell");
            var shellOrigin = shell.TransformToVisual(page).TransformPoint(new(0, 0));
            var title = (TextBlock)page.FindName("PageTitle");
            var search = (TextBox)page.FindName("SearchBox");
            var section = (Border)page.FindName("ManualItemsSection");
            var save = (Button)page.FindName("SaveButton");
            var saveOrigin = save.TransformToVisual(page).TransformPoint(new(0, 0));
            Program.Log($"TRACE manual draft {width}: page={page.ActualWidth}, shell={shellOrigin.X},{shellOrigin.Y}/{shell.ActualWidth}, title={title.ActualHeight}, search={search.ActualWidth}, save={saveOrigin.Y}/{save.ActualHeight}, enabled={save.IsEnabled}.");
            if (width >= 1024)
            {
                var titleY = title.TransformToVisual(page).TransformPoint(new(0, 0)).Y;
                var basicsY = ((Border)page.FindName("BasicInfoSection")).TransformToVisual(page).TransformPoint(new(0, 0)).Y;
                Program.Log($"TRACE manual rhythm {width}: titleY={titleY}, basicsY={basicsY}, titlesY={section.TransformToVisual(page).TransformPoint(new(0, 0)).Y}, titlesHeight={section.ActualHeight}.");
                Probe(Math.Abs(titleY - 121) < 1 && Math.Abs(basicsY - 181.8) < 1,
                    "manual editor reserves unused header rows or inherited button minimums");
            }
            Probe(Math.Abs(shellOrigin.X - (page.ActualWidth - shell.ActualWidth) / 2) < 1,
                "manual editor column is not centered inside the available page");
            Probe(Math.Abs(shellOrigin.Y - (width >= 1024 ? 56 : 32)) < 1,
                "manual editor does not use the current page-shell top gutter");
            Probe(((TextBlock)page.FindName("PageSubtitle")).Visibility == Visibility.Collapsed,
                "manual create header repeats Not created yet beneath its tag");
            Probe(All<TextBlock>(section).Any(t => t.Text == "Titles") && search.PlaceholderText == "Add a title" && search.MaxWidth == double.PositiveInfinity,
                "manual contents still exposes the legacy Items/search layout");
            Probe(saveOrigin.Y >= 0 && saveOrigin.Y + save.ActualHeight <= page.ActualHeight - 10 && !save.IsEnabled,
                "unnamed create action must be disabled and visible without scrolling");
            Probe(((TextBox)page.FindName("NameTextBox")).PlaceholderText == "" && ((TextBox)page.FindName("DescriptionTextBox")).PlaceholderText == "",
                "manual fields contain legacy placeholder copy");
            var scroll = (ScrollViewer)page.FindName("CollectionEditorScroll");
            var pinnedY = saveOrigin.Y; scroll.ChangeView(null, scroll.ScrollableHeight, null, true); await Layout();
            Probe(Math.Abs(save.TransformToVisual(page).TransformPoint(new(0, 0)).Y - pinnedY) < 1,
                "collection actions move offscreen with the editor contents");
            if (width is 460 or 2566) await Capture(frame, $"collections-manual-draft-{width}.png");
            frame.Content = null;
        }
    }
    private static async Task ManualSearchAsync(Frame frame, Window window, Wire wire)
    {
        await Viewport(frame, window, 460);
        var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
        await (Task)Call(page, "InitializeNewEditorAsync", "manual")!; await Layout();
        var writes = Wire.MutationCalls;
        try
        {
            wire.SearchSecond = true;
            await page.ViewModel.SearchItemsCommand.ExecuteAsync("title"); await Layout();
            var panel = (StackPanel)page.FindName("SearchResultsPanel");
            Probe(All<Border>(panel).Count(b => b.Width == 36 && b.Height == 54) == 2 &&
                All<ScrollViewer>(page).Any(s => s.MaxHeight == 320 && ReferenceEquals(s.Content, panel)),
                "manual search results lack current poster rows and bounded scroll viewport");
            // Kinds the server can send beyond movie/series/season/episode are named in the interface language; an unknown kind shows as sent.
            wire.SearchBooks = true; await page.ViewModel.SearchItemsCommand.ExecuteAsync("books"); await Layout();
            var kinds = All<TextBlock>((DependencyObject)page.FindName("SearchResultsPanel")).Select(t => t.Text).Where(t => t.Contains(" · ")).ToArray();
            Check(new[] { "2024 · Ebook", "2023 · Audiobook", "2022 · Manga", "2021 · comic" }.All(kinds.Contains),
                "title search rows must name book kinds in the interface language and show an unknown kind as sent, got: " + string.Join(" / ", kinds));
            wire.SearchBooks = false; await page.ViewModel.SearchItemsCommand.ExecuteAsync("title"); await Layout();
            await (Task)Call(page, "HandleManualTitleKeyAsync", Windows.System.VirtualKey.Down)!;
            await (Task)Call(page, "HandleManualTitleKeyAsync", Windows.System.VirtualKey.Enter)!; await Layout();
            Check(page.ViewModel.ManualItems.Single().MediaItemId == "second" && Wire.MutationCalls == writes,
                "title keyboard selection chose the wrong row or wrote before collection creation");
            await (Task)Call(page, "HandleManualTitleKeyAsync", Windows.System.VirtualKey.Enter)!;
            Check(page.ViewModel.ManualItems.Count == 1 && Wire.MutationCalls == writes, "repeated title Enter staged a duplicate or wrote remotely");
            await (Task)Call(page, "HandleManualTitleKeyAsync", Windows.System.VirtualKey.Escape)!; await Layout();
            Check(((Border)Read(page, "_manualSearchResults")!).Visibility == Visibility.Collapsed, "Escape retained the title results");
            Set(page, "_manualSearchOpen", true); wire.RejectTitleSearch = true;
            ((TextBox)page.FindName("SearchBox")).Text = "rejected";
            await Until(() => ((StackPanel)Read(page, "_manualSearchProblem")!).Visibility == Visibility.Visible);
            wire.RejectTitleSearch = false;
            Click(All<Button>((DependencyObject)Read(page, "_manualSearchProblem")!).Single());
            await Until(() => page.ViewModel.SearchResults.Count == 2); await Layout();
            Check(((StackPanel)Read(page, "_manualSearchProblem")!).Visibility == Visibility.Collapsed && page.ViewModel.ManualItems.Count == 1,
                "title search Retry retained its error or discarded staged titles");
            wire.EmptyTitleSearch = true; await page.ViewModel.SearchItemsCommand.ExecuteAsync("empty"); await Layout();
            Check(((TextBlock)Read(page, "_manualSearchStatus")!).Text == "No titles match." && ((TextBlock)Read(page, "_manualSearchStatus")!).Visibility == Visibility.Visible,
                "empty title results did not explain the search state");
            wire.EmptyTitleSearch = false; wire.TitleSearchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = page.ViewModel.SearchItemsCommand.ExecuteAsync("slow"); await Layout();
            Check(((TextBlock)Read(page, "_manualSearchStatus")!).Text == "Searching…", "pending title search lacks a loading status");
            ((TextBox)page.FindName("SearchBox")).Text = ""; await pending; await Layout();
            Check(page.ViewModel.SearchResults.Count == 0 && ((TextBlock)Read(page, "_manualSearchStatus")!).Visibility == Visibility.Collapsed && page.ViewModel.ManualItems.Count == 1 && Wire.MutationCalls == writes,
                "cleared search exposes obsolete state or loses the staged collection");
        }
        finally { wire.SearchSecond = wire.SearchBooks = wire.RejectTitleSearch = wire.EmptyTitleSearch = false; wire.TitleSearchGate = null; frame.Content = null; }
    }

    // Official #5933: MDBList order segmented control and link rules for new and saved personal synced lists.
    private static async Task MdbListOrderAsync(Frame frame, Window window, Wire wire, int width)
    {
        var previousSourceUrl = wire.ImportedSourceUrl;
        var previousConfigUrl = wire.ImportedSourceConfigUrl;
        try
        {
            await Viewport(frame, window, width);
            var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
            await page.ViewModel.LoadReferenceDataCommand.ExecuteAsync(null);
            await (Task)Call(page, "ConfigureSyncedCreationAsync")!; await Layout();

            var orderField = (StackPanel)Read(page, "_syncedMdbListOrderField")!;
            var rank = (RadioButton)Read(page, "_syncedMdbListRank")!;
            var custom = (RadioButton)Read(page, "_syncedMdbListCustom")!;
            var link = (TextBox)Read(page, "_syncedLink")!;

            Check(orderField.Visibility == Visibility.Collapsed, $"new/{width}: MDBList order must stay hidden before a list is chosen or pasted");

            // Pasting a valid MDBList link reveals the control on MDBList ranking (default).
            link.Text = "https://mdblist.com/lists/fixture/top-watched"; await Layout();
            Check(orderField.Visibility == Visibility.Visible && rank.IsChecked == true && custom.IsChecked != true,
                $"new/{width}: pasting an MDBList link must show MDBList order on MDBList ranking");
            Check(All<TextBlock>(orderField).Any(t => t.Text == "MDBList order")
                && All<TextBlock>(orderField).Any(t => t.Text == "Custom order follows the order set by hand with Custom Order on the list's MDBList page. Keep MDBList ranking for lists nobody reordered. Private lists always come in MDBList ranking. To show titles in this order, keep Order set to List order."),
                $"new/{width}: MDBList order heading or help text differs from official en.json");

            // Switching to Custom order keeps the control inside the viewport and sends sort=usort on create.
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(custom).GetPattern(PatternInterface.SelectionItem)).Select();
            await Layout();
            Check(custom.IsChecked == true && rank.IsChecked != true, $"new/{width}: selecting Custom order must check it");
            orderField.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5, AnimationDesired = false });
            await Layout();
            var bounds = orderField.TransformToVisual(frame).TransformBounds(new(0, 0, orderField.ActualWidth, orderField.ActualHeight));
            Probe(bounds.Left >= 0 && bounds.Right <= width + .5, $"new/{width}: MDBList order control runs past window ({bounds.Right:0.#} > {width})");
            await Capture(frame, $"collections-mdblist-order-new-{width}.png");

            page.ViewModel.Name = "Top Watched";
            wire.RejectSortWrites = true;
            wire.SortWriteBody = null;
            await (Task)Call(page, "SaveSyncedCreationAsync")!; await Layout();
            Check(wire.SortWriteBody.HasValue && wire.SortWriteBody.Value.GetProperty("url").GetString() == "https://mdblist.com/lists/fixture/top-watched?sort=usort",
                $"new/{width}: creating with Custom order must send ?sort=usort, got {wire.SortWriteBody}");

            // Pasting another list starts on MDBList ranking; pasting a link with sort=usort selects Custom.
            link.Text = "https://mdblist.com/lists/fixture/sitcoms?sort=usort#top"; await Layout();
            Check(custom.IsChecked == true, $"new/{width}: pasting a link with sort=usort must select Custom order");
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(rank).GetPattern(PatternInterface.SelectionItem)).Select(); await Layout();
            link.Text = "https://mdblist.com/lists/fixture/sitcoms?sort=usort"; await Layout();
            Check(rank.IsChecked == true, $"new/{width}: tidying a pasted Custom Order link must keep MDBList ranking picked over it");
            link.Text = "https://mdblist.com/lists/fixture/other-list"; await Layout();
            Check(rank.IsChecked == true, $"new/{width}: pasting another list must start on MDBList ranking");
            wire.RejectSortWrites = false;
            frame.Content = null;

            // Saved MDBList collection stored with sort=usort&sortorder=desc: opens on Custom order, keeps stored link untouched on rename.
            wire.ImportedSourceUrl = "https://mdblist.com/lists/fixture/sitcoms/json?sort=usort&sortorder=desc";
            wire.ImportedSourceConfigUrl = "https://mdblist.com/lists/fixture/sitcoms/json?sort=usort&sortorder=desc";
            page = await Editor(frame, window, "imported");
            await Viewport(frame, window, width); await Layout();
            var savedSection = (Border)page.FindName("ImportedSourceSection");
            var savedRank = All<RadioButton>(savedSection).Single(r => AutomationProperties.GetAutomationId(r) == "CollectionMdbListOrderRank");
            var savedCustom = All<RadioButton>(savedSection).Single(r => AutomationProperties.GetAutomationId(r) == "CollectionMdbListOrderCustom");
            var savedGroup = All<Border>(savedSection).Single(b => AutomationProperties.GetAutomationId(b) == "CollectionMdbListOrder");
            Check(savedCustom.IsChecked == true && savedRank.IsChecked != true, $"saved/{width}: saved Custom Order list must open on Custom order");
            Check(All<TextBlock>(savedSection).Any(t => t.Text == "mdblist.com/lists/fixture/sitcoms/json?sortorder=desc" || t.Text == "mdblist.com/lists/fixture/sitcoms?sortorder=desc"),
                $"saved/{width}: source card must show the link without sort=usort");
            savedGroup.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5, AnimationDesired = false });
            await Layout();
            var savedBounds = savedGroup.TransformToVisual(frame).TransformBounds(new(0, 0, savedGroup.ActualWidth, savedGroup.ActualHeight));
            Probe(savedBounds.Left >= 0 && savedBounds.Right <= width + .5, $"saved/{width}: saved MDBList order control runs past window ({savedBounds.Right:0.#} > {width})");
            await Capture(frame, $"collections-mdblist-order-saved-{width}.png");

            // Rename only: PATCH omits source_url so the untouched stored link stays on the server.
            wire.RejectSortWrites = true;
            wire.SortWriteBody = null;
            page.ViewModel.Name = "Sitcoms renamed";
            await page.ViewModel.SaveCommand.ExecuteAsync(null); await Layout();
            Check(wire.SortWriteBody.HasValue && !wire.SortWriteBody.Value.TryGetProperty("source_url", out _),
                $"saved/{width}: rename-only save must not overwrite the stored link, got {wire.SortWriteBody}");

            // Turning off Custom order keeps sortorder=desc and removes sort=usort.
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(savedRank).GetPattern(PatternInterface.SelectionItem)).Select(); await Layout();
            wire.SortWriteBody = null;
            await page.ViewModel.SaveCommand.ExecuteAsync(null); await Layout();
            Check(wire.SortWriteBody.HasValue && wire.SortWriteBody.Value.GetProperty("source_url").GetString() == "https://mdblist.com/lists/fixture/sitcoms/json?sortorder=desc",
                $"saved/{width}: switching to MDBList ranking must remove sort=usort while keeping sortorder=desc, got {wire.SortWriteBody}");

            // Turning Custom order on for a saved rank link with sortorder=desc appends sort=usort.
            wire.RejectSortWrites = false;
            frame.Content = null;
            wire.ImportedSourceUrl = "https://mdblist.com/lists/fixture/sitcoms/json?sortorder=desc";
            wire.ImportedSourceConfigUrl = "https://mdblist.com/lists/fixture/sitcoms/json?sortorder=desc";
            page = await Editor(frame, window, "imported");
            savedSection = (Border)page.FindName("ImportedSourceSection");
            savedCustom = All<RadioButton>(savedSection).Single(r => AutomationProperties.GetAutomationId(r) == "CollectionMdbListOrderCustom");
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(savedCustom).GetPattern(PatternInterface.SelectionItem)).Select(); await Layout();
            wire.RejectSortWrites = true;
            wire.SortWriteBody = null;
            await page.ViewModel.SaveCommand.ExecuteAsync(null); await Layout();
            Check(wire.SortWriteBody.HasValue && wire.SortWriteBody.Value.GetProperty("source_url").GetString() == "https://mdblist.com/lists/fixture/sitcoms/json?sortorder=desc&sort=usort",
                $"saved/{width}: selecting Custom order must send ?sortorder=desc&sort=usort, got {wire.SortWriteBody}");
        }
        finally
        {
            wire.RejectSortWrites = false;
            wire.ImportedSourceUrl = previousSourceUrl;
            wire.ImportedSourceConfigUrl = previousConfigUrl;
            frame.Content = null;
        }
    }
    private static async Task SmartDraftAsync(Frame frame, Window window, Wire wire)
    {
        foreach (var width in new[] { 1280, 460 })
        {
            await Viewport(frame, window, width); var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
            var previews = wire.PreviewCalls;
            await (Task)Call(page, "InitializeNewEditorAsync", "smart")!; await Layout();
            Probe(All<ComboBox>(page).Any(c => AutomationProperties.GetName(c) == "Kind of titles") && All<Button>(page).Any(b => AutomationProperties.GetName(b).StartsWith("Libraries:")),
                "Smart rules omit the current scope/library sentence");
            Probe(All<TextBlock>(page).Any(t => t.Text == "Titles that match are in the collection. New matches join on their own.") && All<TextBlock>(page).Any(t => t.Text == "Live preview"),
                "Smart rules and preview use retired page sections");
            await Until(() => wire.PreviewCalls > previews && !page.ViewModel.IsPreviewing);
            Check(page.ViewModel.PreviewItems.Count == 24 && page.ViewModel.PreviewTotal == 80 && page.ViewModel.ErrorMessage == null,
                "empty Smart rules do not render their automatic24-title preview");
            using var body = JsonDocument.Parse(wire.PreviewBody!);
            Check(!body.RootElement.GetProperty("query_definition").TryGetProperty("media_scope", out _), "All titles posts an invalid literal all scope instead of omitting it");
            Check(body.RootElement.GetProperty("limit").GetInt32() == 24 && body.RootElement.GetProperty("query_definition").GetProperty("groups").GetArrayLength() == 0,
                "Smart preview changes an empty query or sends the retired20-title limit");
            Check(body.RootElement.GetProperty("query_definition").GetProperty("sort").GetProperty("field").GetString() == "added_at" &&
                body.RootElement.GetProperty("query_definition").GetProperty("sort").GetProperty("order").GetString() == "desc", "new Smart preview does not use the current Date Added/Newest order");
            var previewPanel = (FrameworkElement)Read(page, "_smartPreviewPanel")!; previewPanel.StartBringIntoView(); await Layout();
            Check(All<Border>(previewPanel).Count(b => b.Tag is SiloPlayer.Core.Models.Collections.CollectionPreviewItem) == 24,
                "live Smart preview did not build all poster tiles");
            Check(All<Border>(previewPanel).Where(b => b.Tag is SiloPlayer.Core.Models.Collections.CollectionPreviewItem).All(b =>
                All<TextBlock>(b).Any(t => t.Text == ((SiloPlayer.Core.Models.Collections.CollectionPreviewItem)b.Tag).Title && t.MaxLines == 2 && t.TextTrimming == TextTrimming.CharacterEllipsis)),
                "preview posters omit their visible two-line title captions, including missing artwork");
            await Capture(frame, $"collections-smart-live-preview-{width}.png");
            wire.RejectPreview = true; await page.ViewModel.PreviewCommand.ExecuteAsync(null); await Layout();
            Check(page.ViewModel.PreviewItems.Count == 24 && page.ViewModel.ErrorMessage == null &&
                All<TextBlock>(page).Any(t => t.Text == "The preview didn't load. You can still save."),
                "a failed preview discards healthy matches or blocks the collection draft");
            wire.RejectPreview = false;
            var rules = (DependencyObject)Read(page, "_rulesEditor")!;
            var sort = All<ComboBox>(rules).Single(combo => AutomationProperties.GetName(combo) == "Sort by");
            var direction = All<ComboBox>(rules).Single(combo => AutomationProperties.GetName(combo) == "Direction");
            sort.SelectedItem = sort.Items.Cast<object>().Single(item => item.ToString() == "Content Rating"); await Layout();
            Check(page.ViewModel.RuleDefinition.Sort?.Field == "content_rating" && page.ViewModel.RuleDefinition.Sort?.Order == "asc"
                && direction.Items.Cast<object>().Select(item => item.ToString()).SequenceEqual(new[] { "A–Z", "Z–A" })
                && direction.SelectedItem?.ToString() == "A–Z",
                "Smart Content Rating must default to ascending and offer alphabetical directions in the synced editor's order.");
            direction.SelectedItem = direction.Items.Cast<object>().Single(item => item.ToString() == "Z–A"); await Layout();
            Check(page.ViewModel.RuleDefinition.Sort?.Field == "content_rating" && page.ViewModel.RuleDefinition.Sort?.Order == "desc"
                && direction.SelectedItem?.ToString() == "Z–A",
                "Smart Content Rating's Z–A direction must preserve the field and store descending order.");
            sort.SelectedItem = sort.Items.Cast<object>().Single(item => item.ToString() == "Date Added"); await Layout();
            if (width == 1280)
            {
                var limit = (TextBox)Read(page, "_smartLimit")!; limit.Text = "12"; Call(page, "CommitSmartLimit");
                Check(page.ViewModel.RuleDefinition.Limit == 12, "valid Smart limit was not committed");
                limit.Text = "garbage"; Call(page, "CommitSmartLimit"); Check(page.ViewModel.RuleDefinition.Limit == 12 && limit.Text == "12", "invalid Smart limit coerced the query");
                limit.Text = ""; Call(page, "CommitSmartLimit"); Check(page.ViewModel.RuleDefinition.Limit == null, "clearing the limit does not restore all matches");
                await Task.Delay(300); await Until(() => !page.ViewModel.IsPreviewing);
                wire.PreviewGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var oldItems = page.ViewModel.PreviewItems.ToArray(); var oldCalls = wire.PreviewCalls;
                var pending = page.ViewModel.RefreshPreviewAsync(); await Until(() => wire.PreviewCalls > oldCalls);
                page.ViewModel.InvalidateEditorLoads(); wire.PreviewGate.TrySetResult(Reply(new { total = 0, items = Array.Empty<object>() })); await pending;
                Check(!page.ViewModel.IsPreviewing && page.ViewModel.PreviewItems.SequenceEqual(oldItems), "late preview from an invalidated editor replaced healthy matches"); wire.PreviewGate = null;
                ((DispatcherTimer)Read(page, "_smartPreviewDelay")!).Stop();
            }
            page.ViewModel.AddRuleCommand.Execute(null); await Layout();
            var fieldChoice = All<ComboBox>(page).Single(c => AutomationProperties.GetAutomationId(c) == "Rule field");
            Check(fieldChoice.Height == 36, "Smart rules still use compact32px selectors");
            fieldChoice.StartBringIntoView(); await Layout();
            var ruleSelectors = (Grid)fieldChoice.Parent;
            foreach(var control in ruleSelectors.Children.OfType<FrameworkElement>())
            {
                var origin = control.TransformToVisual(ruleSelectors).TransformPoint(new(0,0));
                Check(origin.X >= -.5 && origin.X + control.ActualWidth <= ruleSelectors.ActualWidth + .5, "wrapped Smart rule control extends outside its panel");
            }
            await Capture(frame, $"collections-smart-rules-{width}.png");
            frame.Content = null; page.ViewModel.InvalidateEditorLoads();
        }
    }
    private static async Task SmartDiscardAsync(Frame frame, Window window, Wire wire)
    {
        foreach (var width in new[] { 1280, 460 })
        {
            var page = await Editor(frame, window, "smart"); await Viewport(frame, window, width);
            var saved = (Dictionary<string, string>)Read(page, "_draftBaseline")!;
            // As in the synced regression, add a draft-only library choice;
            // the fixture's reference endpoint has no libraries on reload.
            page.ViewModel.AvailableLibraries.Add(new() { Id = 987, Name = "Draft library", Type = "movies" });
            Call(page, "PopulateSmartFields");
            var limit = (TextBox)Read(page, "_smartLimit")!;
            var scope = (ComboBox)Read(page, "_smartScope")!;
            var libraries = (StackPanel)Read(page, "_smartLibraries")!;
            var previews = wire.PreviewCalls;
            Check(limit.Focus(FocusState.Keyboard), "Smart Max titles must accept focus for editing.");
            limit.Text = "12";
            Check(scope.Focus(FocusState.Keyboard), "Leaving Smart Max titles must move focus to Kind.");
            scope.SelectedItem = scope.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "series"));
            libraries.Children.OfType<CheckBox>().Single(box => Equals(box.Content, "Draft library")).IsChecked = true;
            await Until(() => wire.PreviewCalls > previews && !page.ViewModel.IsPreviewing); await Layout();
            Check(page.ViewModel.RuleDefinition.Limit == 12 && page.ViewModel.RuleDefinition.MediaScope == "series"
                && page.ViewModel.RuleDefinition.LibraryIds.SequenceEqual(new[] { 987 })
                && ((Border)Read(page, "_editorFooter")!).Visibility == Visibility.Visible && !DraftMatches(page, saved),
                "Editing Smart Max titles, Kind and Libraries must dirty the saved draft.");
            previews = wire.PreviewCalls;
            Call(page, "Discard_Click", page, new RoutedEventArgs());
            await Until(() => !page.ViewModel.IsLoading); await Layout();
            Check(page.ViewModel.ErrorMessage == null && limit.Text == "" && Equals(((ComboBoxItem)scope.SelectedItem).Tag, "all")
                && libraries.Children.OfType<CheckBox>().Count() == 1 && libraries.Children.OfType<CheckBox>().Single().IsChecked == true
                && AutomationProperties.GetName((Button)Read(page, "_smartLibraryPicker")!) == "Libraries: all my libraries",
                "Discard must restore Smart Max titles, Kind, library choices and the library label.");
            await Until(() => wire.PreviewCalls > previews && !page.ViewModel.IsPreviewing);
            using var preview = JsonDocument.Parse(wire.PreviewBody!);
            var query = preview.RootElement.GetProperty("query_definition");
            Check(!query.TryGetProperty("limit", out var previewLimit) || previewLimit.ValueKind == JsonValueKind.Null,
                "Discard preview still uses the discarded Smart title limit.");
            Check((!query.TryGetProperty("media_scope", out var previewScope) || previewScope.ValueKind == JsonValueKind.Null)
                && query.GetProperty("library_ids").GetArrayLength() == 0,
                "Discard must refresh the preview with the saved Kind and Libraries.");
            Check(limit.Focus(FocusState.Keyboard), "Restored Smart Max titles must accept focus."); await Layout();
            Check(scope.Focus(FocusState.Keyboard), "Restored Smart Max titles must allow focus to leave."); await Layout();
            Check(page.ViewModel.RuleDefinition.Limit == null && page.ViewModel.RuleDefinition.MediaScope == null
                && page.ViewModel.RuleDefinition.LibraryIds.Count == 0 && page.ViewModel.SelectedLibraryIds.Count == 0
                && DraftMatches(page, saved) && DraftMatches(page, (Dictionary<string, string>)Read(page, "_draftBaseline")!)
                && ((Border)Read(page, "_editorFooter")!).Visibility == Visibility.Collapsed,
                "Moving focus through Smart Max titles after Discard must not recommit discarded values or dirty the draft.");
            frame.Content = null;
        }
    }

    private static async Task SmartSavedSortAsync(Frame frame, Window window, Wire wire)
    {
        try
        {
            foreach (var (field, order, label) in new[] { ("added_at", "", "Saved order ()"), ("title", "ASC", "Saved order (ASC)"),
                ("future_sort", "ascending", "Saved order (ascending)"), ("title", "asc", "A–Z"), ("release_date", "desc", "Newest first") })
            {
                wire.SmartSortField = field; wire.SmartSortOrder = order;
                var page = await Editor(frame, window, "smart");
                var saved = (Dictionary<string, string>)Read(page, "_draftBaseline")!;
                Check(page.ViewModel.RuleDefinition.Sort?.Field == field && page.ViewModel.RuleDefinition.Sort?.Order == order,
                    "Loading a saved Smart sort must retain its field and legacy/future order.");
                Call(page, "BuildRulesUI"); await Layout();
                var editor = (DependencyObject)Read(page, "_rulesEditor")!;
                var direction = All<ComboBox>(editor).Single(combo => AutomationProperties.GetName(combo) == "Direction");
                Check(direction.SelectedItem?.ToString() == label && DraftMatches(page, saved),
                    "Rebuilding the Smart editor must display the saved direction without throwing or coercing the query.");
                direction.SelectedItem = direction.Items.Cast<object>().Single(item => item.ToString() == (field == "title" ? "Z–A" : field == "added_at" || field == "release_date" ? "Newest first" : "Highest first"));
                await Layout();
                Check(page.ViewModel.RuleDefinition.Sort?.Field == field && page.ViewModel.RuleDefinition.Sort?.Order == "desc",
                    "An explicit Smart direction edit must retain the saved field and write the selected canonical order.");
                frame.Content = null;
            }
        }
        finally { wire.SmartSortField = "added_at"; wire.SmartSortOrder = "desc"; frame.Content = null; }
    }

    private static async Task SmartSavedMatchAsync(Frame frame, Window window, Wire wire)
    {
        try
        {
            wire.SmartQueryGroups = [new(), new()];
            foreach (var match in new[] { "all", "any", "future_match", "ALL", "", " " })
            {
                wire.SmartQueryMatch = match;
                var page = await Editor(frame, window, "smart");
                var saved = (Dictionary<string, string>)Read(page, "_draftBaseline")!;
                var label = match == "all" ? "and" : match == "any" ? "or" : $"Saved match ({match})";
                Check(page.ViewModel.RuleDefinition.Match == match && page.ViewModel.RuleDefinition.Groups.Count == 2,
                    "Loading a saved Smart query must retain its group match and groups.");
                Call(page, "BuildRulesUI"); await Layout();
                var editor = (DependencyObject)Read(page, "_rulesEditor")!;
                var combine = All<ComboBox>(editor).Single(combo => AutomationProperties.GetName(combo) == "How the groups combine");
                Check(combine.SelectedItem?.ToString() == label && page.ViewModel.RuleDefinition.Match == match && DraftMatches(page, saved),
                    "Rebuilding the Smart editor must display the saved group match without throwing or rewriting the query.");
                Call(page, "Discard_Click", page, new RoutedEventArgs());
                await Until(() => !page.ViewModel.IsLoading); await Layout();
                editor = (DependencyObject)Read(page, "_rulesEditor")!;
                combine = All<ComboBox>(editor).Single(combo => AutomationProperties.GetName(combo) == "How the groups combine");
                Check(combine.SelectedItem?.ToString() == label && page.ViewModel.RuleDefinition.Match == match
                    && page.ViewModel.RuleDefinition.Groups.Count == 2 && DraftMatches(page, saved),
                    "Discard must reload the saved group match and groups without coercion.");
                combine.SelectedItem = combine.Items.Cast<object>().Single(item => item.ToString() == (match == "any" ? "and" : "or"));
                await Layout();
                Check(page.ViewModel.RuleDefinition.Match == (match == "any" ? "all" : "any"),
                    "An explicit group-join edit must write the selected canonical match.");
                frame.Content = null;
            }
        }
        finally { wire.SmartQueryMatch = "all"; wire.SmartQueryGroups = []; frame.Content = null; }
    }

    private static async Task<CollectionEditorPage> Editor(Frame frame, Window window, string id)
    {
        await Viewport(frame, window, 460); var page = new CollectionEditorPage(); frame.Content = page;
        Set(page, "_editorActive", true); await (Task)Call(page, "LoadEditorAsync", id)!; await Layout();
        Check(page.ViewModel.ErrorMessage == null && !page.ViewModel.IsReadOnly, "fixture collection did not load editable"); return page;
    }
    private static async Task ManualAsync(Frame frame, Window window, Wire wire)
    {
        var page = await Editor(frame, window, "manual"); var original = page.ViewModel.ManualItems.Single();
        Call(page, "BuildRulesUI"); Call(page, "BuildRulesUI"); await Layout();
        Check(((FrameworkElement)page.FindName("SmartRulesSection")).Visibility == Visibility.Collapsed,
            "rebuilding a hidden Smart editor exposed the wrong collection section");
        await page.ViewModel.SearchItemsCommand.ExecuteAsync("new"); await Layout();
        wire.RejectManual = true; var add = All<Button>((DependencyObject)page.FindName("SearchResultsPanel")).Single(b => Equals(b.Content, "Add"));
        Click(add); await Until(() => wire.AddCalls == 1 && !page.ViewModel.IsManualMutationPending); await Layout();
        Check(page.ViewModel.ErrorMessage != null && page.ViewModel.ManualItems.Single() == original, "failed actual add changed retained manual rows");
        var remove = All<Button>((DependencyObject)page.FindName("ManualItemsPanel")).Single(b => AutomationProperties.GetName(b) == "Remove " + original.Title);
        Click(remove); await Until(() => wire.RemoveCalls == 1 && !page.ViewModel.IsManualMutationPending); await Layout();
        Check(page.ViewModel.ErrorMessage != null && page.ViewModel.ManualItems.Single() == original, "failed actual remove discarded existing manual row");
        await Capture(frame, "collections-manual-failed-add-remove-460.png"); wire.RejectManual = false; frame.Content = null;
    }
    private static async Task ImportedSaveAsync(Frame frame, Window window, Wire wire, NavigationService navigation)
    {
        var seeded = new CollectionEditorPage(); frame.Content = seeded; Set(seeded, "_editorActive", true);
        var route = new CollectionEditorNavigationArgs { CollectionId = "imported", PosterUrl = Wire.PosterUrl };
        route.GetType().GetProperty("PosterIsCollage")?.SetValue(route, true);
        Set(seeded, "_creationRoute", route);
        await (Task)Call(seeded, "LoadEditorAsync", "imported")!; await Layout();
        Check(seeded.ViewModel.CurrentPosterUrl == Wire.PosterUrl && All<TextBlock>(seeded).Any(t => t.Text == "Poster: a collage of its titles"),
            "navigation collage seed must display artwork with its correct attribution");
        await seeded.ViewModel.RemovePosterCommand.ExecuteAsync(null); await Layout();
        Check(((Border)Read(seeded, "_headerCover")!).Visibility == Visibility.Collapsed,
            "staging artwork removal must not resurrect the navigation seed");
        frame.Content = null;
        foreach (var width in new[] { 1280, 460 })
        {
            var initial = await Editor(frame, window, "imported"); await Viewport(frame, window, width);
            var source = (Border)initial.FindName("ImportedSourceSection");
            Probe(All<TextBlock>(source).Any(t => t.Text == "The list it follows") && All<TextBlock>(source).Any(t => t.Text == "Last sync") && All<TextBlock>(source).Any(t => t.Text == "Next sync") && All<TextBlock>(source).Any(t => t.Text == "The list decides"),
                "saved Synced editor omits current source/status/ownership blocks");
            Probe(All<Button>(source).Any(b => AutomationProperties.GetName(b).StartsWith("Match into:")) && All<ComboBox>(source).Any(c => AutomationProperties.GetName(c) == "Default sort"),
                "saved Synced libraries/order are not the current controls");
            var strip = (Grid)Read(initial, "_savedSyncStrip")!;
            Probe(width < 640 || strip.ActualHeight <= 80, "saved Synced status uses unnecessary extra rows or stacked inline labels");
            await Capture(frame, $"collections-imported-initial-{width}.png"); var heading = (TextBlock)initial.FindName("PageTitle"); var name = (TextBox)initial.FindName("NameTextBox"); var fieldGrid = (Grid)initial.FindName("DisplayFilterGrid"); var filters = (ComboBox)initial.FindName("MediaFilterCombo"); var body = initial.FindName("ImportedEditorSurface") as Border; Program.Log($"TRACE imported layout viewport={frame.XamlRoot.Size}, title={heading.FontSize}/{heading.LineHeight}, name={name.ActualWidth}x{name.ActualHeight}, filters=col{Grid.GetColumn(filters)}/row{Grid.GetRow(filters)}, bodyCorner={body?.CornerRadius.TopLeft}, sectionCorner={((Border)initial.FindName("BasicInfoSection")).CornerRadius.TopLeft}, padding={((Border)initial.FindName("BasicInfoSection")).Padding}"); Probe(heading.FontSize == (width < 640 ? 26 : 32) && name.MinHeight == 36 && name.ActualHeight >= 36 && name.HorizontalAlignment == HorizontalAlignment.Stretch && ((FrameworkElement)initial.FindName("CollectionEditorShell")).ActualWidth <= 768.5 && body?.BorderThickness == new Thickness(0) && ((Border)initial.FindName("BasicInfoSection")).CornerRadius.TopLeft == 22, "imported heading/full Name/single divided source panel mismatch"); Probe(Grid.GetRow(filters) == 0 && Grid.GetColumn(filters) == 1 && fieldGrid.ColumnSpacing == 8 && filters.ActualWidth > 100, "current two-column Show only controls clip or have incorrect spacing"); frame.Content = null;
        }
        await Viewport(frame, window, 460); navigation.Navigate<CollectionsPage>(); await Layout(); navigation.Navigate<CollectionEditorPage>("imported");
        await Until(() => frame.Content is CollectionEditorPage p && !p.ViewModel.IsLoading && p.ViewModel.CollectionId == "imported"); await Layout();
        var page = (CollectionEditorPage)frame.Content; ((TextBox)page.FindName("NameTextBox")).Text = "Saved imported name"; await Layout();
        Click((Button)page.FindName("SaveButton")); await Until(() => wire.SaveCalls == 1 && !page.ViewModel.IsSaving); await Layout();
        await Capture(frame, "collections-imported-after-save-460.png");
        Probe(ReferenceEquals(frame.Content, page), "successful imported Save navigated away; pinned source stays in the editor");
        var saved = (Dictionary<string, string>)Read(page, "_draftBaseline")!;
        Probe(!((Dictionary<string, string>)Call(page, "CaptureDraft")!).Any(pair => saved.GetValueOrDefault(pair.Key) != pair.Value) && page.ViewModel.Name == "Saved imported name", "successful imported Save did not establish a clean saved baseline");
        frame.Content = null;
    }

    private static async Task LockedSourcesAsync(Frame frame, Window window)
    {
        foreach (var id in new[] { "discover" })
        foreach (var width in new[] { 460, 1280 })
        {
            var page = await Editor(frame, window, id); await Viewport(frame, window, width); await Layout();
            var source = (Border)page.FindName("ImportedSourceSection");
            var texts = All<TextBlock>(source).Select(t => t.Text).ToArray();
            Check(texts.Contains("Made by a starter pack. Its rules can't be changed here.") && !texts.Contains("The list decides"),
                "locked source must show its retained configuration instead of an ordinary chart's ownership cards");
            Check(texts.Contains("Movies, most popular first"), "locked source summary lost source criteria");
            Program.Log($"TRACE locked source {id}: match={((Button)Read(page, "_syncedMatchButton")!).IsEnabled}, limit={((TextBox)Read(page, "_titleLimit")!).IsEnabled}, schedule={((ComboBox)Read(page, "_savedSchedule")!).IsEnabled}.");
            Check(((Button)Read(page, "_syncedMatchButton")!).IsEnabled && ((TextBox)Read(page, "_titleLimit")!).IsEnabled,
                "Discover libraries and title limit must remain editable");
            Check(((ComboBox)Read(page, "_savedSchedule")!).IsEnabled, "capability-enabled Discover schedule is incorrectly locked");
            await Capture(frame, $"collections-locked-{id}-{width}.png"); frame.Content = null;
        }
    }
    private static async Task ConvertedManualAsync(Frame frame, Window window, Wire wire)
    {
        foreach (var width in new[] { 460, 1280 })
        {
            wire.ImportedName = "My imported favorites";
            var page = await Editor(frame, window, "converted"); await Viewport(frame, window, width); await Layout();
            Check(page.ViewModel.Name == "My imported favorites" && !page.ViewModel.IsImportedCollection,
                "server-converted collection lost its title or was classified as synced");
            Check(((Border)page.FindName("ImportedSourceSection")).Visibility == Visibility.Collapsed,
                "server-converted manual collection still exposes a source/sync panel");
            Check(page.ViewModel.ManualItems.Single().MediaItemId == "one", "converted collection lost retained members");
            var title = (TextBox)page.FindName("NameTextBox");
            Check(title.IsEnabled, "converted manual collection name cannot be edited");
            title.Text = "My renamed favorites"; await Layout();
            var saves = wire.SaveCalls; var mutations = Wire.MutationCalls;
            await page.ViewModel.SaveCommand.ExecuteAsync(null); await page.ViewModel.SyncNowCommand.ExecuteAsync(null); await Layout();
            Check(page.ViewModel.ErrorMessage == null && wire.SaveCalls == saves + 1 && wire.ImportedName == "My renamed favorites"
                && Wire.MutationCalls == mutations + 1 && page.ViewModel.ManualItems.Single().MediaItemId == "one",
                "manual rename altered membership, submitted sync, or failed to retain the renamed title");
            await Capture(frame, $"collections-converted-manual-{width}.png"); frame.Content = null;
        }
    }
    private static async Task RetiredHomeRecipeAsync(Frame frame, Window window)
    {
        await Viewport(frame, window, 460);
        frame.Content = new Grid(); await Layout();
        var config = new Dictionary<string, object> { ["source_provider"] = "trakt", ["source_preset"] = "trending" };
        var host = new StackPanel();
        await (Task)typeof(RecipeGalleryDialog).GetMethod("AddCollectionFieldAsync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [config, host])!;
        var picker = All<ComboBox>(host).Single();
        Check(picker.Items.Count >= 3, "opaque legacy marker incorrectly filtered manual/personal collection options");
        var validate = typeof(RecipeGalleryDialog).GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check(validate.Invoke(null, [new RecipeDefinition { Type = "collection" }, config]) is string,
            "retired auto-backed recipe bypasses required collection selection");
        var row = new SettingsSectionEntry { IsCustom = true, SectionType = "collection", Title = "Old file", Config = config };
        var showing = RecipeGalleryDialog.ShowEditorAsync(frame.XamlRoot, new RecipeCatalogResponse(), row);
        await Until(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).Any(p => All<Grid>(p.Child).Any(g => g.Name == "HomeRowForm")));
        var root = VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).Select(p => p.Child).Single(p => All<Grid>(p).Any(g => g.Name == "HomeRowForm"));
        await Layout();
        Program.Log("TRACE legacy row combos " + string.Join(", ", All<ComboBox>(root).Select(box => $"{box.Header}/{box.IsEnabled}")));
        Check(All<ComboBox>(root).Any(b => Equals(b.Header, "Section Type") && b.IsEnabled), "opaque legacy marker incorrectly locked custom row kind");
        await Capture((FrameworkElement)root, "collections-legacy-home-recipe-460.png");
        Click(All<Button>(root).Single(b => Equals(b.Content, "Cancel"))); await showing;
        frame.Content = null;
    }
    private static async Task ArtworkAsync(Frame frame, Window window, Wire wire)
    {
        var page = await Editor(frame, window, "imported");
        Click((Button)Read(page, "_lookToggle")!); await Layout();
        // Local file bytes only. Native file picker chrome is not automated by this test.
        var bytes = ArtworkAsset.Bytes;
        var filePath = Path.Combine(Program.ResultDirectory, "collection-local-poster.png"); await File.WriteAllBytesAsync(filePath, bytes);
        await (Task)Call(page, "ApplyPosterFileAsync", await StorageFile.GetFileFromPathAsync(Path.GetFullPath(filePath)))!; await Layout();
        var preview = (Image)page.FindName("ImportedPosterPreview"); await Until(() => preview.Source is BitmapImage { PixelWidth: 256 }); preview.StartBringIntoView(); await Layout(); Program.Log($"TRACE artwork initial source={preview.Source?.GetType().Name}, pixels={(preview.Source as BitmapImage)?.PixelWidth}, geometry={preview.ActualWidth}x{preview.ActualHeight}, visibility={preview.Visibility}");
        await Capture(frame, "collections-artwork-draft-460.png");
        var previewFrame = page.FindName("ImportedPosterPreviewFrame") as Border; var previewClip = previewFrame == null ? null : Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(previewFrame).Clip as Microsoft.UI.Composition.CompositionGeometricClip; Program.Log($"TRACE previewFrame={previewFrame?.ActualWidth}x{previewFrame?.ActualHeight}, clip={previewClip?.Geometry?.GetType().Name}"); Probe(previewFrame?.ActualHeight == 128 && previewClip?.Geometry is Microsoft.UI.Composition.CompositionRoundedRectangleGeometry geometry && geometry.Size.Y == 128 && geometry.CornerRadius.X == 12, "picked local artwork is not cropped inside the actual128px rounded draft preview");
        Call(page, "DeleteCollection_Click", page, new RoutedEventArgs());
        await Until(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).Any(p => All<ContentDialog>(p.Child).Any()));
        var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).SelectMany(p => All<ContentDialog>(p.Child)).Single();
        Click(All<Button>(dialog).Single(b => b.Name == "CloseButton")); await Layout();
        Check(wire.Deletes == 0 && page.ViewModel.PosterFileBytes?.Length == bytes.Length, "Delete Cancel wrote or discarded artwork draft");
        Click((Button)page.FindName("ImportedRemoveSelectedPoster")); await Layout();
        Check(page.ViewModel.PosterFileBytes == null && ((Image)page.FindName("ImportedPosterPreview")).Source == null && wire.Deletes == 0,
            "Remove selected file deleted saved artwork or retained the local preview");
        var drop = new Windows.ApplicationModel.DataTransfer.DataPackage();
        drop.SetStorageItems(new[] { await StorageFile.GetFileFromPathAsync(Path.GetFullPath(filePath)) });
        await (Task)Call(page, "ApplyPosterDropAsync", drop.GetView())!; await Layout();
        Check(page.ViewModel.PosterFileBytes?.SequenceEqual(bytes) == true && ((Image)page.FindName("ImportedPosterPreview")).Source is BitmapImage { PixelWidth: 256 },
            "actual storage-item drop callback did not produce the selected local artwork draft");
        preview = (Image)page.FindName("ImportedPosterPreview"); preview.StartBringIntoView(); await Layout();
        await Capture(frame, "collections-artwork-drop-preview-460.png");
        wire.PosterGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = (Button)page.FindName("SaveButton"); Program.Log($"TRACE artwork beforeSave enabled={save.IsEnabled}, readOnly={page.ViewModel.IsReadOnly}, saving={page.ViewModel.IsSaving}"); Click(save); await Layout(); Program.Log($"TRACE artwork afterSave saving={page.ViewModel.IsSaving}, error={page.ViewModel.ErrorMessage}, saveCalls={wire.SaveCalls}, posterCalls={wire.PosterCalls}"); await Until(() => wire.PosterCalls == 1); await Layout();
        Check(!save.IsEnabled && page.ViewModel.PosterFileBytes?.SequenceEqual(bytes) == true, "pending artwork Save permits duplicate writes or discards its draft");
        wire.PosterGate.TrySetResult(Reply(new { message = "Fixture poster rejected" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => !page.ViewModel.IsSaving); await Layout();
        Check(page.ViewModel.ErrorMessage != null && ReferenceEquals(frame.Content, page) && page.ViewModel.PosterFileBytes?.SequenceEqual(bytes) == true && preview.Source != null,
            "rejected poster write lost the editor or selected preview");
        wire.PosterGate = null; Click(save); await Until(() => wire.PosterCalls == 2 && !page.ViewModel.IsSaving && !page.ViewModel.IsLoading); await Layout();
        Check(page.ViewModel.ErrorMessage == null && page.ViewModel.PosterFileBytes == null
            && ((Border)Read(page, "_editorFooter")!).Visibility == Visibility.Collapsed
            && DraftMatches(page, (Dictionary<string, string>)Read(page, "_draftBaseline")!),
            "successful artwork retry did not establish a clean saved editor");
        await (Task)Call(page, "ApplyPosterDropAsync", drop.GetView())!; await Layout();
        Call(page, "Discard_Click", page, new RoutedEventArgs()); await Until(() => !page.ViewModel.IsLoading && page.ViewModel.PosterFileBytes == null); await Layout();
        Check(((Image)page.FindName("ImportedPosterPreview")).Source == null && wire.PosterCalls == 2, "Discard retained selected artwork or wrote another poster");
        frame.Content = null;
    }
    private static async Task SyncedReconnectAsync(Frame frame, Wire wire, SiloApiClient client)
    {
        var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
        await (Task)Call(page, "InitializeNewEditorAsync", "synced")!;
        ((TextBox)Read(page, "_syncedLink")!).Text = wire.ImportedSourceUrl;
        await Layout();
        var editor = page.ViewModel;
        editor.Name = wire.ImportedName;
        editor.IncludeInServerCollections = true;
        editor.SetPosterFile("poster.png", ArtworkAsset.Bytes, "image/png");
        var imports = wire.ImportCalls;
        var posters = wire.PosterCalls;
        var saves = wire.SaveCalls;
        var reconnected = false;
        editor.PropertyChanged += (sender, args) =>
        {
            // The collection and ETag have arrived, but LoadEditorAsync has not finished yet.
            if (!reconnected && args.PropertyName == nameof(editor.IsLoading) && !editor.IsLoading && editor.LoadedCollection != null)
                reconnected = client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true);
        };
        await (Task)Call(page, "SaveSyncedCreationAsync")!;
        Check(reconnected && wire.ImportCalls == imports + 1 && editor.CollectionId == "imported", "Reconnect must not lose or repeat the import.");
        Check(wire.SaveCalls == saves + 1 && wire.SavedVisibility && wire.PosterCalls == posters + 1 && editor.ErrorMessage == null,
            "Reconnect lost the server collections preference or poster: " + editor.ErrorMessage);
        await Layout(); frame.Content = null;
    }

    private static async Task SyncedSortDirectionAsync(Frame frame, Window window)
    {
        foreach (var create in new[] { false, true })
        foreach (var width in new[] { 1280, 460 })
        {
            CollectionEditorPage page;
            if (create)
            {
                await Viewport(frame, window, width);
                page = new CollectionEditorPage(); frame.Content = page;
                Set(page, "_editorActive", true);
                await (Task)Call(page, "InitializeNewEditorAsync", "synced")!;
                await Layout();
            }
            else page = await Editor(frame, window, "imported");
            await Viewport(frame, window, width);
            var sort = (ComboBox)page.FindName("ImportedDefaultSortCombo");
            var order = (Grid)Read(page, "_syncedOrderGrid")!;
            var direction = All<ComboBox>(order).FirstOrDefault(combo => AutomationProperties.GetName(combo) == "Direction");
            Check(direction != null, "Synced collections must expose a separate Direction control.");
            order.StartBringIntoView(); await Layout();
            Check(!direction!.IsEnabled && ((ComboBoxItem)direction.SelectedItem).Content as string == "As listed",
                "Source order must disable direction as As listed.");
            var sortItems = sort.Items.OfType<ComboBoxItem>().ToArray();
            Check(new[] { "rating_rt_critic:desc", "rating_rt_audience:desc" }.All(value => sortItems.Any(item => Equals(item.Tag, value))),
                "New and saved synced editors must offer the server's available RT rating sorts.");
            Check(sort.Focus(FocusState.Keyboard), "Sort must accept keyboard focus before opening its popup.");
            sort.IsDropDownOpen = true; await Layout();
            try
            {
                foreach (var value in new[] { "title:asc", "year:desc", "title:asc" })
                {
                    var item = sortItems.Single(item => Equals(item.Tag, value));
                    sort.SelectedIndex = Array.IndexOf(sortItems, item); await Layout();
                    Check(sort.Items.OfType<ComboBoxItem>().SequenceEqual(sortItems) && ReferenceEquals(sort.SelectedItem, item)
                        && page.ViewModel.DefaultSortValue == value,
                        "Sort navigation must retain its rows and highlighted selection across queued refreshes.");
                }
            }
            finally { sort.IsDropDownOpen = false; }
            Check(direction.IsEnabled && page.ViewModel.DefaultSortValue == "title:asc", "Title must default to ascending.");
            Check(direction.Items.OfType<ComboBoxItem>().Select(item => item.Content as string).SequenceEqual(new[] { "A–Z", "Z–A" }),
                "Alphabetical direction labels differ from the WebUI.");
            var directionItems = direction.Items.OfType<ComboBoxItem>().ToArray();
            Check(direction.Focus(FocusState.Keyboard), "Direction must accept keyboard focus before opening its popup.");
            direction.IsDropDownOpen = true; await Layout();
            try
            {
                foreach (var index in new[] { 1, 0, 1 })
                {
                    direction.SelectedIndex = index; await Layout();
                    Check(direction.Items.OfType<ComboBoxItem>().SequenceEqual(directionItems)
                        && ReferenceEquals(direction.SelectedItem, directionItems[index]),
                        "Direction navigation must retain its rows and highlighted selection across queued refreshes.");
                }
            }
            finally { direction.IsDropDownOpen = false; }
            Check(page.ViewModel.DefaultSortValue == "title:desc" && (string)page.ViewModel.CaptureSortConfig()["order"] == "desc",
                "Direction must update the saved field/order contract.");
            sort.SelectedItem = sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "content_rating:asc")); await Layout();
            Check(page.ViewModel.DefaultSortValue == "content_rating:asc" && direction.Items.OfType<ComboBoxItem>()
                .Select(item => item.Content as string).SequenceEqual(new[] { "A–Z", "Z–A" }),
                "Content Rating must use alphabetical direction labels and default to ascending.");
            page.ViewModel.DefaultSortValue = "release_date:asc"; await Layout();
            Check((string)((ComboBoxItem)sort.SelectedItem).Tag == "release_date:desc" &&
                (string)((ComboBoxItem)direction.SelectedItem).Tag == "asc", "A stored reverse direction must keep its field and direction visible.");
            Check(direction.Items.OfType<ComboBoxItem>().Select(item => item.Content as string).SequenceEqual(new[] { "Oldest first", "Newest first" }),
                "Date direction labels differ from the WebUI.");
            sort.SelectedItem = sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "year:desc")); await Layout();
            Check(page.ViewModel.DefaultSortValue == "year:desc" && direction.Items.OfType<ComboBoxItem>()
                .Select(item => item.Content as string).SequenceEqual(new[] { "Oldest first", "Newest first" }),
                "Year must use the WebUI's date direction labels.");
            CheckClosedDirection(direction, "Newest first");
            sort.SelectedItem = sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "runtime:desc")); await Layout();
            Check(page.ViewModel.DefaultSortValue == "runtime:desc" && direction.Items.OfType<ComboBoxItem>()
                .Select(item => item.Content as string).SequenceEqual(new[] { "Lowest first", "Highest first" }),
                "Numeric field must use default direction and numeric labels.");
            CheckClosedDirection(direction, "Highest first");
            sort.SelectedItem = sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "year:desc")); await Layout();
            direction.SelectedItem = direction.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "asc")); await Layout();
            CheckClosedDirection(direction, "Oldest first");
            sort.SelectedItem = sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "title:asc")); await Layout();
            Check(page.ViewModel.DefaultSortValue == "title:asc", "Changing fields must retain Title's ascending default.");
            CheckClosedDirection(direction, "A–Z");
            page.ViewModel.IsSaving = true; await Layout();
            Check(!direction.IsEnabled && !sort.IsEnabled, "Pending saves must disable both order controls.");
            page.ViewModel.IsSaving = false; await Layout();
            sort.SelectedItem = sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "")); await Layout();
            Check(page.ViewModel.CaptureSortConfig().Count == 0 && !direction.IsEnabled,
                "Source order must explicitly clear the saved default sort.");
            page.ViewModel.DefaultSortValue = "future_sort:desc"; await Layout();
            Check(page.ViewModel.DefaultSortValue == "future_sort:desc" && !direction.IsEnabled &&
                (string)((ComboBoxItem)sort.SelectedItem).Tag == "future_sort:desc",
                "Refreshing controls must preserve an unknown saved field and refuse unsafe direction edits.");
            page.ViewModel.DefaultSortValue = "title:desc"; await Layout();
            var footer = (Border)Read(page, "_editorFooter")!;
            foreach (var control in new FrameworkElement[] { sort, direction })
            {
                Check(((Control)control).Focus(FocusState.Keyboard), "Order control must accept keyboard focus.");
                await Layout();
                var bounds = control.TransformToVisual(order).TransformBounds(new(0, 0, control.ActualWidth, control.ActualHeight));
                Check(bounds.Left >= -1 && bounds.Right <= order.ActualWidth + 1 && bounds.Top >= -1 && bounds.Bottom <= order.ActualHeight + 1,
                    $"Order controls must remain inside the grid at {width}px.");
                var visible = control.TransformToVisual(frame).TransformBounds(new(0, 0, control.ActualWidth, control.ActualHeight));
                var footerTop = footer.TransformToVisual(frame).TransformPoint(new(0, 0)).Y;
                Check(visible.Top >= 0 && visible.Bottom <= footerTop,
                    $"Keyboard-focused order control is hidden behind the actions at {width}px.");
            }
            order.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5 }); await Layout();
            await Capture(frame, $"synced-direction-{(create ? "new" : "saved")}-{width}.png");
            if (!create) await SyncedDiscardAsync(page);
            frame.Content = null;
        }
    }

    private static async Task SyncedSortCapabilitiesAsync(Frame frame, Window window, Wire wire)
    {
        try
        {
            wire.RejectSortWrites = true;
            foreach (var supported in new bool?[] { true, false, null })
            foreach (var create in new[] { false, true })
            {
                wire.CollectionDefaultSort = supported;
                CollectionEditorPage page;
                if (create)
                {
                    await Viewport(frame, window, 460);
                    page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
                    await (Task)Call(page, "InitializeNewEditorAsync", "synced")!;
                    await Layout();
                    All<RadioButton>(page).Single(button => Equals(button.Content, "MDBList")).IsChecked = true;
                    ((TextBox)Read(page, "_syncedLink")!).Text = "https://mdblist.com/lists/fixture/sort/";
                    await Layout();
                    page.ViewModel.Name = "Sort capability fixture";
                }
                else page = await Editor(frame, window, "imported");
                var sort = (ComboBox)page.FindName("ImportedDefaultSortCombo");
                var direction = (ComboBox)Read(page, "_syncedDirection")!;
                page.ViewModel.DefaultSortValue = "title:asc"; await Layout();
                Check(sort.IsEnabled == (supported == true) && direction.IsEnabled == (supported == true),
                    "New and saved synced order controls must require collection_default_sort, including when omitted.");
                Check(Equals(((ComboBoxItem)sort.SelectedItem).Tag, "title:asc") &&
                    Equals(((ComboBoxItem)direction.SelectedItem).Tag, "asc"),
                    "An unsupported default sort must remain visible without being rewritten.");
                page.ViewModel.IsSaving = true; await Layout();
                Check(!sort.IsEnabled && !direction.IsEnabled, "Saving must disable capability-supported order controls too.");
                page.ViewModel.IsSaving = false; await Layout();
                Check(sort.IsEnabled == (supported == true) && direction.IsEnabled == (supported == true),
                    "Finishing a save must not enable unsupported order controls.");
                if (supported == true)
                {
                    direction.SelectedItem = direction.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "desc"));
                    await Layout();
                    Check(page.ViewModel.DefaultSortValue == "title:desc", "A supported direction edit must retain the sort field.");
                }
                else page.ViewModel.DefaultSortValue = "title:desc"; // Independently exercise the write guard.
                wire.SortWriteBody = null;
                if (create) await (Task)Call(page, "SaveSyncedCreationAsync")!;
                else await page.ViewModel.SaveCommand.ExecuteAsync(null);
                await Layout();
                Check(wire.SortWriteBody.HasValue, "The capability check must not prevent other collection fields from being saved.");
                var body = wire.SortWriteBody!.Value;
                Check(body.TryGetProperty("sort_config", out var config) == (supported == true),
                    "PATCH and import bodies must omit sort_config unless collection_default_sort is enabled.");
                if (supported == true)
                    Check(config.GetProperty("field").GetString() == "title" && config.GetProperty("order").GetString() == "desc",
                        "Supported writes must include the independently selected direction.");
                frame.Content = null;
            }
        }
        finally { wire.CollectionDefaultSort = true; wire.RejectSortWrites = false; frame.Content = null; }
    }

    private static void CheckClosedDirection(ComboBox direction, string expected)
    {
        var presenter = All<ContentPresenter>(direction).Single(item => item.Name == "ContentPresenter");
        Check(!direction.IsDropDownOpen && presenter.Content as string == expected &&
            All<TextBlock>(presenter).Any(text => text.Text == expected && text.ActualWidth > 0 && text.ActualHeight > 0),
            $"Closed Direction box must display {expected} after changing fields without changing direction.");
    }

    private static async Task LibrarySelectionAsync(Frame frame, Window window, Wire wire, int width)
    {
        var page = await Editor(frame, window, "imported");
        await Viewport(frame, window, width);
        var vm = page.ViewModel;
        var button = (Button)Read(page, "_syncedMatchButton")!;
        var choices = (StackPanel)Read(page, "_syncedLibraryChoices")!;
        var height = button.ActualHeight;
        vm.SelectedLibraryIds.Add(2);
        Call(page, "RefreshSyncedLibraries");
        Check(!choices.Children.OfType<CheckBox>().Any() && AutomationProperties.GetName(button).EndsWith("1 library"),
            "An empty list cannot mark a library unavailable.");
        vm.AvailableLibraries.Add(new() { Id = 1, Name = "Movies", Type = "movies" });
        vm.AvailableLibraries.Add(new() { Id = 3, Name = "TV", Type = "series" });
        Call(page, "RefreshSyncedLibraries");
        Check(AutomationProperties.GetName(button).EndsWith("1 unavailable library"), "Missing-only summary.");
        vm.SelectedLibraryIds.Add(3);
        Set(page, "_syncedPick", new CollectionTemplate { MediaKind = "movie" });
        Call(page, "RefreshSyncedLibraries");
        Check(vm.SelectedLibraryIds.SequenceEqual([2, 3]), "A media mismatch silently removed the saved choice.");
        button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Until(() => button.IsLoaded && button.ActualHeight > 0);
        button.Flyout.ShowAt(button);
        await Until(() => choices.IsLoaded && choices.ActualHeight > 0);
        var missing = choices.Children.OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "1 unavailable library");
        Check(missing.IsChecked == true && AutomationProperties.GetHelpText(missing) == "Deleted or hidden"
            && height > 0 && button.ActualHeight == height, "Saved picker label, help or height changed.");
        await Capture(choices, $"synced-unavailable-{width}.png");
        choices.Children.OfType<CheckBox>().Single(box => Equals(box.Content, "Movies")).IsChecked = true;
        Check(vm.SelectedLibraryIds.SequenceEqual([2, 3, 1]), "Selecting another library lost saved IDs.");
        missing.IsChecked = false;
        Check(vm.SelectedLibraryIds.SequenceEqual([3, 1]), "Removing missing libraries also removed a named library.");
        choices.Children.OfType<CheckBox>().Single(box => Equals(box.Content, "TV")).IsChecked = false;
        Check(vm.SelectedLibraryIds.SequenceEqual([1]) && !choices.Children.OfType<CheckBox>().Any(box => Equals(box.Content, "TV")),
            "An incompatible library should only be offered until removed.");
        button.Flyout.Hide();
        wire.RejectSortWrites = true; wire.SortWriteBody = null;
        try
        {
            await vm.SaveCommand.ExecuteAsync(null);
            Check(wire.SortWriteBody is { } body && body.GetProperty("library_ids").EnumerateArray().Single().GetString() == "1",
                "The saved list must contain only Movies.");
        }
        finally { wire.RejectSortWrites = false; frame.Content = null; }
        Program.Log($"PASS: {width}px synced list retains hidden and incompatible choices until cleared and saves the remaining ID.");

        await SyncedSourceLibrariesAsync(frame, wire);

        var smart = await Editor(frame, window, "smart");
        await Viewport(frame, window, width);
        smart.ViewModel.AvailableLibraries.Add(new() { Id = 1, Name = "Movies" });
        smart.ViewModel.RuleDefinition.LibraryIds.AddRange([2, 4]);
        Call(smart, "PopulateSmartFields");
        var smartChoices = (StackPanel)Read(smart, "_smartLibraries")!;
        var picker = (Button)Read(smart, "_smartLibraryPicker")!;
        picker.Flyout.ShowAt(picker);
        await Until(() => smartChoices.IsLoaded && smartChoices.ActualHeight > 0);
        await Capture(smartChoices, $"smart-unavailable-{width}.png");
        smartChoices.Children.OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "2 unavailable libraries").IsChecked = false;
        Check(smart.ViewModel.RuleDefinition.LibraryIds.Count == 0 && smart.ViewModel.SelectedLibraryIds.Count == 0
            && smartChoices.Children.OfType<CheckBox>().First().IsChecked == true, "Smart rules must return to all libraries.");
        picker.Flyout.Hide();
        smart.ViewModel.RuleDefinition.Groups.Add(new() { Rules = [new() { Field = "watched", Op = "is", Value = true }] });
        smart.ViewModel.RuleDefinition.LibraryIds.AddRange([2, 2, 1]);
        Call(smart, "PopulateSmartFields");
        wire.PreviewBody = null;
        smartChoices.Children.OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "1 unavailable library").IsChecked = false;
        Check(smart.ViewModel.SelectedLibraryIds.SequenceEqual([1]), "Smart draft retained a duplicate unavailable ID.");
        await Until(() => wire.PreviewBody != null && !smart.ViewModel.IsPreviewing);
        using var preview = JsonDocument.Parse(wire.PreviewBody!);
        static bool OnlyMovies(JsonElement body) => body.GetProperty("query_definition").GetProperty("library_ids").EnumerateArray().Single().GetInt32() == 1;
        Check(OnlyMovies(preview.RootElement), "Smart preview must retain only Movies.");
        wire.RejectSortWrites = true; wire.SortWriteBody = null;
        try
        {
            await smart.ViewModel.SaveCommand.ExecuteAsync(null);
            Check(wire.SortWriteBody is { } saved && OnlyMovies(saved), "Smart save must retain only Movies.");
        }
        finally { wire.RejectSortWrites = false; frame.Content = null; }
        Program.Log($"PASS: {width}px Smart collection removes both unavailable libraries.");

        foreach (var key in new[] { "filter_library_ids", "library_ids" })
        {
            var config = new Dictionary<string, object> { [key] = new[] { 2, 1 } };
            var panel = new StackPanel { Spacing = 4, MaxWidth = 280, VerticalAlignment = VerticalAlignment.Center };
            typeof(RecipeGalleryDialog).GetMethod("AddLibraryChoices", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [panel, vm.AvailableLibraries, config, key, null]);
            frame.Content = panel;
            await Until(() => panel.IsLoaded && panel.ActualHeight > 0);
            var boxes = panel.Children.OfType<CheckBox>().ToArray();
            boxes.Single(box => Equals(box.Content, "TV")).IsChecked = true;
            Check(((List<int>)config[key]).Order().SequenceEqual([1, 2, 3]), "Home dropped a saved library.");
            await Capture(panel, $"home-{key}-{width}.png");
            boxes.Single(box => AutomationProperties.GetName(box) == "1 unavailable library").IsChecked = false;
            Check(((List<int>)config[key]).Order().SequenceEqual([1, 3]), "Home cleared the wrong IDs.");
            foreach (var box in panel.Children.OfType<CheckBox>()) box.IsChecked = false;
            Check(key == "library_ids" ? ((List<int>)config[key]).Count == 0 : !config.ContainsKey(key), "Empty Home filter shape.");
            frame.Content = null;

            config = JsonSerializer.Deserialize<Dictionary<string, object>>($$"""{"{{key}}":["42",1,null,"bad",{},1.5]}""")!;
            panel = new StackPanel();
            typeof(RecipeGalleryDialog).GetMethod("AddLibraryChoices", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [panel, vm.AvailableLibraries, config, key, null]);
            panel.Children.OfType<CheckBox>().Single(box => Equals(box.Content, "TV")).IsChecked = true;
            Check(((List<int>)config[key]).Order().SequenceEqual([1, 3, 42]), "Home must accept numeric strings and ignore malformed IDs.");

            // The fixture's successful library read returns no choices. Exercise both Home callers.
            config = JsonSerializer.Deserialize<Dictionary<string, object>>($$"""{"{{key}}":["42",null,"bad"]}""")!;
            var host = new StackPanel();
            var recipe = new RecipeDefinition { Type = key == "library_ids" ? "custom_filter" : "watchlist" };
            await (Task)typeof(RecipeGalleryDialog).GetMethod("BuildParameterFieldsAsync", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [recipe, config, host, new TextBlock()])!;
            var libraries = host.Children.OfType<Expander>().First();
            libraries.IsExpanded = true;
            frame.Content = host;
            var all = ((StackPanel)libraries.Content).Children.OfType<Button>().Single();
            await Until(() => all.IsLoaded);
            Check(config[key] is JsonElement && all.IsEnabled, "Loading an empty library list must not clear saved IDs.");
            Click(all);
            await Until(() => !all.IsEnabled);
            Check(key == "library_ids" ? ((List<int>)config[key]).Count == 0 : !config.ContainsKey(key), "Home reset with no visible libraries.");
            frame.Content = null;
            Program.Log($"PASS: {width}px Home {key} preserves and clears only the selected libraries.");
        }
    }

    private static async Task SyncedSourceLibrariesAsync(Frame frame, Wire wire)
    {
        var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
        await (Task)Call(page, "InitializeNewEditorAsync", "synced")!;
        await Layout();
        var vm = page.ViewModel;
        vm.AvailableLibraries.Add(new() { Id = 1, Name = "Movies", Type = "movies" });
        vm.AvailableLibraries.Add(new() { Id = 3, Name = "TV", Type = "series" });
        var choices = (StackPanel)Read(page, "_syncedLibraryChoices")!;
        var picks = (StackPanel)Read(page, "_syncedChoices")!;
        picks.Children.OfType<RadioButton>().Single().IsChecked = true;
        await Layout();
        Check(Equals(choices.Children.OfType<CheckBox>().Single().Content, "Movies"), "Movie pick must exclude TV.");
        choices.Children.OfType<CheckBox>().Single().IsChecked = true;
        ((TextBox)Read(page, "_syncedLink")!).Text = "https://mdblist.com/lists/fixture/replacement";
        await Until(() => choices.Children.OfType<CheckBox>().Any(box => Equals(box.Content, "TV")));
        Check(vm.SelectedLibraryIds.SequenceEqual([1]), "Replacing the link must not drop selected libraries.");
        var chart = All<RadioButton>(page).Single(tab => AutomationProperties.GetName(tab) == "TMDB chart");
        var mdblist = All<RadioButton>(page).Single(tab => AutomationProperties.GetName(tab) == "MDBList");
        chart.IsChecked = true;
        var cards = (Grid)Read(page, "_syncedChartCards")!;
        cards.Children.OfType<RadioButton>().Single(card => Equals(card.Tag, "now_playing")).IsChecked = true;
        mdblist.IsChecked = true;
        choices.Children.OfType<CheckBox>().Single(box => Equals(box.Content, "Movies")).IsChecked = false;
        choices.Children.OfType<CheckBox>().Single(box => Equals(box.Content, "TV")).IsChecked = true;
        Check(vm.SelectedLibraryIds.SequenceEqual([3]), "MDBList should allow a TV-only restriction.");
        chart.IsChecked = true;
        vm.Name = "Now playing";
        wire.RejectSortWrites = true; wire.SortWriteBody = null;
        try
        {
            await (Task)Call(page, "SaveSyncedCreationAsync")!;
            Check(wire.SortWriteBody is { } body && body.GetProperty("media_type").GetString() == "movie"
                && !body.TryGetProperty("library_ids", out _), "Returning to a movie chart must not send a TV-only restriction.");
        }
        finally { wire.RejectSortWrites = false; frame.Content = null; }
    }

    private static async Task SyncedDiscardAsync(CollectionEditorPage page)
    {
        var saved = (Dictionary<string, string>)Read(page, "_draftBaseline")!;
        Click(All<Button>((Border)page.FindName("ImportedSourceSection")).Single(button => Equals(button.Content, "Change link")));
        await Layout();
        Check((bool)Read(page, "_savedSourceChanging")!, "Change link must open the saved source editor.");
        page.ViewModel.SourceUrl = "https://mdblist.com/lists/fixture/discarded/";
        // The fixture's server has no libraries. Add a local choice to verify
        // that Discard rebuilds the flyout from the reloaded reference data.
        page.ViewModel.AvailableLibraries.Add(new() { Id = 987, Name = "Draft library", Type = "movies" });
        Call(page, "RefreshSyncedLibraries");
        var choices = (StackPanel)Read(page, "_syncedLibraryChoices")!;
        choices.Children.OfType<CheckBox>().Single().IsChecked = true;
        var limit = (TextBox)Read(page, "_titleLimit")!;
        var sort = (ComboBox)page.FindName("ImportedDefaultSortCombo");
        Check(limit.Focus(FocusState.Keyboard), "Max titles must accept focus for editing.");
        limit.Text = "5";
        Check(sort.Focus(FocusState.Keyboard), "Leaving Max titles must move focus to Sort.");
        await Layout();
        Check(page.ViewModel.MaxItemsText == "5" && page.ViewModel.SelectedLibraryIds.Contains(987)
            && ((Border)Read(page, "_editorFooter")!).Visibility == Visibility.Visible && !DraftMatches(page, saved),
            "Editing Max titles and libraries must dirty the synced draft.");
        Call(page, "Discard_Click", page, new RoutedEventArgs());
        await Until(() => !page.ViewModel.IsLoading); await Layout();
        Check(page.ViewModel.ErrorMessage == null && limit.Text == saved["limit"] && !(bool)Read(page, "_savedSourceChanging")!
            && choices.Children.OfType<CheckBox>().Count() == page.ViewModel.AvailableLibraries.Count
            && AutomationProperties.GetName((Button)Read(page, "_syncedMatchButton")!) == "Match into: All my libraries",
            "Discard must restore Max titles, library choices, the Match into label and the closed source editor.");
        Check(limit.Focus(FocusState.Keyboard), "Restored Max titles must accept focus.");
        await Layout();
        Check(sort.Focus(FocusState.Keyboard), "Restored Max titles must allow focus to leave.");
        await Layout();
        Check(DraftMatches(page, saved) && DraftMatches(page, (Dictionary<string, string>)Read(page, "_draftBaseline")!)
            && ((Border)Read(page, "_editorFooter")!).Visibility == Visibility.Collapsed,
            "Moving focus through Max titles after Discard must not recommit discarded values or dirty the draft.");
    }

    private static bool DraftMatches(CollectionEditorPage page, Dictionary<string, string> baseline)
    {
        var draft = (Dictionary<string, string>)Call(page, "CaptureDraft")!;
        return draft.Count == baseline.Count && draft.All(pair => baseline.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    // Scrollbar gutter: the collection editor title results fit two titles with no gutter and their full width, and scroll sixteen with
    // their rows clear of the bar and nothing cut, at default and Extra Large text.
    private static async Task GutterAsync(Frame frame, Window window, Wire wire)
    {
        try
        {
            await Viewport(frame, window, 1280);
            var page = new CollectionEditorPage(); frame.Content = page; Set(page, "_editorActive", true);
            await (Task)Call(page, "InitializeNewEditorAsync", "manual")!; await Layout();
            Set(page, "_manualSearchOpen", true);
            var panel = (StackPanel)page.FindName("SearchResultsPanel");
            ScrollViewer Results() => All<ScrollViewer>(page).Single(s => ReferenceEquals(s.Content, panel));
            wire.SearchSecond = true; await page.ViewModel.SearchItemsCommand.ExecuteAsync("title"); await Layout();
            ScrollbarGutterSurfaces.Fits(Results(), 0, "Collection editor title results, two titles");
            wire.SearchMany = true; await page.ViewModel.SearchItemsCommand.ExecuteAsync("many"); await Layout();
            ((FrameworkElement)Read(page, "_manualSearchResults")!).StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5, AnimationDesired = false }); await Layout();
            await ScrollbarGutterSurfaces.OverflowAsync(Results, panel, "Collection editor title results, sixteen titles", frame, "gutter-collection-title-results");
        }
        finally { wire.SearchSecond = wire.SearchMany = false; frame.Content = null; }
    }
    private static async Task Viewport(Frame frame, Window window, int width)
    { window.AppWindow.ResizeClient(new(width, 900)); frame.Width = width; await Layout(); var actual = window.AppWindow.ClientSize; Check(actual.Width == width && actual.Height == 900 && Math.Abs(frame.XamlRoot.Size.Width - width) < 1, "collection fixture viewport is clamped or mislabeled"); }
    private static async Task Layout() { await Task.Delay(250); }
    private static async Task Until(Func<bool> ready) { for (var n = 0; n < 200 && !ready(); n++) await Task.Delay(25); Check(ready(), "native collection operation did not settle"); }
    private static void Probe(bool ok, string message) { if (!ok) { Failures.Add(message); Program.Log("FAIL assertion: " + message); } }
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    private static object? Call(object obj, string method, params object?[] args) => obj.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(obj, args);
    private static object? Read(object obj, string name) => obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(obj);
    private static void Set(object obj, string name, object value) => obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(obj, value);
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject { if (root is T match) yield return match; for (var n = 0; n < VisualTreeHelper.GetChildrenCount(root); n++) foreach (var item in All<T>(VisualTreeHelper.GetChild(root, n))) yield return item; }
    private static async Task Capture(FrameworkElement frame, string name)
    {
        await Layout(); frame.Clip = new RectangleGeometry { Rect = new(0, 0, frame.ActualWidth, frame.ActualHeight) }; var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(frame);
        Program.Log($"TRACE {name} actualFrame={frame.ActualWidth}x{frame.ActualHeight}, bitmap={bitmap.PixelWidth}x{bitmap.PixelHeight}, XamlRoot={frame.XamlRoot.Size}");
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0 && (frame is not Frame || bitmap.PixelWidth == (int)frame.Width && bitmap.PixelHeight == 900), "collection screenshot is not the actual rendered surface/client boundary");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory)); var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting); using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream); encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray()); await encoder.FlushAsync();
    }
    private sealed class Services(IServiceProvider fallback, Dictionary<Type, Func<object>> factories) : IServiceProvider { public object? GetService(Type type) => factories.TryGetValue(type, out var factory) ? factory() : fallback.GetService(type); }
    private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) { var reply = new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body)) }; reply.Headers.ETag = new("\"collections-fixture\""); return reply; }
    // An isolated loopback image endpoint exercises the real WinUI BitmapImage pipeline.
    // The controlled PNG is shared with the reference fixture; no production artwork is accessed.
    private sealed class ArtworkOnlyHandler(string allowedUrl) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri?.AbsoluteUri == allowedUrl, "Collection artwork attempted an unowned endpoint");
            return base.SendAsync(request, token);
        }
    }
    private sealed class ArtworkAsset : IAsyncDisposable
    {
        internal static readonly byte[] Bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAQAAAAEACAYAAABccqhmAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAM6SURBVHhe7daxEYJQAARRsRUCHUMicjqmD5ugCA0/+W9h3wuvgJ1bfsd7PMj6bOc8EfKcB6BDACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBs+X/3MY90vK51ngjxACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACBMACDsBoKICZScmj7NAAAAAElFTkSuQmCC");
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _servedBytes;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;
        internal string Url { get; }
        internal ArtworkAsset()
        {
            var realArtwork = Environment.GetEnvironmentVariable("SILO_NATIVE_COLLECTIONS_ARTWORK_FILE");
            _servedBytes = string.IsNullOrEmpty(realArtwork) ? Bytes : File.ReadAllBytes(realArtwork);
            _listener.Start(); Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/collection-poster.png";
            _serving = ServeAsync();
        }
        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                    using var stream = connection.GetStream();
                    var request = new byte[8192]; await stream.ReadAsync(request, _stop.Token);
                    var headers = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {(_servedBytes[0] == 255 ? "image/jpeg" : "image/png")}\r\nContent-Length: {_servedBytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, _stop.Token); await stream.WriteAsync(_servedBytes, _stop.Token); await stream.FlushAsync(_stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (System.Net.Sockets.SocketException) when (_stop.IsCancellationRequested) { }
        }
        public async ValueTask DisposeAsync()
        { _stop.Cancel(); _listener.Stop(); await _serving; _stop.Dispose(); }
    }
    private sealed class Wire : HttpMessageHandler
    {
        internal static string PosterUrl = ""; internal static int MutationCalls;
        internal static readonly CollectionTemplate Template = new() { Id = "fixture", Title = "A current collection template with a long title", Description = "Collection template description", Source = "tmdb", MediaKind = "movie", Icon = "🎬", RequiresProfile = true, DefaultSyncSchedule = "0 0 * * *", DefaultLimit = 100, PosterPath = "/artwork/template.png" };
        internal string[] ImportSources = ["tmdb", "mdblist", "tmdb_list"]; internal bool RejectCapabilities;
        internal bool AccountLists, Connectable, RejectMine; internal object[] MineItems = [];
        internal bool? CollectionDefaultSort = true; internal bool RejectSortWrites; internal JsonElement? SortWriteBody;
        internal int ImportCalls; internal bool SavedVisibility;
        internal int PreviewCalls; internal string? PreviewBody; internal bool RejectPreview;
        internal string SmartSortField = "added_at", SmartSortOrder = "desc";
        internal string SmartQueryMatch = "all"; internal QueryGroup[] SmartQueryGroups = [];
        internal TaskCompletionSource<HttpResponseMessage>? PreviewGate;
        internal TaskCompletionSource<HttpResponseMessage>? SearchGate, PosterGate, TitleSearchGate; internal int SearchCalls, TopCalls, AddCalls, RemoveCalls, SaveCalls, Deletes, PosterCalls; internal string? SearchQuery; internal bool RejectManual, SearchSecond, SearchBooks, SearchMany, RejectTitleSearch, EmptyTitleSearch; internal string ImportedName = "Imported fixture"; internal string ImportedSourceUrl = "https://mdblist.com/lists/fixture/top/"; internal string? ImportedSourceConfigUrl;
        internal static object List(string id, string name) => new { id = id == "top" ? 2 : 1, name, user_name = "Fixture", mediatype = "movie", items = 12, likes = 3, url = "https://mdblist.com/lists/fixture/" + id };
        private object Collection(string id) => id == "smart"
            ? new { id, name = "Smart fixture", collection_type = "smart", creator_profile_id = "fixture", query_definition = new { library_ids = Array.Empty<int>(), match = SmartQueryMatch, groups = SmartQueryGroups, sort = new { field = SmartSortField, order = SmartSortOrder } } }
            : id == "converted"
            ? new { id, name = ImportedName, collection_type = "manual", creator_profile_id = "fixture", source_url = "", source_config = new { }, sync_schedule = (string?)null }
            : new { id, name = id == "manual" ? "Manual fixture" : ImportedName, collection_type = id == "manual" ? "manual" : id == "discover" ? "tmdb" : "mdblist", creator_profile_id = "fixture", source_url = ImportedSourceUrl, source_config = new { url = ImportedSourceConfigUrl, limit = 100, mode = id == "discover" ? "tmdb_discover" : "mdblist", media_type = "movie", preset = "trending", discover = new { sort_by = "popularity.desc" } }, sync_cadence = "daily", updated_at = "2026-10-01T00:00:00Z" };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get && request.RequestUri?.AbsolutePath != "/api/v2/collections/preview") MutationCalls++;
            Check(request.RequestUri?.Host == "collections-acceptance.invalid", "collection fixture attempted external network"); var path = request.RequestUri!.AbsolutePath; Program.Log($"TRACE collection wire {request.Method} {path}");
            if (RejectSortWrites && (request.Method == HttpMethod.Patch || request.Method == HttpMethod.Post && path.StartsWith("/api/v2/collections/import/")))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); SortWriteBody = body.RootElement.Clone();
                // Keep the draft open; these cases inspect writes, not creation/navigation.
                return Reply(new { message = "Fixture sort write rejected" }, HttpStatusCode.UnprocessableEntity);
            }
            if (path == "/api/v2/collections/import/mdblist" && request.Method == HttpMethod.Post)
            {
                ImportCalls++;
                return Reply(new { collection = Collection("imported") }, HttpStatusCode.Created);
            }
            if (path == "/api/v2/collections/imported/poster")
            {
                PosterCalls++; Check(request.Method == HttpMethod.Put && request.Content is MultipartFormDataContent, "artwork save is not the canonical multipart PUT");
                var poster = ((MultipartFormDataContent)request.Content!).Single();
                Check(poster.Headers.ContentDisposition?.Name?.Trim('"') == "poster" && poster.Headers.ContentType?.MediaType == "image/png" && (await poster.ReadAsByteArrayAsync(ct)).Length > 0,
                    "artwork payload lost its file field, MIME type or bytes");
                return PosterGate is null ? Reply(Collection("imported")) : await PosterGate.Task.WaitAsync(ct);
            }
            if (path == "/api/v2/collections/import/mdblist/mine") return RejectMine ? Reply(new { title = "MDBList unavailable", status = 502, detail = "MDBList did not answer." }, HttpStatusCode.BadGateway) : Reply(new { configured = true, items = MineItems });
            if (path.EndsWith("/mdblist/search")) { SearchCalls++; SearchQuery = request.RequestUri.Query; return await SearchGate!.Task.WaitAsync(ct); }
            if (path == "/api/v2/collections/preview") { PreviewCalls++; PreviewBody = await request.Content!.ReadAsStringAsync(ct); if (PreviewGate != null) return await PreviewGate.Task; return RejectPreview ? Reply(new { message = "Fixture preview rejected" }, HttpStatusCode.ServiceUnavailable) : Reply(new { total = 80, items = Enumerable.Range(0, 24).Select(i => new { content_id = "preview-" + i, title = "Preview " + i, type = "movie", poster_url = PosterUrl }).ToArray() }); }
            if (path.EndsWith("/mdblist/top")) { TopCalls++; return Reply(new { configured = true, items = new[] { List("top", "Top list") } }); }
            if (path == "/api/v2/capabilities/ratings") return Reply(new { state = "available", sources = new[] { new { source = "rt_critic" }, new { source = "rt_audience" } } });
            if (path == "/api/v2/collections/capabilities")
            {
                if (RejectCapabilities) return Reply(new { message = "Fixture capabilities rejected" }, HttpStatusCode.ServiceUnavailable);
                var capabilities = new Dictionary<string, object> { ["item_reorder"] = false, ["imports"] = true,
                    ["import_sources"] = ImportSources, ["mdblist_search"] = true, ["artwork"] = true, ["sync_schedule_editable"] = true,
                    ["mdblist_account_lists"] = AccountLists, ["mdblist_account_lists_connectable"] = Connectable };
                if (CollectionDefaultSort is { } supported) capabilities["collection_default_sort"] = supported;
                return Reply(capabilities);
            }
            if (path == "/api/v2/collections/templates") return Reply(new { categories = new[] { new { category = "featured", label = "Featured", templates = new[] { new { id = Template.Id, title = Template.Title, description = Template.Description, source = "tmdb", media_kind = "movie", icon = Template.Icon, requires_profile = true, default_sync_schedule = Template.DefaultSyncSchedule, default_limit = 100, poster_path = PosterUrl, mdblist = new { url = "" } }, new { id = "popular", title = "Popular pick", description = "Source pick", source = "mdblist", media_kind = "movie", icon = Template.Icon, requires_profile = false, default_sync_schedule = "0 0 * * *", default_limit = 100, poster_path = PosterUrl, mdblist = new { url = "https://mdblist.com/lists/fixture/popular/" } } } } } });
            if (path == "/api/v2/collections") return Reply(new { items = new[] { Collection("manual"), Collection("imported") }, groups = Array.Empty<object>() });
            if (path is "/api/v2/collections/manual/items" or "/api/v2/collections/converted/items") return Reply(new { items = new[] { new { media_item_id = "one", content_id = "one", title = "Retained title", type = "movie", position = 0 } }, page = new { has_more = false } });
            if (path.StartsWith("/api/v2/collections/manual/items/")) { if (request.Method == HttpMethod.Put) AddCalls++; else if (request.Method == HttpMethod.Delete) RemoveCalls++; return Reply(new { message = "Fixture manual write rejected" }, RejectManual ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK); }
            if (path is "/api/v2/collections/manual" or "/api/v2/collections/imported" or "/api/v2/collections/discover" or "/api/v2/collections/converted" or "/api/v2/collections/smart")
            {
                if (request.Method == HttpMethod.Delete) Deletes++;
                if (request.Method == HttpMethod.Patch)
                {
                    SaveCalls++;
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    if (body.RootElement.TryGetProperty("name", out var name)) ImportedName = name.GetString()!;
                    SavedVisibility = body.RootElement.TryGetProperty("include_in_server_collections", out var visible) && visible.ValueKind == JsonValueKind.True;
                }
                return Reply(Collection(path.Split('/')[^1]));
            }
            if (path == "/api/v2/catalog")
            {
                if (TitleSearchGate != null) return await TitleSearchGate.Task.WaitAsync(ct);
                if (RejectTitleSearch) return Reply(new { message = "Fixture title search rejected" }, HttpStatusCode.ServiceUnavailable);
                var titles = new List<object>();
                if (!EmptyTitleSearch) { titles.Add(new { content_id = "new", title = "New title", type = "movie", year = 2026 }); if (SearchSecond) titles.Add(new { content_id = "second", title = "Second title", type = "episode", year = 2025 });
                    if (SearchBooks) { titles.Add(new { content_id = "book-1", title = "Ebook title", type = "ebook", year = 2024 }); titles.Add(new { content_id = "book-2", title = "Audiobook title", type = "audiobook", year = 2023 }); titles.Add(new { content_id = "book-3", title = "Manga title", type = "manga", year = 2022 }); titles.Add(new { content_id = "other-1", title = "Comic title", type = "comic", year = 2021 }); }
                    if (SearchMany) for (var n = 0; n < 14; n++) titles.Add(new { content_id = $"many-{n}", title = $"Fixture title {n} with a longer name than most", type = "movie", year = 2000 + n }); }
                return Reply(new { items = titles, page = new { has_more = false } });
            }
            return Reply(new { items = Array.Empty<object>(), libraries = Array.Empty<object>(), page = new { has_more = false } });
        }
    }
}
