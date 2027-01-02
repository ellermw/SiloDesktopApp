using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Services;
using SiloPlayer.Views.Dialogs;

internal static partial class SettingsLocalizationNativeFixture
{
    private static readonly string[] ReviewLanguages13 = ["de", "ar", "ja", "en"];
    private static async Task ReviewThirteenth(StackPanel parent, Wire wire, SiloApiClient client)
    {
        wire.ReviewThirteenthCase = true;
        try
        {
            var refresh = new RefreshMetadataDialog(_ => Task.CompletedTask) { XamlRoot = parent.XamlRoot };
            await OpenReviewDialog(refresh, async () =>
            {
                await Settle(refresh);
                var close = Descendants(refresh).OfType<Button>().Single(button => Localized.GetName(button) == "web.ui.close");
                foreach (var language in ReviewLanguages13)
                {
                    Apply(language); await Settle(refresh);
                    Check(AutomationProperties.GetName(close) == AppStrings.Get("web.ui.close") && Equals(ToolTipService.GetToolTip(close), AppStrings.Get("web.ui.close")), "Refresh metadata close name/tooltip did not refresh: " + language + "; name=" + AutomationProperties.GetName(close) + "; tip=" + ToolTipService.GetToolTip(close) + "; loaded=" + close.IsLoaded + "; tooltip-key=" + Localized.GetToolTip(close) + "; runtime=" + typeof(RefreshMetadataDialog).Assembly.Location);
                }
            });
            await ReviewImageGallery13(parent, wire);
            await ReviewCollectionPending13(parent, wire, client);
            await ReviewCollectionOwner13(parent, wire, client);
            await ReviewHistoryPaging13(parent, wire);
            await ReviewHomeRowCommands13(parent);
        }
        finally { wire.ReviewThirteenthCase = false; Apply("en"); await Settle(parent); }
        Program.Log("PASS thirteenth review: live metadata close/gallery controls, held collection write, history loading/retry/recovery and actual Home-row add/edit forms localize en/de/ar/ja without lost drafts/selections or extra API work.");
    }

    private static async Task ReviewImageGallery13(StackPanel parent, Wire wire)
    {
        foreach (var mode in new[] { "cards", "empty", "failed", "season" })
        {
            wire.ImageCase = mode == "season" ? "empty" : mode;
            var dialog = new EditMetadataDialog(new() { ContentId = "review-images", Type = mode == "season" ? "season" : "movie", Title = "Raw item 日本語" }) { XamlRoot = parent.XamlRoot };
            await OpenReviewDialog(dialog, async () =>
            {
                Invoke(dialog, "ShowSection", "images"); await Settle(dialog);
                var images = Field<Dictionary<string, StackPanel>>(dialog, "_sections")["images"];
                await Until(() => Descendants(images).OfType<TextBlock>().Any(text => Localized.GetText(text) == (mode == "failed" ? "web.item.images.loadFailed" : mode == "cards" ? "web.item.images.current" : "web.item.images.noImages")));
                var input = Field<Dictionary<string, TextBox>>(dialog, "_textInputs")["title"]; input.Text = "Unsaved image draft";
                var cards = Descendants(images).OfType<Button>().Where(button => button.Tag is "fixture-current" or "fixture-new").ToArray();
                var apply = images.Children.OfType<Button>().Single();
                var reads = wire.ImageReads;
                if (mode == "cards") Click(cards.Single(card => Equals(card.Tag, "fixture-new")));
                foreach (var language in ReviewLanguages13)
                {
                    Apply(language); await Settle(dialog);
                    foreach (var key in new[] { "immediateNotice", mode == "season" ? "seasonNotice" : mode == "failed" ? "loadFailed" : mode == "cards" ? "current" : "noImages" })
                        Check(Descendants(images).OfType<TextBlock>().Any(text => text.Text == AppStrings.Get("web.item.images." + key)), "Gallery label did not refresh: " + key + "/" + language);
                    foreach (var tab in Descendants(images).OfType<Button>().Where(button => button.Tag is "poster" or "backdrop" or "logo"))
                        Check(Equals(tab.Content, AppStrings.Get("web.item.images." + (tab.Tag is "poster" ? "posters" : tab.Tag is "backdrop" ? "backdrops" : "logos"))), "Image tab stayed in old language.");
                    var toggle = Descendants(images).OfType<ToggleButton>().Single();
                    Check(Equals(toggle.Content, AppStrings.Get("web.item.images.textless")), "Textless toggle did not refresh.");
                    Check(input.Text == "Unsaved image draft" && wire.ImageReads == reads, "Image locale update lost draft or reloaded data.");
                    if (mode == "cards")
                    {
                        Check(cards.SequenceEqual(Descendants(images).OfType<Button>().Where(button => button.Tag is "fixture-current" or "fixture-new")), "Image cards rebuilt on locale update.");
                        Check(apply.IsEnabled && Equals(apply.Content, AppStrings.Get("web.item.images.applyPoster")), "Image selection/apply label did not survive locale update: " + language + "; enabled=" + apply.IsEnabled + "; content=" + apply.Content + "; expected=" + AppStrings.Get("web.item.images.applyPoster"));
                        var expectedWarning = AppStrings.Get("web.item.images.providerErrors", new Dictionary<string, object?> { ["providers"] = "TMDB" });
                        Check(Descendants(images).OfType<TextBlock>().Any(text => text.Text == expectedWarning), "Provider warning did not refresh.");
                    }
                }
                if (mode == "cards")
                {
                    wire.ImageWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    try
                    {
                        Click(apply); await Until(() => wire.ImageWrites > 0 && Field<bool>(dialog, "_imagePending"));
                        foreach (var language in ReviewLanguages13)
                        {
                            Apply(language); await Settle(dialog);
                            Check(Equals(apply.Content, AppStrings.Get("web.item.dialog.applying")) && !apply.IsEnabled, "Applying label/state did not refresh.");
                            Check(wire.ImageWrites == 1 && wire.ImageReads == reads, "Locale change dispatched extra image work.");
                        }
                    }
                    finally { wire.ImageWrite.TrySetResult(new(HttpStatusCode.ServiceUnavailable)); }
                    await Until(() => !Field<bool>(dialog, "_imagePending"));
                    Check(apply.IsEnabled && Equals(apply.Content, AppStrings.Get("web.item.images.applyPoster")), "Failed apply lost selected image or command.");
                    ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(Descendants(images).OfType<ToggleButton>().Single()).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle)).Toggle(); await Settle(dialog);
                    foreach (var language in ReviewLanguages13)
                    {
                        Apply(language); await Settle(dialog);
                        Check(Descendants(images).OfType<TextBlock>().Any(text => text.Text == AppStrings.Get("web.item.images.noTextless")), "Textless empty-state did not refresh.");
                    }
                }
            });
        }
    }

    private static async Task CheckPickerDismissalBlocked(AddToCollectionDialog dialog, string stage)
    {
        bool? canceled = null;
        void Observe(ContentDialog sender, ContentDialogClosingEventArgs args) => canceled = args.Cancel;
        dialog.Closing += Observe;
        try
        {
            dialog.Hide();
            await Until(() => canceled.HasValue);
            Check(canceled == true && dialog.IsLoaded, $"Picker allowed dismissal during {stage}.");
        }
        finally { dialog.Closing -= Observe; }
    }

    private static async Task ReviewCollectionPending13(StackPanel parent, Wire wire, SiloApiClient client)
    {
        var dialog = new AddToCollectionDialog("review-title", "Raw item 日本語") { XamlRoot = parent.XamlRoot };
        await OpenReviewDialog(dialog, async () =>
        {
            var rows = (ItemsRepeater)dialog.FindName("GroupsPanel");
            var search = (TextBox)dialog.FindName("CollectionSearch");
            await Until(() => rows.TryGetElement(0) is CheckBox && search.IsLoaded);
            Check(rows.ItemsSourceView.Count == 1 && dialog.CloseButtonText == AppStrings.Get("common.done"),
                "Other profiles, nameless or automatic collections must not be offered.");
            await MediaParityNativeFixture.CaptureAsync((Grid)dialog.Content, "membership-list.png");
            search.Text = "missing";
            await Until(() => rows.ItemsSourceView.Count == 0 && ((TextBlock)dialog.FindName("NoMatches")).Visibility == Visibility.Visible);
            search.Text = "  RAW coll  ";
            await Until(() => rows.TryGetElement(0) is CheckBox);
            var choice = (CheckBox)rows.TryGetElement(0);
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Could not simulate a reconnect.");
            var reads = wire.MembershipReads;
            wire.MembershipReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.CollectionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                choice.IsChecked = true;
                await Until(() => wire.MembershipReads == reads + 1);
                await CheckPickerDismissalBlocked(dialog, "membership revalidation");
                wire.MembershipReadGate.TrySetResult();
                await Until(() => wire.CollectionWrites == 1);
                choice.IsChecked = false;
                Check(choice.IsChecked == true && wire.CollectionWrites == 1, "Double toggle during a write.");
                foreach (var language in ReviewLanguages13)
                {
                    Apply(language); await Settle(dialog);
                    Check(AutomationProperties.GetHelpText(choice) == AppStrings.Get("web.collections.manual.saving") &&
                        choice.IsEnabled && choice.IsChecked == true && search.IsEnabled && wire.CollectionWrites == 1,
                        $"Pending membership changed or lost its accessible saving label in {language}.");
                }
                search.Text = "missing";
                await Until(() => rows.ItemsSourceView.Count == 0);
                await CheckPickerDismissalBlocked(dialog, "a filtered-out membership save");
            }
            finally
            {
                wire.MembershipReadGate.TrySetResult();
                wire.CollectionWrite.TrySetResult(new(HttpStatusCode.ServiceUnavailable));
            }
            var status = (TextBlock)dialog.FindName("StatusText");
            await Until(() => status.Visibility == Visibility.Visible && status.Text.Contains(wire.CollectionName));
            search.Text = "  RAW coll  ";
            await Until(() => rows.TryGetElement(0) is CheckBox { IsChecked: false });
            choice = (CheckBox)rows.TryGetElement(0);
            client.InvalidateAccessContext();
            var beforeRead = client.CaptureContext();
            wire.OnMembershipRead = () => client.InvalidateAccessContext();
            try
            {
                choice.IsChecked = true;
                await Until(() => !client.IsCurrentContext(beforeRead) && choice.IsChecked == false);
                Check(wire.CollectionWrites == 1 && search.Text == "  RAW coll  " && search.IsEnabled,
                    "Interrupted membership read sent a write or lost the query and selection.");
            }
            finally { wire.OnMembershipRead = null; }
            wire.CollectionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try { choice.IsChecked = true; await Until(() => wire.CollectionWrites == 2); }
            finally { wire.CollectionWrite.TrySetResult(new(HttpStatusCode.NoContent)); }
            await Until(() => AutomationProperties.GetHelpText(choice) != AppStrings.Get("web.collections.manual.saving"));
            Check(choice.IsChecked == true && dialog.IsLoaded, "Successful add should keep the dialog and tick.");
        });
        Program.Log("PASS: immediate save, duplicate press, hidden failure, localization and reconnect before retry.");
        await ReviewCollectionChanges(parent, wire, client);
        await ReviewConcurrentFailures(parent, wire);
    }

    private static async Task ReviewCollectionChanges(StackPanel parent, Wire wire, SiloApiClient client)
    {
        var dialog = new AddToCollectionDialog("review-title", "Raw item") { XamlRoot = parent.XamlRoot };
        var writes = wire.CollectionWrites;
        var original = wire.CollectionName;
        wire.CollectionShared = false;
        try
        {
            await OpenReviewDialog(dialog, async () =>
            {
                var rows = (ItemsRepeater)dialog.FindName("GroupsPanel");
                var status = (TextBlock)dialog.FindName("StatusText");
                await Until(() => rows.TryGetElement(0) is CheckBox);
                wire.CollectionShared = true;
                client.InvalidateAccessContext();
                ((CheckBox)rows.TryGetElement(0)).IsChecked = true;
                await Until(() => status.Text.Contains(original) && rows.TryGetElement(0) is CheckBox { IsChecked: false } box &&
                    ((Border)((Grid)box.Content).FindName("Shared")).Visibility == Visibility.Visible);
                wire.CollectionName = "Renamed";
                client.InvalidateAccessContext();
                ((CheckBox)rows.TryGetElement(0)).IsChecked = true;
                await Until(() => rows.TryGetElement(0) is CheckBox { IsChecked: false } box && AutomationProperties.GetName(box) == wire.CollectionName);
                Check(wire.CollectionWrites == writes, "A sharing or name change did not require confirmation.");
                wire.CollectionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.CollectionWrite.SetResult(new(HttpStatusCode.NoContent));
                ((CheckBox)rows.TryGetElement(0)).IsChecked = true;
                await Until(() => wire.CollectionWrites == writes + 1 && dialog.CloseButtonText == AppStrings.Get("common.done"));
                wire.CollectionEmpty = true;
                client.InvalidateAccessContext();
                ((CheckBox)rows.TryGetElement(0)).IsChecked = false;
                await Until(() => rows.ItemsSourceView.Count == 0 && status.Text.Contains(wire.CollectionName));
                Check(wire.Deletes == 0 && ((TextBlock)dialog.FindName("InCollections")).Text ==
                    AppStrings.Get("web.collections.copy.inCollections", new Dictionary<string, object?> { ["count"] = 0, ["count_text"] = 0 }),
                    "Unavailable collection was written or retained in the membership count.");
            });
        }
        finally { wire.CollectionName = original; wire.CollectionShared = true; wire.CollectionEmpty = false; }
    }

    private static async Task ReviewConcurrentFailures(StackPanel parent, Wire wire)
    {
        var dialog = new AddToCollectionDialog("review-title", "Raw item") { XamlRoot = parent.XamlRoot };
        var writes = wire.CollectionWrites;
        wire.ManyCollections = true;
        await OpenReviewDialog(dialog, async () =>
        {
            var rows = (ItemsRepeater)dialog.FindName("GroupsPanel");
            var search = (TextBox)dialog.FindName("CollectionSearch");
            var status = (TextBlock)dialog.FindName("StatusText");
            wire.CollectionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.SecondWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await Until(() => rows.TryGetElement(1) is CheckBox);
                ((CheckBox)rows.TryGetElement(0)).IsChecked = true;
                ((CheckBox)rows.TryGetElement(1)).IsChecked = true;
                await Until(() => wire.CollectionWrites == writes + 2);
                search.Text = "missing";
                await Until(() => rows.ItemsSourceView.Count == 0);
                wire.SecondWrite.SetResult(new(HttpStatusCode.ServiceUnavailable));
                await Until(() => status.Text.Contains("Weekend 2"));
                wire.CollectionWrite.SetResult(new(HttpStatusCode.ServiceUnavailable));
                await Until(() => status.Text.Contains("Weekend 1") && status.Text.Contains("Weekend 2"));
                search.Text = "";
                await Until(() => rows.TryGetElement(0) is CheckBox { IsChecked: false });
                wire.CollectionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ((CheckBox)rows.TryGetElement(0)).IsChecked = true;
                await Until(() => wire.CollectionWrites == writes + 3);
                Check(!status.Text.Contains("Weekend 1") && status.Text.Contains("Weekend 2"), "Retry cleared the wrong error.");
            }
            finally
            {
                wire.ManyCollections = false;
                wire.CollectionWrite.TrySetResult(new(HttpStatusCode.NoContent));
                wire.SecondWrite.TrySetCanceled();
            }
        });
    }

    private static async Task ReviewCollectionOwner13(StackPanel parent, Wire wire, SiloApiClient client)
    {
        foreach (var reply in new HttpStatusCode?[] { null, HttpStatusCode.NoContent, HttpStatusCode.ServiceUnavailable })
        {
            var dialog = new AddToCollectionDialog("review-title", "Raw item") { XamlRoot = parent.XamlRoot };
            var added = 0;
            dialog.MembershipChanged += () => added++;
            var writes = wire.CollectionWrites;
            wire.CollectionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await OpenReviewDialog(dialog, async () =>
                {
                    var rows = (ItemsRepeater)dialog.FindName("GroupsPanel");
                    await Until(() => rows.TryGetElement(0) is CheckBox);
                    var choice = (CheckBox)rows.TryGetElement(0);
                    if (reply == null) client.SetProfile("secondary");
                    choice.IsChecked = true;
                    if (reply.HasValue)
                    {
                        try
                        {
                            await Until(() => wire.CollectionWrites == writes + 1);
                            client.SetProfile("secondary");
                        }
                        finally { wire.CollectionWrite.TrySetResult(new(reply.Value)); }
                    }
                    var status = (TextBlock)dialog.FindName("StatusText");
                    await Until(() => rows.ItemsSource == null && status.Visibility == Visibility.Visible);
                    Check(!((Button)dialog.FindName("CreateButton")).IsEnabled && added == 0 &&
                        wire.CollectionWrites == writes + (reply.HasValue ? 1 : 0),
                        "A retired collection picker wrote, notified the new viewer or restored editing.");
                });
            }
            finally
            {
                wire.CollectionWrite.TrySetCanceled();
                client.SetProfile("primary");
            }
        }
        Program.Log("PASS: profile switch before, during successful and during failed membership saves.");
    }

    private static async Task ReviewCollectionScrolling(StackPanel parent, Wire wire)
    {
        wire.ManyCollections = true;
        var dialog = new AddToCollectionDialog("review-title", "Raw item") { XamlRoot = parent.XamlRoot };
        var writes = wire.CollectionWrites;
        await OpenReviewDialog(dialog, async () =>
        {
            var rows = (ItemsRepeater)dialog.FindName("GroupsPanel");
            var scroller = (ScrollViewer)dialog.FindName("CollectionsScroller");
            var search = (TextBox)dialog.FindName("CollectionSearch");
            await Until(() => scroller.ScrollableHeight > 0 && rows.TryGetElement(0) is CheckBox { IsChecked: false });
            Check(rows.TryGetElement(89) == null, "The picker realized the whole list before scrolling.");
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            await Until(() => rows.TryGetElement(89) is CheckBox { IsChecked: true });
            search.Text = "Weekend 90";
            await Until(() => rows.ItemsSourceView.Count == 1 && rows.TryGetElement(0) is CheckBox { IsChecked: true });
            search.Text = "Weekend 11";
            await Until(() => rows.TryGetElement(0) is CheckBox { IsChecked: false });
            Check(wire.CollectionWrites == writes && wire.Deletes == 1, "Recycled rows wrote a membership while filtering.");
        });
        Program.Log("PASS: a virtualized list of 90 collections scrolls and filters without changing membership.");
    }

    private static async Task ReviewCollectionCreate(StackPanel parent, Wire wire)
    {
        wire.AlreadyMember = true;
        var existing = new AddToCollectionDialog("review-title", "Raw item") { XamlRoot = parent.XamlRoot };
        await OpenReviewDialog(existing, async () =>
        {
            var rows = (ItemsRepeater)existing.FindName("GroupsPanel");
            await Until(() => rows.TryGetElement(0) is CheckBox { IsChecked: true });
            var choice = (CheckBox)rows.TryGetElement(0);
            choice.IsChecked = false;
            await Until(() => wire.Deletes == 1 && AutomationProperties.GetHelpText(choice) != AppStrings.Get("web.collections.manual.saving") &&
                ((TextBlock)existing.FindName("InCollections")).Text ==
                AppStrings.Get("web.collections.copy.inCollections", new Dictionary<string, object?> { ["count"] = 0, ["count_text"] = 0 }));
        });
        wire.RejectList = wire.CollectionEmpty = true;
        var dialog = new AddToCollectionDialog("review-title", "Raw item") { XamlRoot = parent.XamlRoot };
        var changes = 0;
        dialog.MembershipChanged += () => changes++;
        await OpenReviewDialog(dialog, async () =>
        {
            await Until(() => ((TextBlock)dialog.FindName("EmptyText")).Visibility == Visibility.Visible);
            wire.RejectList = false;
            Click((Button)dialog.FindName("ReloadButton"));
            var input = (TextBox)dialog.FindName("NewName");
            var create = (Button)dialog.FindName("CreateButton");
            await Until(() => input.IsLoaded && ((StackPanel)dialog.FindName("FirstCollection")).Visibility == Visibility.Visible);
            input.Text = "   ";
            Check(!create.IsEnabled, "A blank name can be submitted.");
            input.Text = " Weekend ";
            await Until(() => create.IsEnabled);
            await MediaParityNativeFixture.CaptureAsync((Grid)dialog.Content, "membership-empty.png");
            var ime = SiloPlayer.Helpers.ImeCompositionGuard.For(input) ?? throw new InvalidOperationException("Missing name IME guard.");
            ime.Start();
            ime.End();
            Check(ime.ShouldIgnoreKey((int)Windows.System.VirtualKey.Enter) && !ime.ShouldIgnoreKey((int)Windows.System.VirtualKey.Enter) &&
                wire.Creates == 0, "Conversion Enter was not reserved for the IME exactly once.");
            wire.CreateGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.CreatedAddGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Click(create);
                await Until(() => wire.Creates == 1);
                await CheckPickerDismissalBlocked(dialog, "collection creation");
                wire.CreateGate.TrySetResult();
                await Until(() => wire.CreatedAdds == 1);
                await CheckPickerDismissalBlocked(dialog, "the first add to a new collection");
            }
            finally
            {
                wire.CreateGate.TrySetResult();
                wire.CreatedAddGate.TrySetResult();
            }
            await Until(() => ((StackPanel)dialog.FindName("Recovery")).Visibility == Visibility.Visible);
            Check(wire.Creates == 1 && wire.CreatedAdds == 1 && changes == 0 && !create.IsEnabled, "Create failure recovery was not isolated to the item.");
            Click((Button)dialog.FindName("RetryAdd"));
            await Until(() => changes == 1 && ((ItemsRepeater)dialog.FindName("GroupsPanel")).TryGetElement(0) is CheckBox { IsChecked: true });
            Check(wire.Creates == 1 && wire.CreatedAdds == 2 && input.Text == "" &&
                ((ItemsRepeater)dialog.FindName("GroupsPanel")).TryGetElement(0) is CheckBox { IsChecked: true },
                "Retry must add to the same new collection exactly once.");
        });
        Program.Log("PASS: initial tick, remove, load retry, create in empty state and retry only the failed add.");
    }

    private static async Task ReviewHistoryPaging13(StackPanel parent, Wire wire)
    {
        wire.HistoryReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new PlayHistoryDialog("review-history") { XamlRoot = parent.XamlRoot };
        await OpenReviewDialog(dialog, async () =>
        {
            var more = Field<Button>(dialog, "_more"); await Until(() => wire.HistoryReads > 0);
            foreach (var language in ReviewLanguages13)
            {
                Apply(language); await Settle(dialog);
                Check(Equals(more.Content, AppStrings.Get("web.common.ui.loadMore.loading")) && !more.IsEnabled, "Pending history paging label/state did not refresh.");
            }
            wire.HistoryReply.TrySetResult(new(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[],\"page\":{\"has_more\":true,\"next_cursor\":\"first\"}}") }); wire.HistoryReply = null;
            await Until(() => !Field<bool>(dialog, "_loading"));
            foreach (var language in ReviewLanguages13)
            {
                Apply(language); await Settle(dialog);
                Check(Equals(more.Content, AppStrings.Get("web.common.ui.loadMore.button")), "History Load more did not refresh.");
            }
            wire.HistoryFails = true; Click(more); await Until(() => !Field<bool>(dialog, "_loading") && Field<bool>(dialog, "_retry"));
            foreach (var language in ReviewLanguages13)
            {
                Apply(language); await Settle(dialog);
                Check(Equals(more.Content, AppStrings.Get("common.retry")) && more.IsEnabled, "History retry label/state did not refresh.");
            }
            wire.HistoryFails = false; Click(more); await Until(() => !Field<bool>(dialog, "_loading") && !Field<bool>(dialog, "_retry"));
            Check(Equals(more.Content, AppStrings.Get("web.common.ui.loadMore.button")) && wire.HistoryReads == 3, "Successful retry did not restore Load more or dispatched extra reads.");
        });
    }

    private static async Task ReviewHomeRowCommands13(StackPanel parent)
    {
        foreach (var editing in new[] { false, true })
        {
            var section = editing ? new SettingsSectionEntry { Id = "raw-row", SectionType = "recently_added", Title = "Raw row", IsCustom = true } : null;
            var pending = RecipeGalleryDialog.ShowEditorAsync(parent.XamlRoot, new RecipeCatalogResponse(), section);
            Grid? form = null;
            await Until(() => (form = VisualTreeHelper.GetOpenPopupsForXamlRoot(parent.XamlRoot).SelectMany(popup => Descendants(popup.Child)).OfType<Grid>().SingleOrDefault(grid => grid.Name == "HomeRowForm")) != null);
            try
            {
                await Settle(form!);
                await Until(() => Descendants(form!).OfType<TextBox>().Any(box => Localized.GetHeader(box) == "web.home.addRow.form.rowName"));
                var name = Descendants(form!).OfType<TextBox>().Single(box => Localized.GetHeader(box) == "web.home.addRow.form.rowName"); name.Text = "Unsaved raw row 日本語";
                var header = form!.Children.OfType<TextBlock>().First();
                var buttons = Descendants(form).OfType<Button>().Where(button => button.Parent is StackPanel panel && panel.Children.Count == 2 && panel.Children.All(child => child is Button)).ToArray();
                var save = buttons.Single(button => Localized.GetContent(button) != "common.cancel");
                foreach (var language in ReviewLanguages13)
                {
                    Apply(language); await Settle(form);
                    Check(header.Text == AppStrings.Get(editing ? "web.home.addRow.editRow" : "web.home.addRow.addRow"), "Home-row heading did not refresh.");
                    Check(Equals(save.Content, AppStrings.Get(editing ? "web.home.addRow.save" : "web.home.addRow.addRow")), "Home-row command did not refresh.");
                    Check(name.Text == "Unsaved raw row 日本語", "Home-row locale update discarded draft.");
                }
                Click(save);
                var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Check(result?.Title == "Unsaved raw row 日本語", "Home-row result changed raw saved title.");
            }
            finally
            {
                if (!pending.IsCompleted)
                {
                    var cancel = Descendants(form!).OfType<Button>().Single(button => Localized.GetContent(button) == "common.cancel"); Click(cancel); await pending;
                }
            }
        }
    }
}
