using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views;
using SiloPlayer.ViewModels;
using System.Text.Json;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using System.Net;

internal static class SettingsVisualRegressionFixture
{
    internal static async Task RunSubtitleSelectionAsync(StackPanel parent)
    {
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var services = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)services.GetValue(null)!;
        using var requests = new HttpClient(new SettingsDataHandler());
        var client = new SiloApiClient(requests);
        client.SetBaseUrl("https://subtitle-selection.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Primary", IsPrimary = true });
        var wire = new SettingsDataHandler { Revision = 40, BatchedWrites = true };
        using var fixture = new Services(previous, new RequestsApi(client), wire, auth);
        services.SetValue(null, fixture);
        SettingsPage? page = null;
        try
        {
            page = new SettingsPage { Width = 960, Height = 800 };
            parent.Children.Add(page);
            await Until(() => page.IsLoaded);
            typeof(SettingsPage).GetMethod("ShowSettingsDetail", instance)!.Invoke(page, [page.FindName("SubtitlesTab")]);
            var sync = typeof(SettingsPage).GetMethod("SyncComboBoxes", instance)!;
            async Task Read(CancellationToken cancellation = default)
            {
                await page.ViewModel.RefreshPlaybackSettingsSectionAsync(false, cancellation);
                sync.Invoke(page, null);
            }
            ContentDialog? Prompt() => (ContentDialog?)typeof(SettingsPage).GetField("_subtitleLanguagePrompt", instance)!.GetValue(page);
            var mode = (ComboBox)page.FindName("SubtitleModeComboBox");
            var fallback = (ComboBox)page.FindName("SubtitleFallbackComboBox");
            var row = (FrameworkElement)page.FindName("SubtitleFallbackRow");
            await Read();
            if (wire.Writes != 0) throw new InvalidOperationException("Reading subtitle choices sent a write.");
            if (row.Visibility != Visibility.Visible || fallback.IsEnabled || !mode.IsEnabled ||
                ((FrameworkElement)page.FindName("SubtitleLanguageNote")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("Missing language must leave the fallback visible but unused.");
            Program.Log("PASS: revision 40 offers the fallback and explains the missing preferred language.");
            try { await Read(new CancellationToken(true)); }
            catch (OperationCanceledException) { }
            sync.Invoke(page, null);
            if (row.Visibility != Visibility.Visible || !mode.IsEnabled)
                throw new InvalidOperationException("An interrupted refresh lost the loaded selection.");
            var writes = wire.Writes;
            mode.SelectedItem = mode.Items.OfType<ComboBoxItem>().Single(item => item.Tag as string == "always");
            await Until(() => Prompt() is { IsLoaded: true });
            Prompt()!.Hide();
            await Until(() => Prompt() == null && mode.IsEnabled);
            if (wire.Writes != writes || mode.SelectedItem is not ComboBoxItem { Tag: "auto" })
                throw new InvalidOperationException("Cancel changed the stored or displayed mode.");
            Program.Log("PASS: a cancelled refresh keeps the chooser usable and cancelling Always on sends no write.");
            static ComboBoxItem Choice(ComboBox combo, string tag) =>
                combo.Items.OfType<ComboBoxItem>().Single(item => item.Tag as string == tag);
            static bool Inherits(ComboBox combo, string tag) =>
                combo.SelectedItem is ComboBoxItem { Tag: "", Content: string label } &&
                label.StartsWith($"{Choice(combo, tag).Content} · ", StringComparison.Ordinal);
            static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
                new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

            mode.SelectedItem = Choice(mode, "always");
            await Until(() => Prompt() is { IsLoaded: true });
            var prompt = Prompt()!;
            var options = (StackPanel)((ScrollViewer)((StackPanel)prompt.Content).Children[0]).Content;
            var english = options.Children.OfType<Button>().Single(button => Equals(button.Content, "English"));
            var batch = wire.NextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(english).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => wire.NextWrite == null);
            // Mirror OnNavigatedFrom: invalidate the visit, then dismiss the still-saving prompt.
            var visit = typeof(SettingsPage).GetField("_settingsVisit", instance)!;
            visit.SetValue(page, (long)visit.GetValue(page)! + 1);
            prompt.Hide();
            await Until(() => Prompt() == null);
            wire.BatchedWrites = false;
            var returning = wire.NextEffectiveRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = Read();
            if (!page.ViewModel.SubtitleSelectionBusy || wire.NextEffectiveRead == null || reload.IsCompleted)
                throw new InvalidOperationException("Dismissing the prompt let the section read race the Always on save.");
            batch.SetResult(Reply("{}"));
            await Until(() => wire.NextEffectiveRead == null);
            if (page.ViewModel.SubtitleSelectionBusy || page.ViewModel.SubtitleMode != "always" || page.ViewModel.SubtitleLanguage != "en")
                throw new InvalidOperationException("The section read started before the prompt save was applied.");
            returning.SetResult(Reply("""
                {"items":[{"key":"playback.subtitle_language","value":"en","source":"profile"},
                    {"key":"playback.subtitle_mode","value":"always","source":"profile"}]}
                """));
            await reload;
            if (!mode.IsEnabled || page.ViewModel.SubtitleMode != "always" || page.ViewModel.SubtitleLanguage != "en")
                throw new InvalidOperationException("Returning to Subtitles lost the prompted selection.");
            await Read();

            mode.SelectedItem = Choice(mode, "off");
            await Until(() => mode.IsEnabled && page.ViewModel.SubtitleMode == "off");
            var api = (SettingsApi)fixture.GetService(typeof(SettingsApi))!;
            LibraryCardViewModel Card(ContractEffectiveSettingEntry? entry) => new(
                new() { Id = 7, Name = "Movies", Type = "movie" }, null, api, true, (_, _) => { }, _ => { }, _ => { },
                subtitleCapabilities: new() { ApiVersion = 1, Revision = 40, SupportsBatchedEffective = true },
                fallback: entry) { IsExpanded = true };
            var card = Card(new() { Source = "profile", SuggestedValues = [null!, "en-AU"] });
            page.ViewModel.LibraryCards.Add(card);
            page.SelectSettingsSection("Libraries");
            var cards = (Panel)page.FindName("LibraryCardsContainer");
            await Until(() => cards.Children.OfType<Border>().Any());
            var border = cards.Children.OfType<Border>().Single();
            var editor = ((StackPanel)border.Child).Children.OfType<StackPanel>().Single();
            await Until(() => editor.IsLoaded);
            var rows = editor.Children.OfType<StackPanel>().ToArray();
            var libraryMode = rows[1].Children.OfType<ComboBox>().Single();
            var language = rows[2].Children.OfType<ComboBox>().Single();
            var libraryFallback = rows[3].Children.OfType<ComboBox>().Single();
            var forced = rows[4].Children.OfType<ComboBox>().Single();
            var note = rows[2].Children.OfType<TextBlock>().Last();
            if (!Inherits(libraryMode, "off") || language.IsEnabled || libraryFallback.IsEnabled ||
                !Equals(Choice(libraryFallback, "en-AU").Content, "English (en-AU)"))
                throw new InvalidOperationException("The library did not start with subtitles off and distinct suggestions.");

            page.SelectSettingsSection("Subtitles");
            mode.SelectedItem = Choice(mode, "auto");
            await Until(() => mode.IsEnabled && page.ViewModel.SubtitleMode == "auto");
            var preferred = (ComboBox)page.FindName("SubtitleLanguageComboBox");
            var put = wire.NextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            preferred.SelectedItem = Choice(preferred, "en");
            await Until(() => wire.NextWrite == null);
            var get = wire.NextEffectiveRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextFallbackRead = Reply("""{"items":[{"key":"playback.subtitle_fallback_language","value":"und","source":"profile"}]}""");
            var refresh = Read();
            if (wire.NextEffectiveRead == null || refresh.IsCompleted)
                throw new InvalidOperationException("The section read raced a pending subtitle PUT.");
            put.SetResult(Reply("{}"));
            await Until(() => wire.NextEffectiveRead == null);
            get.SetResult(Reply("""
                {"items":[{"key":"playback.subtitle_language","value":"en","source":"profile","suggested_values":null},
                    {"key":"playback.subtitle_mode","value":"auto"},{"key":"playback.show_forced_subtitles","value":true}]}
                """));
            await refresh;
            if (!fallback.IsEnabled || page.ViewModel.SubtitleLanguage != "en")
                throw new InvalidOperationException("A refresh lost the saved profile language.");
            if (row.Visibility != Visibility.Visible || page.ViewModel.SubtitleFallbackLanguage != "und" ||
                !libraryFallback.IsEnabled || !card.IsAllDefaults)
                throw new InvalidOperationException("An undetermined fallback blocked profile or inherited library edits.");
            fallback.SelectedItem = Choice(fallback, "fr");
            await Until(() => fallback.IsEnabled && page.ViewModel.SubtitleFallbackLanguage == "fr");
            var toggle = (ToggleSwitch)page.FindName("ForcedSubtitlesToggle");
            toggle.IsOn = false;
            await Until(() => toggle.IsEnabled && !page.ViewModel.ShowForcedSubtitles);
            writes = wire.Writes;
            page.SelectSettingsSection("Libraries");
            await Until(() => editor.IsLoaded);
            if (!Inherits(libraryMode, "auto") || !Inherits(language, "en") || !Inherits(libraryFallback, "fr") ||
                !Inherits(forced, "off") || !language.IsEnabled || !libraryFallback.IsEnabled || note.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Opening Libraries showed stale profile subtitle choices.");
            await Read();
            if (!Inherits(language, "none") || !Inherits(libraryFallback, "none") || !Inherits(forced, "on") ||
                !language.IsEnabled || libraryFallback.IsEnabled || note.Visibility != Visibility.Visible ||
                !card.IsExpanded || !card.IsAllDefaults || wire.Writes != writes)
                throw new InvalidOperationException("Profile reload did not refresh the existing card without editing it.");

            page.SelectSettingsSection("Subtitles");
            var rejected = wire.NextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            toggle.IsOn = false;
            await Until(() => wire.NextWrite == null);
            if (!Inherits(forced, "on")) throw new InvalidOperationException("The library inherited an unconfirmed edit.");
            rejected.SetResult(Reply("{}", HttpStatusCode.UnprocessableEntity));
            await Until(() => toggle.IsEnabled);
            page.SelectSettingsSection("Libraries");
            if (!toggle.IsOn || !Inherits(forced, "on")) throw new InvalidOperationException("Rejected forced subtitles were retained.");
            Program.Log("PASS: retained library labels and availability follow saved profile choices, reloads and refusals.");

            writes = wire.Writes;
            var patch = wire.NextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            language.SelectedItem = Choice(language, "en");
            await Until(() => wire.NextWrite == null);
            libraryMode.SelectedItem = Choice(libraryMode, "always");
            patch.SetResult(Reply("{}", HttpStatusCode.UnprocessableEntity));
            await Until(() => Prompt() is { IsLoaded: true });
            Prompt()!.Hide();
            await Until(() => Prompt() == null && libraryMode.IsEnabled);
            if (wire.Writes != writes + 1 || !card.IsAllDefaults)
                throw new InvalidOperationException("Always on trusted a rejected language edit.");

            var forcedWrites = 0;
            api.LocalProfileSettingChanged += key => { if (key == SubtitleSelectionSettings.ForcedKey) forcedWrites++; };
            var pending = wire.NextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            card.ForcedSubtitles = "on";
            await Until(() => wire.NextWrite == null);
            card.SubtitleFallbackLanguage = "es";
            wire.Revision = 39;
            var reads = wire.FallbackReads;
            await Read();
            if (row.Visibility != Visibility.Collapsed || wire.FallbackReads != reads || reads == 0)
                throw new InvalidOperationException("Fallback capability gate did not follow the server revision.");
            if (card.FallbackAvailable || rows[3].Visibility != Visibility.Collapsed || libraryFallback.IsEnabled)
                throw new InvalidOperationException("The retained library still offers unsupported fallback edits.");
            writes = wire.Writes;
            pending.SetResult(Reply("{}"));
            card.ForcedSubtitles = "";
            await Until(() => forcedWrites == 2);
            if (wire.Writes != writes + 1 || wire.FallbackReads != reads)
                throw new InvalidOperationException("A queued fallback edit survived a capability downgrade.");
            Program.Log("PASS: revision 39 hides fallback without sending the key.");

            wire.Revision = 40;
            var upgrade = wire.NextLibraryRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var upgraded = Read();
            await Until(() => wire.NextLibraryRead == null);
            upgrade.SetResult(Reply("""
                {"items":[{"context_id":"7","settings":[{"key":"playback.subtitle_fallback_language","value":"pt-BR","source":"profile_library"}]}]}
                """));
            await upgraded;
            if (!card.FallbackAvailable || rows[3].Visibility != Visibility.Visible || libraryFallback.SelectedItem is not ComboBoxItem { Tag: "pt-BR" })
                throw new InvalidOperationException("The retained library did not resolve newly supported fallback choices.");

            var unavailable = Card(null);
            if (unavailable.IsAllDefaults || !unavailable.HasCustomOverrides)
                throw new InvalidOperationException("An unavailable fallback was reported as profile defaults.");
            var lost = wire.NextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var readback = wire.NextLibraryRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            card.SubtitleFallbackLanguage = "fr";
            lost.SetResult(Reply("{}", HttpStatusCode.InternalServerError));
            await Until(() => wire.NextLibraryRead == null);
            var replacement = Card(null); // Legacy preferences succeeded, optional resolution failed.
            if (replacement.IsAllDefaults || replacement.FallbackAvailable)
                throw new InvalidOperationException("A legacy load claimed to confirm an unavailable fallback.");
            readback.SetResult(Reply("""
                {"items":[{"context_id":"7","settings":[{"key":"playback.subtitle_fallback_language","value":"es","source":"profile_library"}]}]}
                """));
            await Until(() => replacement.FallbackAvailable && replacement.SubtitleFallbackLanguage == "es");
            Program.Log("PASS: library fallback support returns and partial reloads preserve outstanding readback.");
        }
        finally
        {
            try
            {
                if (page != null)
                {
                    parent.Children.Remove(page);
                    await Until(() => !page.IsLoaded);
                    await Task.Delay(100);
                }
            }
            finally { services.SetValue(null, previous); }
        }
    }

    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        parent.RequestedTheme = ElementTheme.Dark;
        if (Environment.GetEnvironmentVariable("SILO_NATIVE_VISUAL_CASE") == "settings-entry")
        {
            var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previous = (IServiceProvider)servicesField.GetValue(null)!;
            using var wire = new SlowRequests();
            using var settingsHttp = new HttpClient(wire);
            var client = new SiloApiClient(settingsHttp); client.SetBaseUrl("https://fixture.invalid");
            using var fixtureServices = new Services(previous, new RequestsApi(client));
            servicesField.SetValue(null, fixtureServices);
            SettingsPage? page = null;
            Frame? frame = null;
            try
            {
                page = new SettingsPage { Width = 900, Height = 700 };
                parent.Children.Add(page); await Task.Delay(80);
                if (((FrameworkElement)page.FindName("SettingsLayoutGrid")).Visibility != Visibility.Collapsed ||
                    ((FrameworkElement)page.FindName("SettingsOverviewPanel")).Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Settings must present its overview before any asynchronous data load, rather than flash the raw detail list.");
                parent.Children.Remove(page);
                Program.Log("PASS: Settings starts with its intended overview before network initialization.");
                parent.Children.Add(page);
                await SiloCastSettingsFixture.RunAsync(page);
                parent.Children.Remove(page); await Task.Delay(60);
                foreach (var width in new[] { 600, 1080, 1920, 3440, 3840 })
                {
                    window.AppWindow.ResizeClient(new(width, 800));
                    wire.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var prior = wire.Reads;
                    frame = new Frame { Width = width, Height = 800 };
                    parent.Children.Add(frame);
                    if (!frame.Navigate(typeof(SettingsPage))) throw new InvalidOperationException("Settings route failed.");
                    await Until(() => wire.Reads > prior);
                    page = (SettingsPage)frame.Content;
                    if (width >= 1024 && page.ActiveSettingsSection != "Playback" || width < 1024 && ((FrameworkElement)page.FindName("SettingsOverviewPanel")).Visibility != Visibility.Visible)
                        throw new InvalidOperationException("Wide settings must default to Playback and narrow settings to the grouped index.");
                    VerifyGrouping(page);
                    page.SetShellSidebarHosted(true);
                    if (((FrameworkElement)page.FindName("SettingsNavigationScroller")).Visibility != Visibility.Collapsed || ((Grid)page.FindName("SettingsLayoutGrid")).ColumnDefinitions[0].Width.Value != 0)
                        throw new InvalidOperationException("Shell hosted Settings retained the nested navigation rail.");
                    if (width >= 1024 && (((FrameworkElement)page.FindName("SettingsHeaderGrid")).Visibility != Visibility.Collapsed || ((FrameworkElement)page.FindName("SettingsBackButton")).Visibility != Visibility.Collapsed || ((Grid)page.FindName("SettingsLayoutGrid")).BorderThickness != new Thickness(0) || ((Grid)page.FindName("SettingsLayoutGrid")).Margin.Top != 0))
                        throw new InvalidOperationException("Hosted desktop settings retained the duplicated header, back button, or outer card.");
                    page.SelectSettingsSection("TitlePages");
                    if (((FrameworkElement)page.FindName("TitlePagesPanel")).Visibility != Visibility.Visible || page.ActiveSettingsSection != "TitlePages")
                        throw new InvalidOperationException("Title Pages sidebar route did not open.");
                    page.SetShellSidebarHosted(false);
                    typeof(SettingsPage).GetMethod("ShowSettingsDetail", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(page, [page.FindName("SubtitlesTab")]);
                    wire.Pending.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("{\"requests_enabled\":true}", System.Text.Encoding.UTF8, "application/json") });
                    await Task.Delay(200);
                    if (((FrameworkElement)page.FindName("SubtitlesPanel")).Visibility != Visibility.Visible ||
                        ((FrameworkElement)page.FindName("SettingsOverviewPanel")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Late settings load reset the user's selected tab.");
                    if (((ComboBox)page.FindName("SubtitleModeComboBox")).SelectedItem is not ComboBoxItem { Tag: "auto" } || !page.ViewModel.ShowForcedSubtitles)
                        throw new InvalidOperationException("Resolved subtitle defaults must show Auto and enabled forced subtitles when profile DTO omits legacy fields.");
                    page.SetShellSidebarHosted(width >= 1024);
                    await CaptureSettings(frame, $"settings-language-{width}.png");
                    page.SelectSettingsSection("TitlePages");
                    await Task.Delay(100);
                    await CaptureSettings(frame, $"settings-title-pages-{width}.png");
                    Program.Log($"PASS: settings grouping, hosted shell, default/slow-load navigation at {width}px; native PNGs captured.");
                    parent.Children.Remove(frame); frame.Content = null; frame = null; page = null;
                    await Task.Delay(60); // Deliver Unloaded while fixture services are still alive.
                }
                return;
            }
            finally
            {
                wire.Pending?.TrySetCanceled();
                if (frame is not null) { parent.Children.Remove(frame); frame.Content = null; }
                if (page is not null) parent.Children.Remove(page);
                await Task.Delay(100);
                servicesField.SetValue(null, previous);
            }
        }
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "toggle-settings"));
        // These app-missing states otherwise come from the system theme. A
        // light system accent can supply a white thumb under the app's light
        // primary track. Simulate that only for keys the app does not own.
        var appTheme = Application.Current.Resources.MergedDictionaries.Last();
        foreach (var key in new[] { "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed" })
            if (!appTheme.Keys.Any(entry => Equals(entry, key))) Application.Current.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.White);
        using var http = new HttpClient();
        var theme = new ThemeService(settings, new SettingsApi(new SiloApiClient(http)));
        theme.ApplySavedTheme();
        Program.Log("Default colors primary=" + ((SolidColorBrush)Application.Current.Resources["AccentBrush"]).Color + "; foreground=" + ((SolidColorBrush)Application.Current.Resources["AccentForegroundBrush"]).Color);
        foreach (var key in new[] { "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed" })
            Program.Log(key + "=" + (Application.Current.Resources[key] is SolidColorBrush brush ? brush.Color.ToString() : "missing"));
        var toggle = new ToggleSwitch { IsOn = true };
        parent.Children.Add(toggle); await Task.Delay(100); toggle.UpdateLayout();
        foreach (var state in new[] { "Normal", "PointerOver", "Pressed", "Normal" })
        {
            if (!VisualStateManager.GoToState(toggle, state, false)) throw new InvalidOperationException("Toggle visual state missing: " + state);
            await Task.Delay(600);
            var knob = Find(toggle, "SwitchKnobOn") as Border ?? throw new InvalidOperationException("Enabled thumb missing.");
            var track = Find(toggle, "SwitchKnobBounds") as Microsoft.UI.Xaml.Shapes.Rectangle;
            Program.Log($"Toggle {state}: thumb={((SolidColorBrush)knob.Background).Color}, track={((SolidColorBrush)track!.Fill).Color}, opacity={knob.Opacity}");
            var raster = new RenderTargetBitmap(); await raster.RenderAsync(toggle);
            var pixels = (await raster.GetPixelsAsync()).ToArray();
            var file = await (await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory))).CreateFileAsync("toggle-" + state + ".png", CreationCollisionOption.ReplaceExisting);
            using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)raster.PixelWidth, (uint)raster.PixelHeight, 96, 96, pixels); await encoder.FlushAsync();
            }
            var location = knob.TransformToVisual(toggle).TransformPoint(new(0, 0));
            Program.Log($"Thumb actual={knob.ActualWidth}x{knob.ActualHeight} at {location.X},{location.Y}; raster={raster.PixelWidth}x{raster.PixelHeight}");
            var center = ((int)(location.Y + knob.ActualHeight / 2) * raster.PixelWidth + (int)(location.X + knob.ActualWidth / 2)) * 4;
            if (center < 0 || center + 3 >= pixels.Length || pixels[center] > 64 || pixels[center + 1] > 64 || pixels[center + 2] > 64 || pixels[center + 3] < 240)
                throw new InvalidOperationException($"Enabled thumb has no contrasting pixels in {state} despite its brush and opacity.");
            if (knob.Background is not SolidColorBrush fill || track?.Fill is not SolidColorBrush rail ||
                fill.Color == rail.Color || knob.Opacity < .9)
                throw new InvalidOperationException($"Enabled toggle thumb is invisible in {state}.");
        }
        parent.Children.Remove(toggle);
        Program.Log("PASS: enabled toggle thumb remains visible in normal, hover and pressed states.");
    }
    private static async Task CaptureSettings(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        var raster = new RenderTargetBitmap(); await raster.RenderAsync(element);
        if (raster.PixelWidth == 0 || raster.PixelHeight == 0) throw new InvalidOperationException("Settings capture has no pixels.");
        var pixels = (await raster.GetPixelsAsync()).ToArray();
        var file = await (await StorageFolder.GetFolderFromPathAsync(Program.ResultDirectory)).CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)raster.PixelWidth, (uint)raster.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private static void VerifyGrouping(SettingsPage page)
    {
        static bool Within(FrameworkElement child, FrameworkElement target)
        {
            if (ReferenceEquals(child, target)) return true;
            return target switch
            {
                Panel panel => panel.Children.OfType<FrameworkElement>().Any(element => Within(child, element)),
                Border border when border.Child is FrameworkElement element => Within(child, element),
                ContentControl content when content.Content is FrameworkElement element => Within(child, element),
                _ => false,
            };
        }
        foreach (var (control, panel) in new[] { ("TitleArtSettingsGroup", "TitlePagesPanel"), ("SpokenLanguageComboBox", "SubtitlesPanel"), ("MetadataLanguageComboBox", "SubtitlesPanel"), ("NextUpModeComboBox", "HomeScreenPanel"), ("CardOverlaysPanel", "InterfacePanel") })
            if (!Within((FrameworkElement)page.FindName(control), (FrameworkElement)page.FindName(panel)))
                throw new InvalidOperationException(control + " is not grouped under " + panel);
        if (!page.SidebarEntries.Any(entry => entry.Section == "TitlePages") || page.SidebarEntries.Any(entry => entry.Section == "CardOverlays"))
            throw new InvalidOperationException("Settings shell entries retained the old appearance routes.");
    }

    private sealed class Services : IServiceProvider, IDisposable
    {
        private readonly IServiceProvider _fallback;
        private readonly HttpClient _http;
        private readonly Dictionary<Type, object> _services;
        public Services(IServiceProvider fallback, RequestsApi requests, SettingsDataHandler? handler = null, AuthService? auth = null)
        {
            _fallback = fallback;
            _http = new HttpClient(handler ?? new SettingsDataHandler());
            var apiClient = new SiloApiClient(_http); apiClient.SetBaseUrl("https://settings-visual-fixture.invalid");
            auth ??= (AuthService)fallback.GetService(typeof(AuthService))!;
            apiClient.SetProfile(auth.SelectedProfileId);
            var local = (SettingsService)fallback.GetService(typeof(SettingsService))!;
            var api = new SettingsApi(apiClient); var catalog = new CatalogApi(apiClient); var authApi = new AuthApi(apiClient);
            var theme = new ThemeService(local, api); var accessibility = new AccessibilityService(local, theme);
            var history = new HistoryImportApi(apiClient); var providers = new WatchProvidersApi(apiClient);
            _services = new()
            {
                [typeof(SiloApiClient)] = apiClient, [typeof(SettingsApi)] = api, [typeof(CatalogApi)] = catalog,
                [typeof(AuthService)] = auth, [typeof(AuthApi)] = authApi, [typeof(RequestsApi)] = requests, [typeof(ThemeService)] = theme,
                [typeof(AccessibilityService)] = accessibility,
                [typeof(SettingsViewModel)] = new SettingsViewModel(api, catalog, authApi, history, providers, auth, theme, local, accessibility),
                [typeof(CardOverlayService)] = new CardOverlayService(api), [typeof(UICustomizationService)] = new UICustomizationService(api),
            };
        }
        public object? GetService(Type type) => _services.GetValueOrDefault(type) ?? _fallback.GetService(type);
        public void Dispose() => _http.Dispose();
    }
    private sealed class SettingsDataHandler : HttpMessageHandler
    {
        internal int Revision = 17, Writes, FallbackReads;
        internal bool BatchedWrites;
        internal HttpResponseMessage? NextFallbackRead;
        internal TaskCompletionSource<HttpResponseMessage>? NextWrite, NextEffectiveRead, NextLibraryRead;
        private readonly HttpMessageInvoker _fallback = new((HttpMessageHandler)Activator.CreateInstance(typeof(AccountCoverageNativeFixture).GetNestedType("Wire", BindingFlags.NonPublic)!, nonPublic: true)!);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Put || request.Method == HttpMethod.Delete || request.Method == HttpMethod.Patch)
            {
                Interlocked.Increment(ref Writes);
                if (Interlocked.Exchange(ref NextWrite, null) is { } write) return write.Task.WaitAsync(ct);
            }
            if (request.RequestUri!.AbsolutePath == "/api/v2/settings/values/effective")
            {
                if (request.Method == HttpMethod.Post)
                {
                    Interlocked.Increment(ref FallbackReads);
                    if (Interlocked.Exchange(ref NextLibraryRead, null) is { } library) return library.Task.WaitAsync(ct);
                }
                else if (request.RequestUri.Query.Contains("subtitle_fallback_language"))
                {
                    Interlocked.Increment(ref FallbackReads);
                    if (Interlocked.Exchange(ref NextFallbackRead, null) is { } fallback) return Task.FromResult(fallback);
                }
                else if (request.RequestUri.Query.Contains("playback.subtitle_language") &&
                    Interlocked.Exchange(ref NextEffectiveRead, null) is { } effective) return effective.Task.WaitAsync(ct);
            }
            if (request.RequestUri.AbsolutePath == "/api/v2/settings/contract/capabilities")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { api_version = 1, manifest_revision = Revision, supports_batched_effective = true, supports_batched_writes = BatchedWrites, supports_idempotent_writes = true, supports_device_rename = true, client_families = new[] { "desktop", "web" } })) });
            return _fallback.SendAsync(request, ct);
        }
        protected override void Dispose(bool disposing) { if (disposing) _fallback.Dispose(); base.Dispose(disposing); }
    }
    private sealed class SlowRequests : HttpMessageHandler
    {
        public TaskCompletionSource<HttpResponseMessage>? Pending;
        public int Reads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Interlocked.Increment(ref Reads); return Pending!.Task.WaitAsync(ct); }
    }
    private static async Task Until(Func<bool> condition)
    { for (var i = 0; i < 200; i++) { if (condition()) return; await Task.Delay(20); } throw new TimeoutException("Settings loading fixture timed out."); }
    private static DependencyObject? Find(DependencyObject root, string name)
    {
        if (root is FrameworkElement element && element.Name == name) return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (Find(VisualTreeHelper.GetChild(root, index), name) is { } found) return found;
        return null;
    }
}
