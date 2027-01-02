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
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class SidebarPublicationNativeFixture
{
    private static readonly List<string> Failures = [];
    private static List<Library> Libraries = [Lib(1, "Movies"), Lib(2, "Series", "series"), Lib(3, "Hidden")];
    private static object Pins = new Dictionary<string, object> { ["1"] = new[] { new { type = "collection", id = "pin-a", label = "First pin" } } };
    private static TaskCompletionSource<HttpResponseMessage>? HeldLibraries, HeldPins;
    private static TaskCompletionSource<HttpResponseMessage>? HeldWrite;
    private static TaskCompletionSource<HttpResponseMessage>? HeldPlugins;
    private static bool LibraryRead, PinRead;
    private static int LibraryReadCount;
    private static int PinReadCount;
    private static int PluginReadCount;
    private static string? LastWrite;
    private static object User = new { id = "fixture", username = "Fixture", role = "user" };
    private static Library Lib(int id, string name, string type = "movies") => new() { Id = id, Name = name, Type = type };
    private static NavigationViewItem[] Nodes(NavigationView nav) => nav.MenuItems.OfType<NavigationViewItem>().ToArray();
    private static NavigationViewItem[] LibraryNodes(NavigationView nav) => Nodes(nav).Where(n => n.Tag is Library).ToArray();
    private static NavigationViewItem[] PrimaryNodes(NavigationView nav) => Nodes(nav).Where(n => n.Tag?.GetType().Name == "PrimaryMenuNavTag").ToArray();
    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + label);
        if (!condition) Failures.Add(label);
    }
    internal static async Task RunAsync(MainWindow window, IServiceProvider provider)
    {
        var nav = (NavigationView)((FrameworkElement)window.Content).FindName("NavView");
        var vm = provider.GetRequiredService<MainViewModel>();
        var catalog = provider.GetRequiredService<CatalogApi>();
        var auth = provider.GetRequiredService<AuthService>();
        var settings = provider.GetRequiredService<SettingsService>();
        var preferences = settings.Load(); preferences.HiddenLibraryIds.Add(3); settings.Save(preferences);
        preferences.TasteSeedDismissedProfileIds.AddRange(["third", "fourth", "fifth"]); settings.Save(preferences);
        // Keep this shell-only fixture from creating a player host.
        typeof(MainWindow).GetField("_playerPrewarmed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.ShowMainNavigation();
        await Until(() => LibraryNodes(nav).Length == 2 && LibraryNodes(nav)[0].MenuItems.Count == 1);
        var custom = provider.GetRequiredService<UICustomizationService>();
        await custom.EnsureLoadedAsync();
        await custom.SavePrimaryMenuAsync([PrimaryMenuItem.Builtin("home"), new() { Type = "library", LibraryId = 1, Label = "Shortcut" }]);
        await Drain();
        var first = LibraryNodes(nav)[0]; var second = LibraryNodes(nav)[1];
        var pin = (NavigationViewItem)first.MenuItems[0];
        var primary = PrimaryNodes(nav).Last();
        var plugin = Nodes(nav).Single(n => n.Tag?.GetType().Name == "PluginAppNavTag");
        var requests = Nodes(nav).Single(n => Equals(n.Tag, "Requests"));
        Check(!LibraryNodes(nav).Any(n => ((Library)n.Tag).Id == 3), "local hidden library remains filtered");
        var fixedNodes = Nodes(nav).Where(n => n.Tag is string).ToArray();
        first.IsExpanded = true; nav.SelectedItem = first; first.Focus(FocusState.Keyboard);
        await Drain();
        Check(first.FocusState != FocusState.Unfocused, "fixture establishes native keyboard focus");
        var changes = 0; var childChanges = 0;
        ((Windows.Foundation.Collections.IObservableVector<object>)nav.MenuItems).VectorChanged += (_, _) => changes++;
        ((Windows.Foundation.Collections.IObservableVector<object>)first.MenuItems).VectorChanged += (_, _) => childChanges++;
        HeldPins = NewHeld(); PinRead = false;
        catalog.InvalidateLibraryCache();
        await vm.ReloadLibrariesAsync();
        var pinLoad = window.RefreshSidebarPinsAsync();
        await Until(() => PinRead); await Drain();
        Check(changes == 0 && childChanges == 0, $"unchanged Clear/Add with held pins causes zero vector changes ({changes}/{childChanges})");
        Check(ReferenceEquals(LibraryNodes(nav)[0], first) && ReferenceEquals(first.MenuItems[0], pin), "unchanged refresh retains actual library and pin nodes");
        Check(ReferenceEquals(PrimaryNodes(nav).Last(), primary), "unchanged refresh retains primary shortcut node");
        Check(first.IsExpanded && ReferenceEquals(nav.SelectedItem, first) && first.FocusState != FocusState.Unfocused, "unchanged refresh retains expansion selection and keyboard focus");
        HeldPins.SetResult(Json(new { value = Pins })); HeldPins = null; await pinLoad; await Drain();
        Check(changes == 0 && childChanges == 0, "unchanged pin arrival does not churn either vector");
        await CheckPinWriteRetiresReadAsync(window, first);
        await CheckMalformedPinSnapshotsAsync(window);
        await CheckSerializedPinMutationsAsync(window);
        await CheckCommittedPinCatchUpAsync(window, provider.GetRequiredService<SiloApiClient>());

        Libraries = [Lib(2, "Renamed series", "audiobooks"), Lib(1, "Renamed movies", "series"), Lib(4, "Added")];
        Libraries[1].MetadataLanguage = "fr";
        Pins = new Dictionary<string, object> { ["1"] = new[] { new { type = "collection", id = "pin-a", label = "Renamed pin" }, new { type = "section", id = "pin-b", label = "New pin" } } };
        catalog.InvalidateLibraryCache(); await vm.ReloadLibrariesAsync(); await window.RefreshSidebarPinsAsync(); await Drain();
        var current = LibraryNodes(nav); var currentFirst = current.Single(n => ((Library)n.Tag).Id == 1);
        Check(current.Select(n => ((Library)n.Tag).Id).SequenceEqual([2, 1, 4]), "add and reorder follow latest library order");
        Check(ReferenceEquals(current[0], second) && ReferenceEquals(currentFirst, first), "reorder and rename retain surviving library nodes");
        Check((string)currentFirst.Content == "Renamed movies" && ((Library)currentFirst.Tag).Type == "series" && ((Library)current[0].Tag).Type == "audiobooks", "rename/type replace current labels and metadata");
        Check(ReferenceEquals(currentFirst.Tag, vm.Libraries.Single(library => library.Id == 1)) && ((Library)currentFirst.Tag).MetadataLanguage == "fr", "library tag references latest complete API object");
        Check(ReferenceEquals(currentFirst.MenuItems[0], pin) && ((Grid)((NavigationViewItem)currentFirst.MenuItems[0]).Content).Children.OfType<TextBlock>().Single().Text == "Renamed pin", "pin rename preserves actual node and updates content");
        Check(ReferenceEquals(PrimaryNodes(nav).Last(), primary), "library metadata refresh retains custom primary node");
        Check(fixedNodes.All(n => Nodes(nav).Contains(n)), "fixed navigation identities survive reconciliation");
        Check(Nodes(nav).Contains(plugin) && requests.Visibility == Visibility.Collapsed, "plugin Apps node and disabled capability visibility survive library publication");
        await custom.SavePrimaryMenuAsync([PrimaryMenuItem.Builtin("home"), new() { Type = "library", LibraryId = 1, Label = "Latest shortcut" }]);
        await Drain();
        var primaryTag = PrimaryNodes(nav).Last().Tag;
        var primarySource = (PrimaryMenuItem)primaryTag.GetType().GetProperty("Item")!.GetValue(primaryTag)!;
        Check(ReferenceEquals(PrimaryNodes(nav).Last(), primary) && (string)primary.Content == "Latest shortcut" && primarySource.Label == "Latest shortcut", "custom primary label and cloned navigation tag update in place");
        Check(IconName(PrimaryNodes(nav).Last()) == "tv" && IconName(currentFirst) == "tv", "library and primary icons follow latest media type");
        await CheckLibraryTypeIconsAsync(nav, vm, catalog);
        // Focus a real descendant, then rename its callback-owned data.
        first.IsExpanded = true; await Drain();
        var pinButton = ((Grid)currentPinContent(currentFirst).Content).Children.OfType<Button>().Single();
        pinButton.Focus(FocusState.Keyboard); nav.SelectedItem = currentFirst.MenuItems[0]; await Drain();
        Pins = new Dictionary<string, object> { ["1"] = new[] { new { type = "collection", id = "pin-a", label = "Newest pin" }, new { type = "section", id = "pin-b", label = "New pin" } } };
        await window.RefreshSidebarPinsAsync(); await Drain();
        Check(pinButton.FocusState != FocusState.Unfocused && ReferenceEquals(nav.SelectedItem, currentFirst.MenuItems[0]) && first.IsExpanded, "pin label update retains focused unpin descendant selection and expansion");
        var currentPin = (NavigationViewItem)currentFirst.MenuItems[0];
        var unpin = ((Grid)currentPin.Content).Children.OfType<Button>().Single();
        Check(AutomationProperties.GetName(unpin) == "Unpin Newest pin", "unpin accessibility follows latest pin label");
        ((IInvokeProvider)new ButtonAutomationPeer(unpin).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => LastWrite != null); await Drain();
        Check(!LastWrite!.Contains("pin-a") && LastWrite.Contains("pin-b"), "reused pin unpin callback removes latest correct key");
        var sectionPin = (NavigationViewItem)first.MenuItems[0];
        Pins = new Dictionary<string, object> { ["1"] = new[] { new { type = "collection", id = "pin-b", label = "Changed pin kind" } } };
        await window.RefreshSidebarPinsAsync(); await Drain();
        var changedKindPin = (NavigationViewItem)first.MenuItems[0];
        var changedKindTag = changedKindPin.Tag;
        Check(!ReferenceEquals(sectionPin, changedKindPin) && IconName(changedKindPin) == "folder-open" &&
            (string)changedKindTag.GetType().GetProperty("PinType")!.GetValue(changedKindTag)! == "collection", "same pin ID with changed type replaces only its keyed node and navigation metadata");
        LastWrite = null;
        ((IInvokeProvider)new ButtonAutomationPeer(((Grid)changedKindPin.Content).Children.OfType<Button>().Single()).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => LastWrite != null); await Drain();
        Check(!LastWrite!.Contains("pin-b"), "changed pin type unpin action targets current typed identity");
        Pins = new Dictionary<string, object> { ["1"] = new[] { new { type = "section", id = "pin-b", label = "Restored pin" } } };
        await window.RefreshSidebarPinsAsync(); await Drain();
        Libraries = [Lib(1, "Renamed movies", "series"), Lib(4, "Added")];
        catalog.InvalidateLibraryCache(); await vm.ReloadLibrariesAsync(); await Drain();
        Check(!LibraryNodes(nav).Contains(second) && ReferenceEquals(LibraryNodes(nav)[0], first), "removing a library retains other actual nodes");
        typeof(MainWindow).GetMethod("RememberDesktopSidebarState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [false]);
        nav.IsPaneOpen = false; await Drain();
        window.UpdateLibraryNavItems(); await Drain();
        Check(!nav.IsPaneOpen && LibraryNodes(nav).All(n => n.Visibility == Visibility.Visible), "collapsed pane remains collapsed with usable library icons");

        // Hold both old reads, then enter a new viewer with the same IDs.
        HeldLibraries = NewHeld(); HeldPins = NewHeld(); LibraryRead = PinRead = false;
        catalog.InvalidateLibraryCache(); var oldLibraries = vm.ReloadLibrariesAsync(); var oldPins = window.RefreshSidebarPinsAsync();
        await Until(() => LibraryRead && PinRead);
        var retiredLibraries = HeldLibraries; var retiredPins = HeldPins;
        HeldLibraries = NewHeld(); HeldPins = NewHeld();
        HeldPlugins = NewHeld();
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        window.ShowMainNavigation();
        Check(LibraryNodes(nav).Length == 0 && PrimaryNodes(nav).Length == 0, "viewer departure synchronously retires old authorized nodes before held new read");
        Check(!Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"), "viewer departure synchronously retires actual old plugin routes while new plugin read is held");
        var oldFirst = first;
        retiredLibraries.SetResult(Json(new { items = new[] { Lib(1, "Retired viewer") } }));
        retiredPins.SetResult(Json(new { value = Pins }));
        await Task.WhenAll(oldLibraries, oldPins); await Drain();
        Check(LibraryNodes(nav).Length == 0, "late old reads cannot repopulate while new viewer read is held");
        Check(!Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"), "old plugin routes remain retired while replacement read is held");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "New viewer") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0);
        HeldPins.SetResult(Json(new { value = Pins })); HeldPins = null; await Drain();
        HeldPlugins.SetResult(Json(PluginData("New viewer App"))); HeldPlugins = null; await Drain();
        Check(Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag" && Equals(n.Content, "New viewer App")) && !Nodes(nav).Contains(plugin), "new viewer plugin read publishes fresh actual route ownership");
        Check(!LibraryNodes(nav).Contains(oldFirst), "same-ID new viewer cannot reuse old viewer node");
        var sameProfileNode = LibraryNodes(nav)[0];
        var retiredPinButton = ((Grid)((NavigationViewItem)sameProfileNode.MenuItems[0]).Content).Children.OfType<Button>().Single();
        HeldLibraries = NewHeld(); LibraryRead = false; catalog.InvalidateLibraryCache();
        var sameProfileOldRead = vm.ReloadLibrariesAsync(); await Until(() => LibraryRead);
        var sameProfileRetired = HeldLibraries; HeldLibraries = NewHeld();
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        window.ShowMainNavigation();
        Check(LibraryNodes(nav).Length == 0, "same-ID profile authority reset retires old nodes synchronously");
        sameProfileRetired.SetResult(Json(new { items = new[] { Lib(1, "Stale same profile") } }));
        await sameProfileOldRead; await Drain();
        Check(LibraryNodes(nav).Length == 0, "same-ID retired read cannot publish while replacement is held");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "Current same profile") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0); await Drain();
        Check(!LibraryNodes(nav).Contains(sameProfileNode), "same-ID authority reset creates new native ownership");
        var readsBeforeRetiredClick = PinReadCount; var writeBeforeRetiredClick = LastWrite;
        ((IInvokeProvider)new ButtonAutomationPeer(retiredPinButton).GetPattern(PatternInterface.Invoke)).Invoke(); await Drain();
        Check(PinReadCount == readsBeforeRetiredClick && LastWrite == writeBeforeRetiredClick, "retained outgoing actual unpin button cannot start reads or writes under same-ID replacement identity");
        HeldLibraries = NewHeld(); LibraryRead = false;
        var accessApp = Nodes(nav).First(n => n.Tag?.GetType().Name == "PluginAppNavTag");
        var beforeAccessReads = LibraryReadCount;
        var beforeAccessPlugins = PluginReadCount;
        HeldPlugins = NewHeld();
        var context = provider.GetRequiredService<SiloApiClient>().InvalidateAccessContext();
        typeof(MainWindow).GetMethod("OnAccessChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [context]);
        Check(!Nodes(nav).Contains(accessApp), "access changes retire old plugin routes synchronously");
        await Until(() => LibraryRead); await Drain();
        Check(LibraryReadCount == beforeAccessReads + 1, "access authority refresh starts exactly one library hydration");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "After access refresh") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0); await Drain();
        await Until(() => PluginReadCount > beforeAccessPlugins);
        Check(!Nodes(nav).Contains(accessApp), "library refresh cannot reinstate an unconfirmed route");
        HeldPlugins.SetResult(Json(new { items = Array.Empty<object>() })); HeldPlugins = null;
        await Drain();
        window.ShowMainNavigation();
        await Drain();
        Check(!Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag") && PluginReadCount == beforeAccessPlugins + 1,
            "same-owner navigation keeps the confirmed empty plugin snapshot without another read");
        // A queued unpin belongs to the viewer that clicked it, including the
        // read/write boundary. A new profile's pins must never be overwritten.
        var outgoingLibrary = LibraryNodes(nav)[0];
        await Until(() => outgoingLibrary.MenuItems.Count > 0);
        var outgoingButton = ((Grid)((NavigationViewItem)outgoingLibrary.MenuItems[0]).Content).Children.OfType<Button>().Single();
        HeldPins = NewHeld(); PinRead = false; LastWrite = null;
        ((IInvokeProvider)new ButtonAutomationPeer(outgoingButton).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => PinRead);
        var outgoingPins = HeldPins; HeldPins = null; HeldLibraries = NewHeld();
        auth.SelectProfile("third", profile: new() { Id = "third", Name = "Third" }); window.ShowMainNavigation();
        outgoingPins.SetResult(Json(new { value = Pins })); await Drain();
        Check(LastWrite == null, "retired unpin read cannot write another profile's pins");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "Third viewer") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0); await Drain();
        HeldPins = NewHeld(); PinRead = false; LastWrite = null;
        var outgoingToggle = window.ToggleSidebarPinAsync(1, "collection", "new-pin", "Outgoing pin");
        await Until(() => PinRead); outgoingPins = HeldPins; HeldPins = null; HeldLibraries = NewHeld();
        auth.SelectProfile("fourth", profile: new() { Id = "fourth", Name = "Fourth" }); window.ShowMainNavigation();
        outgoingPins.SetResult(Json(new { value = Pins }));
        var readCanceled = false;
        try { await outgoingToggle; } catch (OperationCanceledException) { readCanceled = true; }
        await Drain();
        Check(readCanceled, "retired toggle read reports cancellation instead of a valid unpinned result");
        Check(LastWrite == null, "retired toggle read cannot write another profile's pins");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "Fourth viewer") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0); await Drain();
        HeldWrite = NewHeld(); LastWrite = null;
        var acceptedToggle = window.ToggleSidebarPinAsync(1, "collection", "accepted-pin", "Accepted outgoing pin");
        await Until(() => LastWrite != null);
        HeldLibraries = NewHeld();
        auth.SelectProfile("fifth", profile: new() { Id = "fifth", Name = "Fifth" }); window.ShowMainNavigation();
        Pins = new Dictionary<string, object> { ["1"] = new[] { new { type = "section", id = "new-viewer-pin", label = "New viewer pin" } } };
        HeldWrite.SetResult(Json(new { })); HeldWrite = null;
        var writeCanceled = false;
        try { await acceptedToggle; } catch (OperationCanceledException) { writeCanceled = true; }
        await Drain();
        Check(writeCanceled, "accepted retired write reports cancellation instead of a valid unpinned result");
        Check(window.GetSidebarPins(1, "collection").Count == 0, "accepted retired write completion cannot republish outgoing pin map");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "Fifth viewer") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0 && window.GetSidebarPins(1, "section").Count > 0); await Drain();
        var navigation = provider.GetRequiredService<NavigationService>();
        navigation.Navigate<HomePage>();
        await Until(() => navigation.Frame!.Content is HomePage home && home.IsLoaded && !home.ViewModel.IsLoading);
        var catchUpNode = LibraryNodes(nav)[0];
        var beforeCatchUpPlugins = PluginReadCount;
        context = provider.GetRequiredService<SiloApiClient>().InvalidateAccessContext();
        typeof(MainWindow).GetMethod("OnReadCatchUpRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [context]);
        await Drain(); Libraries = [Lib(1, "After Home catch-up")];
        await vm.ReloadLibrariesAsync(); await window.RefreshSidebarPinsAsync(); await Drain();
        Check(ReferenceEquals(LibraryNodes(nav)[0], catchUpNode) && (string)catchUpNode.Content == "After Home catch-up", "Home-only request catch-up permits next same-identity sidebar publication");
        Check(PluginReadCount == beforeCatchUpPlugins, "transport-only catch-up keeps the accepted plugin snapshot");
        var catchUpPin = (NavigationViewItem)catchUpNode.MenuItems[0]; LastWrite = null;
        ((IInvokeProvider)new ButtonAutomationPeer(((Grid)catchUpPin.Content).Children.OfType<Button>().Single()).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => LastWrite != null); await Drain();
        Check(window.GetSidebarPins(1, "section").Count == 0, "retained unpin callback remains usable after request-only catch-up");
        await CheckAccessBeforeReconnectAsync(window, nav, provider.GetRequiredService<SiloApiClient>());
        HeldLibraries = NewHeld(); LibraryRead = false; catalog.InvalidateLibraryCache();
        User = new { id = "new-owner", username = "New owner", role = "user" };
        auth.SetCurrentUser(new() { Id = "new-owner", Username = "New owner", Role = "user" });
        Check(LibraryNodes(nav).Length == 0, "account authority callback synchronously retires outgoing nodes");
        await Until(() => LibraryRead);
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "New account") } })); HeldLibraries = null;
        await Until(() => LibraryNodes(nav).Length > 0); await Drain();
        window.HideMainNavigation();
        Check(LibraryNodes(nav).Length == 0 && PrimaryNodes(nav).Length == 0, "hide retires library and custom primary nodes");
        await Drain(); Check(LibraryNodes(nav).Length == 0 && PrimaryNodes(nav).Length == 0, "queued old publication cannot repopulate hidden shell");

        // Stay on this dispatcher turn until access has replaced the startup token.
        var beforeStartup = PluginReadCount;
        window.ShowMainNavigation();
        var startup = ((CancellationTokenSource)typeof(MainWindow).GetField("_shellHydrationCts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).Token;
        context = provider.GetRequiredService<SiloApiClient>().InvalidateAccessContext();
        typeof(MainWindow).GetMethod("OnAccessChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [context]);
        Check(startup.IsCancellationRequested && PluginReadCount == beforeStartup, "access replaces startup hydration before deferred plugin discovery");
        await Until(() => Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"));
        var apps = Nodes(nav).Where(n => n.Tag?.GetType().Name == "PluginAppNavTag").ToArray();
        Check(PluginReadCount == beforeStartup + 1 && apps.Length == 1 && Equals(apps[0].Content, "Fixture App"),
            "replacement hydration reads and publishes the current plugin link exactly once");
        await CheckPluginReadOrderAsync(window, nav);
        await CheckSelectedRowAsync(window, provider, nav);
        window.HideMainNavigation();
        if (Failures.Count > 0) throw new InvalidOperationException("Sidebar publication failures: " + string.Join("; ", Failures));
    }
    // AppSidebar.tsx active state: custom shortcuts, sub-pages and a library's own sections keep a row highlighted.
    private static async Task CheckSelectedRowAsync(MainWindow window, IServiceProvider provider, NavigationView nav)
    {
        var sync = typeof(MainWindow).GetMethod("SynchronizeSelectedNavigationItem", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var root = (FrameworkElement)window.Content;
        var custom = provider.GetRequiredService<UICustomizationService>();
        var navigation = provider.GetRequiredService<NavigationService>();
        await Until(() => LibraryNodes(nav).Any(n => ((Library)n.Tag).Id == 1));
        await custom.EnsureLoadedAsync();
        Check(navigation.Frame!.Content is HomePage, "fixture is on Home before its menu is customized");
        nav.SelectedItem = (NavigationViewItem)root.FindName("HomeNavItem");
        await custom.SavePrimaryMenuAsync([
            PrimaryMenuItem.Builtin("home"), PrimaryMenuItem.Builtin("for_you"),
            new() { Type = "library", LibraryId = 1, Label = "Library shortcut" },
            new() { Type = "section", LibraryId = 1, SectionId = "menu-section", Label = "Section shortcut" },
            new() { Type = "collection", LibraryId = 1, CollectionId = "menu-collection", Label = "Collection shortcut" },
            new() { Type = "collection", CollectionId = "personal", Label = "Personal shortcut" },
        ]);
        await Drain();
        var shortcuts = PrimaryNodes(nav);
        var row = LibraryNodes(nav).Single(n => ((Library)n.Tag).Id == 1);
        Check(shortcuts.Length == 6 && ReferenceEquals(nav.SelectedItem, shortcuts[0]),
            "a custom menu published over an open Home page moves the highlight to its Home shortcut");
        bool Marks(Type page, object? parameter, NavigationViewItem? expected, NavigationViewItem? selected = null)
        {
            nav.SelectedItem = selected;
            sync.Invoke(window, [page, parameter]);
            return ReferenceEquals(nav.SelectedItem, expected);
        }
        NavigationViewItem Fixed(string tag) => Nodes(nav).Single(n => Equals(n.Tag, tag));
        CatalogNavigation Section(string id) => new(Source: "section", Scope: "library", SectionId: id, LibraryId: 1);
        CollectionBrowsePage.NavArgs Collection(string id, int? owner) => new() { CollectionId = id, LibraryId = owner, IsUserCollection = owner == null };
        Check(Marks(typeof(HomePage), null, shortcuts[0]), "Home marks the custom Home shortcut");
        Check(Marks(typeof(RecommendationSectionPage), null, shortcuts[1]), "a For You section keeps For You marked");
        Check(Marks(typeof(LibraryPage), row.Tag, row), "a library page marks its library row");
        Check(Marks(typeof(LibraryPage), row.Tag, shortcuts[2], shortcuts[2]), "a clicked library shortcut keeps its highlight");
        Check(Marks(typeof(CatalogPage), Section("menu-section"), shortcuts[3]), "a section shortcut is marked on its section");
        Check(Marks(typeof(CatalogPage), Section("another-section"), row), "a library section without a row of its own marks the library");
        Check(Marks(typeof(CollectionBrowsePage), Collection("menu-collection", 1), shortcuts[4]), "a collection shortcut is marked on its collection");
        Check(Marks(typeof(CollectionBrowsePage), Collection("another-collection", 1), row), "a library collection marks the library");
        Check(Marks(typeof(CollectionBrowsePage), Collection("menu-collection", null), null), "a personal collection marks no library or shortcut");
        Check(Marks(typeof(RequestBrowsePage), null, Fixed("Requests")), "request browsing keeps Requests marked");
        Check(Marks(typeof(WatchTogetherRoomPage), null, Fixed("WatchParty")), "a room keeps Watch Party marked");
        Check(Marks(typeof(CollectionEditorPage), null, Fixed("Collections")), "the collection editor keeps Collections marked");

        Pins = new Dictionary<string, object> { ["1"] = new[] {
            new { type = "section", id = "menu-section", label = "Section pin" },
            new { type = "collection", id = "menu-collection", label = "Collection pin" },
        } };
        await window.RefreshSidebarPinsAsync();
        await Until(() => row.MenuItems.Count == 2);
        typeof(MainWindow).GetMethod("RememberDesktopSidebarState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [true]);
        nav.IsPaneOpen = true;
        await Drain();
        row.IsExpanded = true;
        await Drain();
        var personal = new CollectionBrowsePage.NavArgs { IsUserCollection = true, LibraryId = 1, CollectionId = "personal" };
        Check(Marks(typeof(CollectionBrowsePage), personal, shortcuts[5]), "a personal collection opened from a library marks its global shortcut");
        personal.CollectionId = "another-collection";
        Check(Marks(typeof(CollectionBrowsePage), personal, null), "a personal collection without a shortcut never falls back to its originating library");
        personal.CollectionId = "menu-collection";
        Check(Marks(typeof(CollectionBrowsePage), personal, null), "a personal collection ignores a same-ID library pin and shortcut");
        Check(Marks(typeof(CatalogPage), Section("menu-section"), (NavigationViewItem)row.MenuItems[0]), "a visible section pin takes precedence");
        Check(Marks(typeof(CollectionBrowsePage), Collection("menu-collection", 1), (NavigationViewItem)row.MenuItems[1]), "a visible collection pin takes precedence");
        row.IsExpanded = false;
        Check(Marks(typeof(CatalogPage), Section("menu-section"), shortcuts[3]), "a folded library's section pin yields to the shortcut");
        Check(Marks(typeof(CollectionBrowsePage), Collection("menu-collection", 1), shortcuts[4]), "a folded library's collection pin yields to the shortcut");

        navigation.Navigate<LibraryPage>(row.Tag);
        await Until(() => navigation.Frame!.Content is LibraryPage { IsLoaded: true });
        row.IsExpanded = true;
        nav.SelectedItem = row;
        var toggle = typeof(MainWindow).GetMethod("ToggleLibrariesSection", BindingFlags.Instance | BindingFlags.NonPublic)!;
        toggle.Invoke(window, null);
        Check(row.Visibility == Visibility.Collapsed && ReferenceEquals(nav.SelectedItem, shortcuts[2]),
            "collapsing Libraries immediately transfers the active library highlight to its shortcut");
        Check(Marks(typeof(CatalogPage), Section("menu-section"), shortcuts[3]), "collapsed Libraries cannot hide the section highlight");
        Check(Marks(typeof(CollectionBrowsePage), Collection("menu-collection", 1), shortcuts[4]), "collapsed Libraries cannot hide the collection highlight");
        toggle.Invoke(window, null);
        await CheckEditorHomeAsync(window, navigation, nav, Fixed("Collections"), shortcuts[0]);

        var heading = (NavigationViewItemHeader)root.FindName("ShellDiscoverHeader");
        var discover = new[] { "RecommendationsNavItem", "RequestsNavItem", "CalendarNavItem", "LiveNavItem", "NotificationsNavItem" }
            .Select(name => (NavigationViewItem)root.FindName(name)).ToArray();
        var before = discover.Select(item => item.Visibility).ToArray();
        foreach (var item in discover) item.Visibility = Visibility.Collapsed;
        Check(heading.Visibility == Visibility.Collapsed, "Discover has no heading when no row is under it");
        discover[^1].Visibility = Visibility.Visible;
        Check(heading.Visibility == Visibility.Visible, "Discover returns with its first row");
        for (var index = 0; index < discover.Length; index++) discover[index].Visibility = before[index];
    }

    private static async Task CheckEditorHomeAsync(MainWindow window, NavigationService navigation, NavigationView nav,
        NavigationViewItem collections, NavigationViewItem home)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var frame = navigation.Frame!;
        navigation.Navigate<CollectionEditorPage>();
        await Until(() => frame.Content is CollectionEditorPage { IsLoaded: true });
        var editor = (CollectionEditorPage)frame.Content;
        var baseline = typeof(CollectionEditorPage).GetField("_draftBaseline", flags)!;
        await Until(() => baseline.GetValue(editor) != null);
        editor.ViewModel.Name = "Unsaved collection";
        var departure = typeof(CollectionEditorPage).GetField("_departureDialog", flags)!;
        static Button? FindButton(DependencyObject parent, string name)
        {
            if (parent is Button button && button.Name == name) return button;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindButton(VisualTreeHelper.GetChild(parent, i), name) is { } found) return found;
            return null;
        }
        async Task Answer(string name)
        {
            window.NavigateToHome();
            Check(ReferenceEquals(nav.SelectedItem, collections), "Home is not highlighted before the editor confirms departure");
            await Until(() => departure.GetValue(editor) is ContentDialog dialog && NativeDialogs.IsRealized(dialog) &&
                FindButton(dialog, name) is { IsLoaded: true });
            var button = FindButton((ContentDialog)departure.GetValue(editor)!, name)!;
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => departure.GetValue(editor) == null);
        }
        await Answer("CloseButton");
        Check(ReferenceEquals(frame.Content, editor) && ReferenceEquals(nav.SelectedItem, collections), "Cancel keeps the editor and Collections highlight");
        await Answer("PrimaryButton");
        Check(frame.Content is HomePage && ReferenceEquals(nav.SelectedItem, home), "Discard commits Home and highlights its custom shortcut");
    }

    private static async Task CheckAccessBeforeReconnectAsync(MainWindow window, NavigationView nav, SiloApiClient api)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var accessChanged = typeof(MainWindow).GetMethod("OnAccessChanged", flags)!;
        var catchUp = typeof(MainWindow).GetMethod("OnReadCatchUpRequested", flags)!;
        var previous = Nodes(nav).Single(n => n.Tag?.GetType().Name == "PluginAppNavTag");
        var reads = PluginReadCount;
        HeldPlugins = NewHeld();
        var access = api.InvalidateAccessContext();
        // Advance the transport before the UI can process the explicit revocation.
        window.DispatcherQueue.TryEnqueue(() => accessChanged.Invoke(window, [access]));
        Check(api.TryInvalidateAccessContext(access, out var reconnect, transportCatchUp: true), "transport follows explicit access change");
        catchUp.Invoke(window, [reconnect]);
        await Until(() => PluginReadCount > reads);
        Check(!Nodes(nav).Contains(previous), "Home catch-up cannot swallow pending plugin retirement");
        HeldPlugins.SetResult(Json(new { items = Array.Empty<object>() })); HeldPlugins = null;
        await Drain();
        Check(!Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"), "reconnected shell honors revoked plugin access");
    }

    private static async Task CheckPluginReadOrderAsync(MainWindow window, NavigationView nav)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var refresh = typeof(MainWindow).GetMethod("RefreshPluginAppsAsync", flags)!;
        var key = typeof(MainWindow).GetField("_hydratedShellKey", flags)!.GetValue(window);
        var token = ((CancellationTokenSource)typeof(MainWindow).GetField("_shellHydrationCts", flags)!.GetValue(window)!).Token;
        Task Read() => (Task)refresh.Invoke(window, [key, token])!;
        NavigationViewItem? AppNode() => Nodes(nav).SingleOrDefault(n => n.Tag?.GetType().Name == "PluginAppNavTag");
        foreach (var lateFailure in new[] { false, true })
        {
            var reads = PluginReadCount;
            var older = HeldPlugins = NewHeld();
            var first = Read();
            await Until(() => PluginReadCount == reads + 1);
            var newer = HeldPlugins = NewHeld();
            var second = Read();
            await Until(() => PluginReadCount == reads + 2);
            HeldPlugins = null;
            newer.SetResult(lateFailure ? Json(PluginData("Latest App")) : Json(new { items = Array.Empty<object>() }));
            await second;
            await Until(() => lateFailure ? Equals(AppNode()?.Content, "Latest App") : AppNode() == null);
            var accepted = AppNode();
            if (lateFailure) older.SetException(new IOException("Late plugin discovery failure"));
            else older.SetResult(Json(PluginData("Retired App")));
            await first; await Drain();
            Check(ReferenceEquals(AppNode(), accepted), lateFailure
                ? "late same-owner failure cannot clear the newer plugin node"
                : "late same-owner success cannot replace a confirmed empty plugin list");
        }
    }

    private static async Task CheckPinWriteRetiresReadAsync(MainWindow window, NavigationViewItem library)
    {
        var ready = typeof(MainWindow).GetField("_sidebarPinsReady", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var remove in new[] { false, true })
        {
            var snapshot = Pins;
            var held = NewHeld(); HeldPins = held; PinRead = false;
            ready.SetValue(window, false);
            var refresh = window.RefreshSidebarPinsAsync();
            await Until(() => PinRead);
            HeldPins = null; // Only the older refresh is held, not the mutation's GET.
            if (remove)
            {
                var row = library.MenuItems.OfType<NavigationViewItem>().Single(item =>
                    ((Grid)item.Content).Children.OfType<TextBlock>().Single().Text == "Race pin");
                var button = ((Grid)row.Content).Children.OfType<Button>().Single();
                LastWrite = null;
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => LastWrite != null && !window.GetSidebarPins(1, "collection").Any(pin => pin.Id == "race-pin"));
            }
            else Check(await window.ToggleSidebarPinAsync(1, "collection", "race-pin", "Race pin"), "pin write commits while an older refresh is held");
            await Drain();
            var accepted = window.GetSidebarPins(1, "collection").ToArray();
            var nodes = library.MenuItems.ToArray();
            held.SetResult(Json(new { value = snapshot }));
            await refresh; await Drain();
            Check(accepted.SequenceEqual(window.GetSidebarPins(1, "collection")) && nodes.SequenceEqual(library.MenuItems),
                "late pre-write pin snapshot cannot revert accepted " + (remove ? "unpin" : "pin") + " data or native nodes");
            Check(!(bool)ready.GetValue(window)!, "superseded pin read cannot mark unfinished hydration ready");
        }
        await window.RefreshSidebarPinsAsync(); await Drain();
        Check((bool)ready.GetValue(window)!, "fresh post-write pin read completes hydration readiness");
        LastWrite = null;
    }
    private static Task RemovePinAsync(MainWindow window, int libraryId, string type, string id) =>
        (Task)typeof(MainWindow).GetMethod("RemoveSidebarPinAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [libraryId, type, id])!;

    private static async Task CheckMalformedPinSnapshotsAsync(MainWindow window)
    {
        var original = Pins;
        var good = new { type = "collection", id = "pin-a", label = "First pin" };
        var later = new { type = "section", id = "later", label = "Later pin" };
        try
        {
            foreach (var bad in new object[] {
                new { type = "section", id = 7, label = "Bad id" },
                new { type = 7, id = "bad", label = "Bad type" },
                new { type = "section", id = "bad", label = false },
                7,
            })
            {
                Pins = new Dictionary<string, object> { ["1"] = new object[] { good, bad, later }, ["2"] = new[] { good } };
                await window.RefreshSidebarPinsAsync(); await Drain();
                Check(window.IsSidebarPin(1, "collection", "pin-a") && window.IsSidebarPin(1, "section", "later") &&
                    window.IsSidebarPin(2, "collection", "pin-a") && window.GetSidebarPins(1, "section").Count == 1,
                    "malformed pin row leaves valid preceding, following and other-library pins visible");
                LastWrite = null;
                var blocked = 0;
                try { await window.ToggleSidebarPinAsync(1, "collection", "new", "New"); }
                catch (InvalidDataException) { blocked++; }
                try { await RemovePinAsync(window, 1, "collection", "pin-a"); }
                catch (InvalidDataException) { blocked++; }
                Check(blocked == 2 && LastWrite == null, "toggle and unpin refuse to overwrite a partially parsed pin map");
            }
            foreach (var invalid in new object[] { "{invalid", new object[0], new Dictionary<string, object> { ["1"] = 7 },
                new Dictionary<string, object> { ["1"] = new[] { good, good } } })
            {
                Pins = invalid; LastWrite = null;
                var blocked = false;
                try { await window.ToggleSidebarPinAsync(1, "collection", "new", "New"); }
                catch (InvalidDataException) { blocked = true; }
                Check(blocked && LastWrite == null, "invalid or lossy pin snapshot is never written back");
            }
        }
        finally { Pins = original; await window.RefreshSidebarPinsAsync(); await Drain(); LastWrite = null; }
    }

    private static async Task CheckSerializedPinMutationsAsync(MainWindow window)
    {
        var original = Pins;
        try
        {
            foreach (var remove in new[] { false, true })
            {
                HeldWrite = NewHeld(); LastWrite = null;
                Task first = remove ? RemovePinAsync(window, 1, "collection", "serial-a")
                    : window.ToggleSidebarPinAsync(1, "collection", "serial-a", "Serialized A");
                await Until(() => LastWrite != null);
                var reads = PinReadCount;
                var second = window.ToggleSidebarPinAsync(2, "section", remove ? "serial-c" : "serial-b", "Serialized next");
                await Drain();
                Check(PinReadCount == reads && !second.IsCompleted, "overlapping pin mutation waits for the complete GET-to-PUT transaction");
                HeldWrite.SetResult(Json(new { })); HeldWrite = null;
                await Task.WhenAll(first, second);
                await window.RefreshSidebarPinsAsync(); await Drain();
                Check(window.IsSidebarPin(1, "collection", "serial-a") == !remove && window.IsSidebarPin(2, "section", "serial-b") &&
                    (!remove || window.IsSidebarPin(2, "section", "serial-c")) && window.IsSidebarPin(1, "collection", "pin-a"),
                    "overlapping toggle/toggle and unpin/toggle preserve all independent server pins");
            }
        }
        finally
        {
            HeldWrite?.TrySetResult(Json(new { })); HeldWrite = null;
            Pins = original; await window.RefreshSidebarPinsAsync(); await Drain(); LastWrite = null;
        }
    }

    private static async Task CheckCommittedPinCatchUpAsync(MainWindow window, SiloApiClient api)
    {
        var original = Pins;
        var epoch = typeof(MainWindow).GetField("_sidebarPinsWriteEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            foreach (var remove in new[] { false, true })
            {
                var snapshot = Pins;
                var before = (long)epoch.GetValue(window)!;
                HeldWrite = NewHeld(); LastWrite = null;
                Task mutation = remove ? RemovePinAsync(window, 1, "collection", "committed")
                    : window.ToggleSidebarPinAsync(1, "collection", "committed", "Committed pin");
                await Until(() => LastWrite != null);
                api.InvalidateAccessContext();
                // A new-context read can still have captured the pre-commit map.
                HeldPins = NewHeld(); PinRead = false;
                var refresh = window.RefreshSidebarPinsAsync();
                await Until(() => PinRead);
                var heldRead = HeldPins; HeldPins = null;
                HeldWrite.SetResult(Json(new { })); HeldWrite = null;
                var canceled = false;
                try { await mutation; } catch (OperationCanceledException) { canceled = true; }
                Check(!canceled && (long)epoch.GetValue(window)! > before && window.IsSidebarPin(1, "collection", "committed") == !remove,
                    "acknowledged pin/unpin applies locally and advances write epoch across request-only invalidation");
                heldRead.SetResult(Json(new { value = snapshot }));
                await refresh; await Drain();
                Check(window.IsSidebarPin(1, "collection", "committed") == !remove,
                    "late new-context pre-commit snapshot cannot invert the acknowledged pin state");
            }
        }
        finally
        {
            HeldWrite?.TrySetResult(Json(new { })); HeldWrite = null;
            HeldPins?.TrySetResult(Json(new { value = Pins })); HeldPins = null;
            Pins = original; await window.RefreshSidebarPinsAsync(); await Drain(); LastWrite = null;
        }
    }

    internal static async Task RunDetachedAsync(MainWindow window, IServiceProvider provider)
    {
        var nav = (NavigationView)((FrameworkElement)window.Content).FindName("NavView");
        typeof(MainWindow).GetField("_playerPrewarmed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.ShowMainNavigation();
        await Until(() => Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"));
        var navigation = provider.GetRequiredService<NavigationService>();
        var originalApp = Nodes(nav).Single(n => n.Tag?.GetType().Name == "PluginAppNavTag");
        var beforeRestore = PluginReadCount;
        navigation.Navigate<SettingsPage>();
        var savedSidebar = typeof(MainWindow).GetField("_appSidebarItems", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Until(() => savedSidebar.GetValue(window) is object[]);
        navigation.Navigate<Page>();
        await Until(() => PluginReadCount > beforeRestore); await Drain();
        Check(Nodes(nav).Contains(originalApp), "returning from Settings revalidates unchanged routes without replacing their nodes");
        navigation.Navigate<SettingsPage>();
        await Until(() => savedSidebar.GetValue(window) is object[]);
        Check(((object[])savedSidebar.GetValue(window)!).OfType<NavigationViewItem>().Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"), "fixture establishes actual plugin in detached Settings app tree");
        HeldLibraries = NewHeld(); HeldPlugins = NewHeld();
        provider.GetRequiredService<AuthService>().SelectProfile("second", profile: new() { Id = "second", Name = "Second" }); window.ShowMainNavigation();
        var saved = (object[])savedSidebar.GetValue(window)!;
        Check(!saved.OfType<NavigationViewItem>().Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"), "identity reset retires plugin route from detached Settings app tree");
        navigation.Navigate<Page>(); await Drain();
        Check(!Nodes(nav).Any(n => n.Tag?.GetType().Name == "PluginAppNavTag"), "Settings return cannot restore outgoing plugin routes while new read is held");
        HeldLibraries.SetResult(Json(new { items = new[] { Lib(1, "Second viewer") } })); HeldLibraries = null;
        HeldPlugins.SetResult(Json(PluginData("Second viewer App"))); HeldPlugins = null;
        await Until(() => Nodes(nav).Any(n => Equals(n.Content, "Second viewer App"))); await Drain();
        Check(Nodes(nav).Any(n => Equals(n.Content, "Second viewer App")), "Settings return publishes current plugin route after replacement read");
        if (Failures.Count > 0) throw new InvalidOperationException("Detached sidebar failures: " + string.Join("; ", Failures));
    }
    // Current WebUI library-type icons, including mixed and the other spellings the server stores.
    // The actual sidebar nodes keep their identity while the library types change, and the libraries
    // are restored afterward so the remaining ordered checks see the state they expect.
    private static async Task CheckLibraryTypeIconsAsync(NavigationView nav, MainViewModel vm, CatalogApi catalog)
    {
        async Task<string[]> IconsFor(params string[] types)
        {
            Libraries = [Lib(2, "Renamed series", types[0]), Lib(1, "Renamed movies", types[1]), Lib(4, "Added", types[2])];
            Libraries[1].MetadataLanguage = "fr";
            catalog.InvalidateLibraryCache(); await vm.ReloadLibrariesAsync(); await Drain();
            return LibraryNodes(nav).Select(IconName).ToArray();
        }
        var mixed = await IconsFor("mixed", "ebooks", "podcast");
        Check(mixed.SequenceEqual(["layers", "book-open", "podcast"]), "mixed, ebooks and podcast libraries use their own sidebar icons: " + string.Join(",", mixed));
        var aliases = await IconsFor("movie", "tvshows", "manga");
        Check(aliases.SequenceEqual(["film", "tv", "book-marked"]), "movie, tvshows and manga library spellings use the current icons: " + string.Join(",", aliases));
        var fallback = await IconsFor("audiobook", "Show", "homevideos");
        Check(fallback.SequenceEqual(["book-headphones", "tv", "library"]), "audiobook and show spellings keep icons while an unknown type uses the generic library icon: " + string.Join(",", fallback));
        var restored = await IconsFor("audiobooks", "series", "movies");
        Libraries[2].Type = "movies";
        Check(restored.SequenceEqual(["book-headphones", "tv", "film"]), "restored library types return to the earlier icons: " + string.Join(",", restored));
    }
    private static NavigationViewItem currentPinContent(NavigationViewItem library) => (NavigationViewItem)library.MenuItems[0];
    private static object PluginData(string label) => new { items = new[] { new { id = 7, plugin_id = label, routes = new[] { new { path = "/fixture", navigable = true, navigation_kind = "user", navigation_label = label } } } } };
    private static string IconName(NavigationViewItem item) => Path.GetFileNameWithoutExtension(((Microsoft.UI.Xaml.Media.Imaging.SvgImageSource)((ImageIcon)item.Icon).Source).UriSource.AbsolutePath);
    private static TaskCompletionSource<HttpResponseMessage> NewHeld() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<HttpResponseMessage> CloneHeldAsync(Task<HttpResponseMessage> held)
    {
        var response = await held;
        return new(response.StatusCode) { Content = new StringContent(await response.Content.ReadAsStringAsync(), System.Text.Encoding.UTF8, "application/json") };
    }
    private static async Task Drain() { await Task.Delay(200); }
    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 200 && !ready(); i++) await Task.Delay(25); if (!ready()) throw new InvalidOperationException("Sidebar fixture state did not arrive."); }
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }), System.Text.Encoding.UTF8, "application/json") };
    internal static async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v2/auth/me") return Json(User);
        if (path == "/api/v2/user/libraries")
        { LibraryRead = true; LibraryReadCount++; return HeldLibraries != null ? await HeldLibraries.Task : Json(new { items = Libraries }); }
        if (path.Contains("sidebar_pins"))
        {
            if (request.Method == HttpMethod.Get)
            { PinRead = true; PinReadCount++; return HeldPins != null ? await HeldPins.Task : Json(new { value = Pins }); }
            LastWrite = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(LastWrite);
            Pins = doc.RootElement.GetProperty("value").Clone();
            return HeldWrite != null ? await HeldWrite.Task : Json(new { });
        }
        if (path == "/api/v2/settings/contract/capabilities")
            return Json(new { api_version = 1, manifest_revision = 22, client_families = new[] { "desktop", "web" }, supports_batched_effective = true, supports_idempotent_writes = true });
        if (path == "/api/v2/settings/plugins")
        {
            var held = HeldPlugins;
            Interlocked.Increment(ref PluginReadCount);
            return held != null ? await CloneHeldAsync(held.Task) : Json(PluginData("Fixture App"));
        }
        return Json(new { items = Array.Empty<object>(), settings = Array.Empty<object>(), sections = Array.Empty<object>(), devices = Array.Empty<object>(), providers = Array.Empty<object>() });
    }
}
