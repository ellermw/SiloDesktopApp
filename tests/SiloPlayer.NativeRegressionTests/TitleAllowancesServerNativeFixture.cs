using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;

/// <summary>Official #5951: a visible server collection allowed live for a restricted profile.</summary>
internal static partial class TitleAllowancesNativeFixture
{
    private const string ServerLiveText = "Ticked profiles can watch every title in this collection even if it is above their limit. Titles added as the collection updates are allowed too.";

    private static async Task ServerCollections(StackPanel parent, Wire wire, SiloApiClient client, AuthService auth)
    {
        auth.SelectProfile("primary", "fixture-proof", new() { Id = "primary", Name = "Primary", IsPrimary = true });
        wire.Capability = "available"; wire.ServerCollections = true; wire.ResetServerCollections();
        foreach (var (width, name) in new[] { (1440d, "wide"), (420d, "narrow") })
        {
            await ServerCard(parent, wire, client, width, name);
            await ServerAllowedList(parent, wire, client, auth, width, name);
        }
        await ServerHeroMenu(parent, wire);
        await OlderServer(parent, wire, client, auth);
        Program.Log("PASS native server collection allowances: hover card menu, live dialog PUT/DELETE and text, collection page menu, merged allowed list with counts/paused/stale retry, and an older server showing and sending nothing new.");
    }

    /// <summary>The app's page colour at a fixed width, so a captured piece reads as it does on a page.</summary>
    private static Border Host(FrameworkElement child, double width) => new() { Width = width, Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBackgroundBrush"], Child = child };

    private static async Task ServerCard(StackPanel parent, Wire wire, SiloApiClient client, double width, string name)
    {
        wire.ResetServerCollections();
        var page = new CollectionsPage { Width = width, Height = 900 }; parent.Children.Add(page); await Task.Delay(80);
        try
        {
            var card = (Border)Call(page, "BuildServerCollectionCard", null!, new ServerCollectionSummary { Id = "srv-new", Title = "New picks", ItemCount = 12 })!;
            var host = Host(card, width > 600 ? 200 : 140); parent.Children.Add(host); await Task.Delay(60);
            Button More() => Descendants(card).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "More for New picks");
            await Until(() => More().Visibility == Visibility.Visible);
            // Revealed by hover or focus only: keyboard focus stands in for the pointer.
            Check(More().Opacity == 0, "The server card menu is not hover-revealed.");
            More().Focus(FocusState.Programmatic); await Until(() => More().Opacity == 1);
            await MediaParityNativeFixture.CaptureAsync(host, $"server-collection-card-{name}.png");
            var menu = (MenuFlyout)More().Flyout; menu.ShowAt(More());
            await Until(() => menu.Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Allow for…"));
            var reads = wire.Reads.Count; var capabilityReads = wire.CapabilityReads;
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Could not retire the card's request context.");
            // The click can beat the context-change update; it still opens on the same card.
            Invoke(menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == "Allow for…"));
            var dialog = await FindDialog<AllowCollectionDialog>(parent);
            await Until(() => Descendants(dialog).OfType<CheckBox>().Any() && More().Visibility == Visibility.Visible);
            Check(wire.CapabilityReads > capabilityReads, "The retained card opened without revalidating the capability.");
            Check(Descendants(dialog).OfType<TextBlock>().Any(text => text.Text == ServerLiveText), "The server collection dialog lacks its own live explanation.");
            Check(Descendants(dialog).OfType<CheckBox>().Single().Tag is "above", "The dialog did not offer the limited profile.");
            Check(!Descendants(dialog).OfType<Button>().Any(button => Equals(button.Content, "Allow current titles")), "A server collection offered a one-time copy.");
            Check(Descendants(dialog).OfType<CheckBox>().Single().IsChecked == false, "A collection not yet allowed read as allowed.");
            Toggle(Descendants(dialog).OfType<CheckBox>().Single());
            await Until(() => wire.Writes.Contains("PUT /api/v2/profiles/above/allowed-server-collections/srv-new"));
            await Until(() => Descendants(dialog).OfType<CheckBox>().Single().IsChecked == true);
            Check(wire.Reads.Skip(reads).Any(path => path == "/api/v2/profiles/above/allowed-server-collections"), "The dialog did not read the allowed server collections.");
            Check(!wire.Reads.Skip(reads).Any(path => path.EndsWith("/allowed-collections", StringComparison.Ordinal)), "A server collection dialog read personal allowances.");
            await MediaParityNativeFixture.CaptureAsync(dialog, $"server-collection-allowance-{name}.png");
            // A refusal the server explains is a known outcome: nothing changed and the reason is shown.
            wire.ServerRefusal = "no_maturity_limits";
            Toggle(Descendants(dialog).OfType<CheckBox>().Single());
            await Until(() => Descendants(dialog).OfType<TextBlock>().Any(text => text.Text == "This profile has no rating or age limit to make an exception to."));
            Check(Descendants(dialog).OfType<CheckBox>().Single().IsChecked == true, "A refused removal changed the checkbox.");
            await MediaParityNativeFixture.CaptureAsync(dialog, $"server-collection-allowance-refused-{name}.png");
            wire.ServerRefusal = null;
            Toggle(Descendants(dialog).OfType<CheckBox>().Single());
            await Until(() => wire.Writes.Contains("DELETE /api/v2/profiles/above/allowed-server-collections/srv-new"));
            await Until(() => Descendants(dialog).OfType<CheckBox>().Single().IsChecked == false);

            var writes = wire.Writes.Count; capabilityReads = wire.CapabilityReads;
            wire.ServerCollections = false;
            client.InvalidateAccessContext();
            Toggle(Descendants(dialog).OfType<CheckBox>().Single());
            await Until(() => wire.CapabilityReads > capabilityReads && More().Visibility == Visibility.Collapsed);
            Check(wire.Writes.Count == writes, "The open dialog adopted the refreshed request context.");
            dialog.Hide(); await Task.Delay(60);
        }
        finally
        {
            wire.ServerCollections = true;
            parent.Children.Remove(page);
            foreach (var host in parent.Children.OfType<Border>().Where(border => border.Child is Border { Tag: ServerCollectionSummary }).ToArray()) parent.Children.Remove(host);
        }
    }

    private static async Task ServerAllowedList(StackPanel parent, Wire wire, SiloApiClient client, AuthService auth, double width, string name)
    {
        wire.ResetServerCollections();
        AllowedTitlesSection? section = null;
        var owner = new TitleAllowanceSession(client, auth.SelectedProfile, () => section?.IsLoaded == true);
        section = new AllowedTitlesSection(owner, "above") { Width = width }; var shown = Host(section, width); parent.Children.Add(shown);
        try
        {
            await Until(() => section.IsLoaded);
            Check(await owner.LoadAsync() && owner.ServerCollectionsAvailable, "The capability did not offer server collections.");
            await section.LoadAsync();
            bool HasText(string text) => Descendants(section).OfType<TextBlock>().Any(block => block.Text == text);
            Check(HasText("Server collection · 3 titles"), "A live server collection lacks its count line.");
            Check(HasText("Server collection · 5 titles · Paused: this server collection is hidden"), "A hidden server collection is not shown paused.");
            Check(HasText("Staff picks") && HasText("Hidden list"), "The server collection names are missing.");
            var order = Descendants(section).OfType<Button>().Where(button => Equals(button.Content, "Stop allowing")).Select(button => button.Tag as string)
                .Where(tag => tag is "srv-live" or "srv-paused" or "paused").ToArray();
            Check(order.SequenceEqual(["srv-live", "srv-paused", "paused"]), "The merged list is not newest allowance first: " + string.Join(",", order));
            await MediaParityNativeFixture.CaptureAsync(shown, $"server-collection-allowed-list-{name}.png");

            // A failed server list read keeps what was shown, says it may be out of date, and Retry reads again.
            var retry = Field<Button>(section, "_collectionRetry");
            wire.FailServerCollections = true;
            await section.LoadAsync();
            await Until(() => HasText("The allowed collections may be out of date.") && retry.Visibility == Visibility.Visible);
            Check(HasText("Server collection · 3 titles"), "A failed refresh dropped the server collections already shown.");
            await MediaParityNativeFixture.CaptureAsync(shown, $"server-collection-allowed-list-stale-{name}.png");
            wire.FailServerCollections = false; Click(retry);
            await Until(() => !HasText("The allowed collections may be out of date.") && retry.Visibility == Visibility.Collapsed);

            Click(Descendants(section).OfType<Button>().Single(button => Equals(button.Content, "Stop allowing") && Equals(button.Tag, "srv-live")));
            await Until(() => wire.Writes.Contains("DELETE /api/v2/profiles/above/allowed-server-collections/srv-live"));
            await Until(() => !HasText("Server collection · 3 titles"));
            Check(HasText("Server collection · 5 titles · Paused: this server collection is hidden"), "Removing one server collection changed another.");
            Click(Descendants(section).OfType<Button>().Single(button => Equals(button.Content, "Stop allowing") && Equals(button.Tag, "srv-paused")));
            await Until(() => wire.Writes.Contains("DELETE /api/v2/profiles/above/allowed-server-collections/srv-paused"));
            await Until(() => !HasText("Server collection · 5 titles · Paused: this server collection is hidden"));
        }
        finally { parent.Children.Remove(shown); }
    }

    private static async Task ServerHeroMenu(StackPanel parent, Wire wire)
    {
        wire.ResetServerCollections();
        var page = new CollectionBrowsePage { Width = 900, Height = 700 }; parent.Children.Add(page); await Task.Delay(80);
        try
        {
            var args = new CollectionBrowsePage.NavArgs { CollectionId = "srv-new", Title = "New picks", IsUserCollection = false, LibraryId = 1 };
            var client = Field<SiloApiClient>(page, "_apiClient");
            var cts = new CancellationTokenSource();
            var scopeType = typeof(CollectionBrowsePage).GetNestedType("HeroScope", BindingFlags.NonPublic)!;
            Set(page, "_isNavigated", true); Set(page, "_navigationGeneration", 1); Set(page, "_currentArgs", args);
            Set(page, "_hero", Activator.CreateInstance(scopeType, args, 1, client.CaptureContext(), cts)!);
            Call(page, "UpdateMoreMenu", new CollectionPageAccess(CollectionPageAccessKind.ReadOnly));
            var more = (Button)page.FindName("CollectionMoreButton");
            // No library page and no personal entry: only the allowance makes the menu, once the visit knows the server offers it.
            await Until(() => more.Visibility == Visibility.Visible && more.Flyout is MenuFlyout menu && Actions(menu.Items).Any(item => item.Text == "Allow for…"));
            var flyout = (MenuFlyout)more.Flyout; flyout.ShowAt(more);
            Invoke(Actions(flyout.Items).Single(item => item.Text == "Allow for…"));
            var dialog = await FindDialog<AllowCollectionDialog>(parent);
            await Until(() => Descendants(dialog).OfType<CheckBox>().Any());
            Toggle(Descendants(dialog).OfType<CheckBox>().Single());
            await Until(() => wire.Writes.Contains("PUT /api/v2/profiles/above/allowed-server-collections/srv-new"));
            dialog.Hide(); await Task.Delay(60);
        }
        finally { parent.Children.Remove(page); }
    }

    private static async Task OlderServer(StackPanel parent, Wire wire, SiloApiClient client, AuthService auth)
    {
        foreach (var omitted in new[] { false, true })
        {
            wire.ResetServerCollections(); wire.ServerCollections = false; wire.OmitServerCollections = omitted;
            var mark = wire.Reads.Count; var writes = wire.Writes.Count;
            var page = new CollectionsPage { Width = 900, Height = 900 }; parent.Children.Add(page); await Task.Delay(80);
            AllowedTitlesSection? section = null; Border? shown = null;
            try
            {
                // The wire answers at once, so the capability is read while the card is being built.
                var reads = wire.CapabilityReads;
                var card = (Border)Call(page, "BuildServerCollectionCard", null!, new ServerCollectionSummary { Id = "srv-new", Title = "New picks", ItemCount = 12 })!;
                parent.Children.Add(card);
                await Until(() => wire.CapabilityReads > reads);
                await Task.Delay(200);
                Check(!Descendants(card).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "More for New picks" && button.Visibility == Visibility.Visible),
                    "An older server was offered the server collection menu.");

                var owner = new TitleAllowanceSession(client, auth.SelectedProfile, () => section?.IsLoaded == true);
                section = new AllowedTitlesSection(owner, "above"); shown = Host(section, 900); parent.Children.Add(shown);
                await Until(() => section.IsLoaded);
                Check(await owner.LoadAsync() && !owner.ServerCollectionsAvailable, "An older server reported server collections.");
                await section.LoadAsync();
                Check(wire.Reads.Skip(mark).Any(path => path.EndsWith("/allowed-collections", StringComparison.Ordinal)), "The personal allowed collections were not read.");
                Check(!wire.Reads.Skip(mark).Any(path => path.Contains("allowed-server-collections")), "An older server was sent an allowed server collections read.");
                Check(!Descendants(section).OfType<TextBlock>().Any(block => block.Text.StartsWith("Server collection")), "An older server's list shows server collections.");
                Check(wire.Writes.Count == writes, "An older server was sent a write.");
                if (!omitted) await MediaParityNativeFixture.CaptureAsync(shown, "server-collection-older-server.png");
            }
            finally
            {
                if (shown != null) parent.Children.Remove(shown);
                foreach (var card in parent.Children.OfType<Border>().Where(border => border.Tag is ServerCollectionSummary).ToArray()) parent.Children.Remove(card);
                parent.Children.Remove(page); wire.ServerCollections = true; wire.OmitServerCollections = false;
            }
        }
    }
}
