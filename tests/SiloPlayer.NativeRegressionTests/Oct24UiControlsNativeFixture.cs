using System.Net;
using System.Reflection;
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
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.WatchProviders;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;

internal static class Oct24UiControlsNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = (IServiceProvider)slot.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://oct24-ui.fixture.invalid");
        var authApi = new AuthApi(client); var settings = new SettingsApi(client); var catalog = new CatalogApi(client);
        using var auth = new AuthService(client, authApi);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "admin" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Primary", IsPrimary = true });
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "oct24-ui-settings"));
        var theme = new ThemeService(local, settings); var accessibility = new AccessibilityService(local, theme);
        var history = new HistoryImportApi(client); var providers = new WatchProvidersApi(client);
        var vm = new SettingsViewModel(settings, catalog, authApi, history, providers, auth, theme, local, accessibility);
        var collections = new CollectionsApi(client); var collectionsVm = new CollectionsViewModel(collections, catalog, authApi, client);
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authApi).AddSingleton(settings)
            .AddSingleton(catalog).AddSingleton(history).AddSingleton(providers).AddSingleton(local).AddSingleton(theme).AddSingleton(accessibility)
            .AddSingleton(vm).AddSingleton(collections).AddSingleton(collectionsVm).AddSingleton(new PeopleApi(client))
            .AddSingleton(new NavigationService()).AddSingleton(new RequestsApi(client)).AddSingleton(new RecommendationsApi(client))
            .AddSingleton(new MediaMaintenanceApi(client)).AddSingleton(new CardOverlayService(settings)).AddSingleton(new UICustomizationService(settings))
            .AddSingleton(new ToastService()).AddTransient<ActivateDeviceViewModel>()
            .AddSingleton(http).AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "profile-pictures"))).BuildServiceProvider();
        slot.SetValue(null, new Services(services, previous));
        var attached = new List<FrameworkElement>();
        try
        {
            var only = Environment.GetEnvironmentVariable("SILO_OCT24_UI_CASE");
            if (string.IsNullOrWhiteSpace(only)) only = null;
            if (only is not (null or "connect-apps" or "home-preview")) throw new ArgumentException("Unknown Oct24 UI native case.");
            if (only == null)
            {
                await QueryEditor(parent, attached);
                await KeywordRule(parent, attached);
                await Metadata(parent, wire);
                await History(parent);
                await CollectionGrid(parent, collectionsVm, catalog, wire, attached);
            }
            if (only is null or "home-preview") await HomeResetPreview(parent, attached);
            if (only is null or "connect-apps") await ConnectApps(parent, wire, attached);
            if (wire.UnexpectedWrites != 0) throw new InvalidOperationException("UI fixture attempted an unexpected mutation.");
            Program.Log(only == null ? "PASS Oct24 actual native rules, metadata save, history presentation, complete collection grid, Home reset preview, Connect Apps/provider controls." : "PASS Oct24 native UI case: " + only);
        }
        finally
        {
            wire.Release?.TrySetResult();
            foreach (var element in attached) parent.Children.Remove(element);
            slot.SetValue(null, previous);
        }
    }

    private static async Task QueryEditor(StackPanel parent, List<FrameworkElement> attached)
    {
        foreach (var capable in new[] { false, true })
        {
            var editor = new QueryRulesEditor { Width = 780, CapabilitiesLoader = _ => Task.FromResult(new QueryEditorCapabilities(true, new HashSet<string>(), capable)) };
            editor.ConfigureCatalogScope("episode");
            var query = new QueryDefinition { MediaScope = "episode", Groups = [new() { Rules = [new() { Field = "title", Op = "contains", Value = "Pilot" },
                new() { Field = "future_rule", Op = "future_op", Value = false }] }] };
            var original = JsonSerializer.Serialize(query);
            editor.Load(query); parent.Children.Add(editor); attached.Add(editor); await Task.Delay(100); editor.UpdateLayout();
            var choices = All<ComboBox>(editor).Where(c => AutomationProperties.GetAutomationId(c) == "Rule field").ToArray();
            Check(choices.Length == 1, "An unknown saved rule was offered as an editable rule.");
            var values = choices[0].Items.OfType<ComboBoxItem>().ToArray();
            Check(values.Any(i => Equals(i.Tag, "show_title")) == capable, "Show title capability gate differs in actual episode rule field menu.");
            Check(values.Any(i => Equals(i.Tag, "title") && Equals(i.Content, "Episode title")), "Episode Title label missing.");
            Check(JsonSerializer.Serialize(query) == original, "Loading capability choices rewrote a saved unknown rule.");
            await MediaParityNativeFixture.CaptureAsync(editor, $"oct24-query-episode-{capable}.png");
            parent.Children.Remove(editor); attached.Remove(editor);
        }
    }

    private static async Task KeywordRule(StackPanel parent, List<FrameworkElement> attached)
    {
        foreach (var (capable, width, smartCollection) in new[] { (true, 780, false), (true, 420, false), (true, 780, true), (false, 780, false) })
        {
            var name = $"{(smartCollection ? "collection" : "catalog")}-{width}-{(capable ? "offered" : "older-server")}";
            var editor = new QueryRulesEditor { Width = width, CollectionPresentation = smartCollection,
                CapabilitiesLoader = _ => Task.FromResult(new QueryEditorCapabilities(true, new HashSet<string>(), KeywordRules: capable)) };
            editor.ConfigureCatalogScope("movie");
            var query = new QueryDefinition { MediaScope = "movie", Groups = [new() { Rules = [new() { Field = "title", Op = "contains", Value = "Pilot" },
                new() { Field = "keyword", Op = "is", Value = "christmas" }, new() { Field = "keyword", Op = "is_not", Value = "kids" }] }] };
            editor.Load(query); parent.Children.Add(editor); attached.Add(editor); await Task.Delay(150); editor.UpdateLayout();
            ComboBox[] Choices(string id) => All<ComboBox>(editor).Where(c => AutomationProperties.GetAutomationId(c) == id).ToArray();
            string?[] Names(ComboBox choice) => choice.Items.OfType<ComboBoxItem>().Select(i => i.Tag as string).Where(tag => tag != null).ToArray();
            var fields = Choices("Rule field");
            Check(fields.Length == 3, "A saved keyword rule was not drawn as an editable rule.");
            var names = Names(fields[0]);
            var at = Array.IndexOf(names, "keyword");
            Check(capable ? at > 0 && names[at - 1] == "content_rating" && names[at + 1] == "original_language" : at < 0,
                "Keyword's place in the field list does not follow the server's keyword_rules.");
            foreach (var saved in fields.Skip(1))
                Check(saved.SelectedItem is ComboBoxItem { Tag: "keyword", Content: "Keyword" }, "A saved keyword rule lost its field.");
            foreach (var choice in Choices("Rule operator").Skip(1))
            {
                var operators = choice.Items.Cast<object>().Select(item => item.GetType().GetProperty("Value")!.GetValue(item) as string).ToArray();
                Check(operators.SequenceEqual(new[] { "is", "is_not" }), "Keyword operators differ: " + string.Join(",", operators));
            }
            var values = All<TextBox>(editor).Where(box => AutomationProperties.GetAutomationId(box) == "Rule value").ToArray();
            Check(values.Length == 3 && values[1].Text == "christmas" && values[2].Text == "kids", "Saved keyword values are not shown as free text.");
            await MediaParityNativeFixture.CaptureAsync(editor, $"oct24-query-keyword-{name}.png");
            if (capable && width == 780 && !smartCollection)
            {
                fields[1].IsDropDownOpen = true; await Task.Delay(600);
                DependencyObject list = (ComboBoxItem)fields[1].SelectedItem;
                while (list is not FrameworkElement { Name: "PopupBorder" }) list = VisualTreeHelper.GetParent(list) ?? throw new InvalidOperationException("The field list did not open.");
                await MediaParityNativeFixture.CaptureAsync((FrameworkElement)list, "oct24-query-keyword-field-list.png");
                fields[1].IsDropDownOpen = false; await Task.Delay(100);
            }
            values[1].Text = "holiday"; await Task.Delay(60);
            Check(Equals(query.Groups[0].Rules[1].Value, "holiday"), "Editing a keyword value did not reach the query.");
            Click(All<Button>(editor).Where(button => AutomationProperties.GetName(button) == "Remove rule").ElementAt(2));
            await Task.Delay(100);
            Check(query.Groups[0].Rules.Count == 2 && query.Groups[0].Rules.All(rule => rule.Op != "is_not"), "A keyword rule could not be removed.");
            parent.Children.Remove(editor); attached.Remove(editor);
        }
    }

    private static async Task Metadata(StackPanel parent, Wire wire)
    {
        var dialog = new EditMetadataDialog(new MediaItemDetail { ContentId = "metadata", Type = "series", Title = "Original", ShowStatus = "Continuing" }) { XamlRoot = parent.XamlRoot };
        Check(!((Dictionary<string, ComboBox>)Read(dialog, "_choiceInputs")!).ContainsKey("status"), "Metadata dialog still edits the match status using lifecycle values.");
        var showing = dialog.ShowAsync();
        try
        {
            await Until(() => All<Button>(dialog).Any(b => Equals(b.Content, "Save Changes")));
            ((Dictionary<string, TextBox>)Read(dialog, "_textInputs")!)["title"].Text = "Corrected";
            await MediaParityNativeFixture.CaptureAsync((FrameworkElement)dialog.Content, "oct24-metadata-title.png");
            Click(All<Button>(dialog).First(b => Equals(b.Content, "Save Changes")));
            await Until(() => wire.MetadataPatch.HasValue);
            var patch = wire.MetadataPatch!.Value;
            Check(patch.GetProperty("title").GetString() == "Corrected" && !patch.TryGetProperty("status", out _), "Actual metadata save submitted lifecycle status.");
            Check(patch.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "locked_fields", "title" }), "Metadata save sent unchanged fields.");
        }
        finally { dialog.Hide(); await showing; }
    }

    private static async Task History(StackPanel parent)
    {
        var dialog = new PlayHistoryDialog("episode") { XamlRoot = parent.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await Until(() => ((StackPanel)Read(dialog, "_rows")!).Children.Count == 2);
            var texts = All<TextBlock>((DependencyObject)dialog.Content).Select(t => t.Text).ToArray();
            Check(texts.Any(t => t.Contains("Show\nS02E04 · Pilot")), "Actual play history omitted series and episode identity.");
            Check(texts.Any(t => t.Contains("0 seconds") && !t.Contains("estimated")), "Measured zero watch time became ending position.");
            Check(texts.Any(t => t.Contains("60 seconds (estimated)")), "Legacy resumed history did not cap ending position to session duration.");
            await MediaParityNativeFixture.CaptureAsync((FrameworkElement)dialog.Content, "oct24-history.png");
            var scroll = (ScrollViewer)dialog.Content;
            foreach (var info in All<TextBlock>(scroll).Where(t => t.Text.Contains("seconds")))
            {
                var point = info.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point());
                Check(point.X >= 0 && point.X + info.ActualWidth <= scroll.ActualWidth + 1,
                    $"Watch-time column is clipped by the actual history dialog: x={point.X}, width={info.ActualWidth}, viewport={scroll.ActualWidth}.");
            }
        }
        finally { dialog.Hide(); await showing; }
    }

    private static async Task CollectionGrid(StackPanel parent, CollectionsViewModel vm, CatalogApi catalog, Wire wire, List<FrameworkElement> attached)
    {
        var page = new CollectionsPage { Width = 1200, Height = 900 }; parent.Children.Add(page); attached.Add(page);
        await vm.LoadCollectionsCommand.ExecuteAsync(null);
        await Until(() => Cards(page) == 35);
        Click(All<Button>(page).First(b => AutomationProperties.GetName(b) == "Load more server collections"));
        await Until(() => Cards(page) == 40);
        Click(All<Button>(page).First(b => AutomationProperties.GetName(b) == "Load more server collections"));
        await Until(() => Cards(page) == 45);
        wire.ExtraCollections = 1; catalog.InvalidateLibraryCache();
        await Until(() => Cards(page) == 47);
        await MediaParityNativeFixture.CaptureAsync((FrameworkElement)page.FindName("CollectionsWallPanel"), "oct24-collections-full-grid.png");
        parent.Children.Remove(page); attached.Remove(page);
        await Task.Delay(60); var reads = wire.AggregateReads;
        wire.ExtraCollections = 2; catalog.InvalidateLibraryCache(); await Task.Delay(100);
        Check(wire.AggregateReads == reads, "An unloaded collection page continued refreshing after library invalidation.");
        static int Cards(DependencyObject page) => All<Button>(page).Count(b => AutomationProperties.GetName(b).StartsWith("Open collection ", StringComparison.Ordinal));
    }

    private static async Task ConnectApps(StackPanel parent, Wire wire, List<FrameworkElement> attached)
    {
        var page = new SettingsPage();
        var host = (StackPanel)page.FindName("ConnectAppsContentHost");
        ((StackPanel)page.FindName("ConnectAppsPanel")).Children.Remove(host); parent.Children.Add(host); attached.Add(host); host.Width = 850;
        foreach (var mode in new[] { "oauth", "credentials", "network", "disabled", "recovery", "password", "oauth-no-address" })
        {
            wire.SignInMode = mode;
            await (Task)Call(page, "LoadConnectAppsAsync")!;
            Click(All<Button>(host).Single(b => Equals(b.Content, "Silo app or website")));
            await Until(() => host.Children[0].Visibility == Visibility.Visible);
            Check(host.Children[0] is Button { Content: "Sign in a TV or app" }, "Connect Apps does not open device approval above the credentials.");
            var texts = string.Join("\n", All<TextBlock>(host).Select(t => t.Text));
            Check(mode is "password" or "credentials" ? texts.Contains("your password") : !texts.Contains("your password"), "Connect Apps advertised an unavailable password field.");
            if (mode == "credentials") Check(texts.Contains("directory-user"), "Directory sign-in lost its actual linked username.");
            if (mode == "oauth") Check(texts.Contains("/activate") && texts.Contains("Choose Fixture provider"), "OAuth instructions omitted provider button/TV approval.");
            if (mode == "oauth-no-address") Check(texts.Contains("public address"), "Missing OAuth native address was not explained.");
            if (mode == "network") Check(texts.Contains("Continue as"), "Network login instructions missing.");
            if (mode == "recovery") Check(texts.Contains("/login?local=1"), "Recovery login route missing when password form is disabled.");
            await MediaParityNativeFixture.CaptureAsync(host, "oct24-connect-apps-" + mode + ".png");
        }
        // The profile choices of a Jellyfin sign-in: the profile's picture, and its initial when the picture cannot be had.
        wire.SignInMode = "password"; wire.PictureProfiles = true;
        await (Task)Call(page, "LoadConnectAppsAsync")!;
        await Until(() => ProfilePictureProbe.Faces(host) is { Length: 2 } faces && ProfilePictureProbe.Opened(faces[0]));
        await Task.Delay(400);
        var choices = ProfilePictureProbe.Faces(host);
        Check(ProfilePictureProbe.Opened(choices[0]) && !ProfilePictureProbe.Opened(choices[1])
            && All<TextBlock>(host).Any(t => t.Text == "R") && All<Button>(host).Count(b => AutomationProperties.GetName(b) is "Primary" or "Robin") == 2,
            "Connect Apps profile buttons do not draw each profile's picture over its initial.");
        await MediaParityNativeFixture.CaptureAsync(host, "connect-apps-profile-pictures.png");
        // Signed-in sessions offers the same way in, beside Refresh.
        var cards = (StackPanel)page.FindName("SessionCardsContainer");
        ((StackPanel)page.FindName("SessionsPanel")).Children.Remove(cards); parent.Children.Add(cards); attached.Add(cards); cards.Width = 850;
        Call(page, "RebuildSessionCards");
        await Until(() => All<Button>(cards).Any(b => Equals(b.Content, "Sign in a TV or app") && b.Visibility == Visibility.Visible));
        await Task.Delay(200);
        Check(cards.Children[0] is StackPanel { Orientation: Orientation.Horizontal, Children.Count: 2 }, "Device approval is not beside Refresh.");
        await MediaParityNativeFixture.CaptureAsync(cards, "device-approval-entry-sessions.png");
        await ApprovalHistory(parent, (Button)host.Children[0], All<Button>(cards).Single(b => AutomationProperties.GetAutomationId(b) == "SignInDevice"));
        // Refresh must bypass a positive answer, even when a previous read is still out.
        ((StackPanel)page.FindName("SessionsPanel")).Visibility = Visibility.Visible;
        Button Refresh() => (Button)((StackPanel)cards.Children[0]).Children[0];
        Button Approval() => (Button)((StackPanel)cards.Children[0]).Children[1];
        Task CapabilityRead()
        {
            var capability = Read(page, "_deviceApproval")!;
            return (Task)capability.GetType().GetProperty("Read")!.GetValue(capability)!;
        }
        var reads = wire.CapabilityReads;
        var held = wire.HoldCapability = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(Refresh());
        await Until(() => wire.CapabilityReads > reads && Refresh().IsEnabled);
        Check(wire.CapabilityReads == reads + 1 && Approval().Visibility == Visibility.Collapsed, "Session rebuilds must share a pending capability read.");
        var oldButton = Approval();
        var oldRead = CapabilityRead();
        wire.HoldCapability = null; wire.CapabilityState = "disabled";
        Click(Refresh());
        await Until(() => wire.CapabilityReads > reads + 1 && Refresh().IsEnabled);
        await CapabilityRead();
        held.SetResult(); await oldRead; await Task.Yield();
        Check(oldButton.Visibility == Visibility.Collapsed && Approval().Visibility == Visibility.Collapsed, "An old positive capability survived Refresh.");
        wire.CapabilityState = "available";
        Click(Refresh());
        await Until(() => Approval().Visibility == Visibility.Visible && Refresh().IsEnabled);
        Call(page, "DeactivateLoginSessions"); Call(page, "DeactivateSiloSync");
        parent.Children.Remove(cards);
        host.Width = 420; await Task.Delay(200);
        await MediaParityNativeFixture.CaptureAsync(host, "connect-apps-profile-pictures-narrow.png");
        host.Width = 850; wire.PictureProfiles = false; wire.SignInMode = "oauth";
        var provider = new WatchProviderCardViewModel(new() { Key = "fixture", DisplayName = "Fixture provider" })
            { Connection = new() { Connected = true, Capabilities = new() { ExportUnwatched = true }, ExportUnwatchedEnabled = true }, SettingsExpanded = true };
        var card = (Border)Call(page, "BuildWatchProviderCard", provider)!;
        Check(!All<ToggleSwitch>(card).Any(toggle => Equals(toggle.Header, "Send unwatched changes")), "Obsolete destructive provider history control remains visible.");
        parent.Children.Add(card); attached.Add(card); await MediaParityNativeFixture.CaptureAsync(card, "oct24-provider-history-controls.png");
        // A late discovery reply cannot repaint this detached owner for another profile.
        wire.HoldProviders = true; wire.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = (Task)Call(page, "LoadConnectAppsAsync")!;
        await Until(() => wire.ProviderStarted);
        AppClient().SetProfile("retired"); wire.Release.SetResult(); await pending;
        Check(host.Children.Count == 0, "Late Connect Apps result displayed credentials from a retired profile.");
        wire.HoldProviders = false;
        var auth = SiloPlayer.App.Services.GetRequiredService<AuthService>();
        auth.SetCurrentUser(new() { Id = "viewer", Username = "Viewer", Role = "user" });
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Robin", IsPrimary = false });
        page = new SettingsPage();
        host = (StackPanel)page.FindName("ConnectAppsContentHost");
        ((StackPanel)page.FindName("ConnectAppsPanel")).Children.Remove(host); parent.Children.Add(host); attached.Add(host);
        Check(!page.SidebarEntries.Any(e => e.Section == "Sessions"), "The secondary profile should have only the Connect Apps route.");
        // A new visit starts without the previous capability. Credentials finish even with the read held.
        held = wire.HoldCapability = new(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.FailCapability = true;
        await ((Task)Call(page, "LoadConnectAppsAsync")!).WaitAsync(TimeSpan.FromSeconds(3));
        Check(host.Children[0].Visibility == Visibility.Collapsed && All<Button>(host).Any(b => Equals(b.Content, "Silo app or website")), "Slow capability blocked working credentials.");
        wire.HoldCapability = null; held.SetResult();
        await CapabilityRead();
        Check(host.Children[0].Visibility == Visibility.Collapsed && All<Button>(host).Any(b => Equals(b.Content, "Silo app or website")), "Failed capability removed working credentials.");
        wire.FailCapability = false; wire.FailCompat = true;
        await (Task)Call(page, "LoadConnectAppsAsync")!;
        await Until(() => host.Children[0] is Button { Content: "Sign in a TV or app", Visibility: Visibility.Visible });
        var failure = SiloPlayer.Core.Localization.AppStrings.Get("web.settings.connectApps.loadFailed.title", fallback: "Couldn't load your sign-in details");
        Check(All<TextBlock>(host).Any(t => t.Text == failure), "A credential failure should leave device approval beside its error.");
        static SiloApiClient AppClient() => SiloPlayer.App.Services.GetRequiredService<SiloApiClient>();
    }

    private static async Task ApprovalHistory(StackPanel parent, Button connect, Button sessions)
    {
        var navigation = SiloPlayer.App.Services.GetRequiredService<NavigationService>();
        var frame = new Frame { Width = 800, Height = 600 };
        parent.Children.Add(frame); navigation.Frame = frame;
        try
        {
            // Stand in for a parameterless Settings route without starting unrelated Settings services.
            frame.Navigate(typeof(Page));
            var section = typeof(SettingsPage).GetMethod("DeviceApprovalReturnSection", BindingFlags.Static | BindingFlags.NonPublic)!;
            foreach (var (button, origin) in new[] { (connect, "ConnectApps"), (sessions, "Sessions") })
            {
                Click(button);
                await Until(() => frame.Content is ActivateDevicePage);
                for (var trip = 0; trip < 2; trip++)
                {
                    if (trip != 0) navigation.GoForwardImmediately();
                    Check(frame.Content is ActivateDevicePage && frame.BackStack.Last().Parameter == null, "Activation lost the original parameterless entry.");
                    navigation.GoBackImmediately();
                    Check(Equals(section.Invoke(null, new object[] { frame }), origin), "Back did not restore " + origin);
                }
            }
        }
        finally { navigation.Frame = null; parent.Children.Remove(frame); }
    }

    private static async Task HomeResetPreview(StackPanel parent, List<FrameworkElement> attached)
    {
        var page = new SettingsPage { Width = 1000, Height = 800 }; parent.Children.Add(page); attached.Add(page); await Task.Delay(60);
        Call(page, "HomeImport_Click", new Button(), new RoutedEventArgs());
        await Until(() => NativeDialogs.IsRealized(Read(page, "_layoutTransferPreview") as ContentDialog));
        var input = (ContentDialog)Read(page, "_layoutTransferPreview")!;
        try
        {
            await Until(() => All<Button>(input).Any(b => b.Name == "PrimaryButton"));
            All<TextBox>(input).Single(t => t.AcceptsReturn).Text = HomeLayoutTransfer.Serialize(new HomeLayoutFile { ServerId = "same", Pages = [new()] });
            Click(All<Button>(input).Single(b => b.Name == "PrimaryButton"));
            await Until(() => Read(page, "_layoutTransferPreview") is ContentDialog next && !ReferenceEquals(next, input) && NativeDialogs.IsRealized(next));
            var preview = (ContentDialog)Read(page, "_layoutTransferPreview")!;
            await Until(() => All<Button>(preview).Any(b => b.Name == "CloseButton"));
            await MediaParityNativeFixture.CaptureAsync((FrameworkElement)preview.Content, "oct24-home-reset-preview.png");
            Check(All<TextBlock>(preview).Any(t => t.Text.Contains("Replaces this profile's layout on: Home.")), "Empty same-server Home preview does not name the page it restores.");
            Check(preview.IsPrimaryButtonEnabled, "An explicit same-server default reset is not applicable.");
            Click(All<Button>(preview).Single(b => b.Name == "CloseButton"));
            await Until(() => !(bool)Read(page, "_layoutTransferBusy")!);
        }
        finally
        {
            if (Read(page, "_layoutTransferPreview") is ContentDialog dialog) dialog.Hide();
            parent.Children.Remove(page); attached.Remove(page); await Task.Delay(60);
        }
    }

    private static object? Read(object owner, string field) => owner.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);
    private static object? Call(object owner, string method, params object[] args) => owner.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, args);
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> predicate) { for (var i = 0; i < 150; i++) { if (predicate()) return; await Task.Delay(20); } throw new TimeoutException("Oct24 native control action did not complete."); }
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in All<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private sealed class Services(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    { public object? GetService(Type type) => primary.GetService(type) ?? fallback.GetService(type); }
    private sealed class Wire : HttpMessageHandler
    {
        public JsonElement? MetadataPatch; public int UnexpectedWrites; public string SignInMode = "oauth";
        public bool PictureProfiles;
        public bool FailCompat, FailCapability;
        public int CapabilityReads;
        public string CapabilityState = "available";
        public TaskCompletionSource? HoldCapability;
        public bool HoldProviders, ProviderStarted; public TaskCompletionSource? Release;
        public int ExtraCollections, AggregateReads;
        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        private static object[] Entries(string prefix, int count) => Enumerable.Range(0, count).Select(i => (object)new { id = i < 5 ? "shared-" + i : prefix + i, title = "collection " + (i < 5 ? "shared-" + i : prefix + i), item_count = i }).ToArray();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (ProfilePictureProbe.Answer(request) is { } picture) return picture;
            if (request.Method == HttpMethod.Patch && path.EndsWith("/metadata")) { MetadataPatch = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone(); return Ok(new { }); }
            if (request.Method != HttpMethod.Get) { UnexpectedWrites++; return new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"message\":\"Unexpected fixture mutation\"}") }; }
            if (path == "/api/v2/auth/providers")
            {
                if (HoldProviders) { ProviderStarted = true; await Release!.Task; }
                return Ok(new { password_login = SignInMode != "recovery", items = new[] { new { id = "provider", mode = SignInMode.StartsWith("oauth") ? "oauth" : SignInMode, display_name = "Fixture provider", native_start_path = SignInMode == "oauth-no-address" ? "" : "/oauth/start", installation_id = "5" } } });
            }
            if (path == "/api/v2/auth/device/capability")
            {
                CapabilityReads++;
                var state = CapabilityState;
                if (HoldCapability is { } held) await held.Task;
                return FailCapability ? new(HttpStatusCode.InternalServerError) : Ok(new { state });
            }
            if (path == "/api/v2/compat/connect-info" && FailCompat) return new(HttpStatusCode.InternalServerError);
            if (path == "/api/v2/account/identities") return Ok(new { items = new[] { new { provider_id = SignInMode is "disabled" or "recovery" ? "" : "provider", provider_name = "Fixture provider", username = "directory-user" } } });
            if (path == "/api/v2/compat/connect-info") return Ok(new { account = new { password_login_available = SignInMode is "password" or "recovery" }, jellyfin = new { enabled = true, public_url = "https://compat.fixture.invalid" } });
            if (path == "/api/v2/profiles" && PictureProfiles) return Ok(new { items = new[] {
                new { id = "fixture", name = "Primary", is_primary = true, avatar_url = "/fixture-pictures/primary.png" },
                new { id = "second", name = "Robin", is_primary = false, avatar_url = "/fixture-pictures/missing.png" } } });
            if (path == "/api/v2/profiles") return Ok(new { items = new[] { new { id = "fixture", name = "Primary", is_primary = true } } });
            if (path == "/api/v2/system/identity") return Ok(new { server_id = "same" });
            if (path == "/api/v2/collections/server") { AggregateReads++; return Ok(new { libraries = new[] { new { library_id = 1, library_name = "One", total_count = 25 + ExtraCollections, collections = Entries("one-", 20) }, new { library_id = 2, library_name = "Two", total_count = 25 + ExtraCollections, collections = Entries("two-", 20) } } }); }
            if (path.StartsWith("/api/v2/library/")) return Ok(new { collections = Entries(path.Contains("/1/") ? "one-" : "two-", 25 + ExtraCollections) });
            if (path == "/api/v2/admin/playback-history") return Ok(new { items = new[] {
                new { media_title = "Pilot", series_title = "Show", season_number = 2, episode_number = 4, played_seconds = (int?)0, end_position_seconds = 2700, started_at = "2026-10-24T10:00:00Z", ended_at = "2026-10-24T10:01:00Z" },
                new { media_title = "Pilot", series_title = "Show", season_number = 2, episode_number = 4, played_seconds = (int?)null, end_position_seconds = 2700, started_at = "2026-10-24T10:00:00Z", ended_at = "2026-10-24T10:01:00Z" } }, page = new { has_more = false } });
            return Ok(new { items = Array.Empty<object>(), groups = Array.Empty<object>(), categories = Array.Empty<object>(), settings = Array.Empty<object>(), import_sources = Array.Empty<object>(), page = new { has_more = false } });
        }
    }
}
