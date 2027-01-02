using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;
using Windows.Graphics.Imaging;
using Windows.Storage;

// Shares only the enclosing fixture's strictly fake service scope and Window.
internal static partial class AccountAdvancedNativeFixture
{
    internal static async Task RunAsync(Frame frame, SettingsPage page, SettingsViewModel vm, State wire)
    {
        var selected = Environment.GetEnvironmentVariable("SILO_ACCOUNT_ADVANCED_CASE");
        if (selected is null or "devices") await DevicesAsync(frame, page, wire);
        if (selected is null or "profile") await ProfileAsync(frame, wire);
        if (selected is null or "tour") await TourAsync(frame, wire);
        if (selected is null or "recipe") await RecipeAsync(frame);
        if (selected is null or "plugins") await PluginsAsync(frame, page, vm);
        if (selected is null or "overlays") await OverlaysAsync(frame, page, wire);
        if (selected is null or "languages") await LanguagesAsync(vm, wire);
        if (selected is null or "home-import") await HomeImportAsync(frame, page, vm, wire);
        if (selected is "home-layout-baseline") await HomeLayoutBaselineAsync(frame, page, vm, wire);
        if (selected is null or "home-save") await HomeSaveAsync(frame, page, vm, wire);
        if (selected is null or "profile-layout") await ProfileLayoutAsync(frame);
    }
    private static async Task ProfileLayoutAsync(Frame frame)
    {
        frame.Width = 900; await Layout(frame);
        var editor = typeof(ProfileEditorDialog).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([frame.XamlRoot, new Profile { Id = "fixture", Name = "Primary", IsPrimary = true }, Array.Empty<Library>(), false, App.Services.GetRequiredService<AuthApi>(), true, false, false]);
        var dialog = (ContentDialog)Read(editor, "_dialog")!;
        // The farm pictures of a server that offers them; this fixture serves none, so the tiles show their labels.
        editor.GetType().GetMethod("ConfigureFarmAvatars", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, [true]);
        var showing = dialog.ShowAsync(); await Until(() => All<Button>(dialog).Any(button => button.Name == "CloseButton"));
        var farm = Read(editor, "_avatarPicker")!;
        var picker = (StackPanel)farm.GetType().GetProperty("Root", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(farm)!;
        var presets = picker.Children.OfType<Grid>().Single();
        foreach (var width in new[] { 900, 460 })
        {
            frame.Width = width; await Layout(frame);
            var client = ((Window)frame.Tag).AppWindow.ClientSize;
            Program.Log($"TRACE Profile responsive requested={width}x740, WindowClient={client.Width}x{client.Height}, Frame={frame.ActualWidth}x{frame.ActualHeight}, FrameXamlRoot={frame.XamlRoot.Size.Width}x{frame.XamlRoot.Size.Height}, DialogXamlRoot={dialog.XamlRoot.Size.Width}x{dialog.XamlRoot.Size.Height}, DialogRender={dialog.ActualWidth}x{dialog.ActualHeight}, presets={presets.ColumnDefinitions.Count}");
            Check(client.Width == width && client.Height == 740 && Math.Abs(frame.ActualWidth - width) < 1 && Math.Abs(frame.XamlRoot.Size.Width - width) < 1 && Math.Abs(dialog.XamlRoot.Size.Width - width) < 1,
                "Profile-layout fixture is not operating in the exact requested Window/XamlRoot viewport");
            await Capture(dialog, $"account-profile-editor-matched-{width}.png");
            var shell = All<Border>(dialog).Single(border => border.Name == "BackgroundElement");
            Program.Log($"TRACE Profile actual shell={shell.ActualWidth}x{shell.ActualHeight}, width={shell.Width}, maxHeight={shell.MaxHeight}");
            Check(Math.Abs(shell.ActualWidth - Math.Min(768, width - 32)) < 1 && shell.ActualHeight <= 676 && shell.CornerRadius.TopLeft == 12,
                "Profile editor shell does not fill the pinned768/viewport-minus32 width or respect the676px client height cap");
            var primaryCommand = All<Button>(dialog).Single(button => button.Name == "PrimaryButton");
            var cancelCommand = All<Button>(dialog).Single(button => button.Name == "CloseButton");
            var primaryOrigin = primaryCommand.TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point());
            var cancelOrigin = cancelCommand.TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point());
            Program.Log($"TRACE Profile footer primary={primaryOrigin.X},{primaryOrigin.Y}/{primaryCommand.ActualWidth}x{primaryCommand.ActualHeight}, cancel={cancelOrigin.X},{cancelOrigin.Y}/{cancelCommand.ActualWidth}x{cancelCommand.ActualHeight}");
            Check(primaryCommand.ActualHeight == 36 && cancelCommand.ActualHeight == 36 && primaryCommand.CornerRadius.TopLeft == 10 && cancelCommand.CornerRadius.TopLeft == 10 &&
                (width < 640 ? Math.Abs(cancelOrigin.Y - primaryOrigin.Y - 44) < 1 && Math.Abs(cancelCommand.ActualWidth - primaryCommand.ActualWidth) < 1 && primaryCommand.ActualWidth > 300
                    : Math.Abs(cancelOrigin.Y - primaryOrigin.Y) < 1 && cancelOrigin.X < primaryOrigin.X),
                "Profile real commands do not stack Save aboveCancel with8px gap on narrow, or preserve Cancel/Save order on wide");
            Check(presets.ColumnDefinitions.Count == (width < 640 ? 4 : 8), "Profile farm pictures do not use the official four/eight columns");
            var previewCard = All<Border>(dialog).Single(border => border.Name == "ProfileAvatarPreviewCard");
            var fallback = (TextBlock)Read(editor, "_avatarFallback")!;
            var profileSection = All<Border>(dialog).Single(border => border.Name == "ProfileEditorProfileSection");
            var titleLines = ((StackPanel)dialog.Title).Children.OfType<TextBlock>().ToArray();
            var ring = All<Border>(dialog).Single(border => border.Name == "ProfileAvatarPreviewRing");
            var previewOrigin = previewCard.TransformToVisual(shell).TransformPoint(new Windows.Foundation.Point());
            var accent = (SolidColorBrush)Application.Current.Resources["AccentBrush"];
            Program.Log($"TRACE Profile preview={previewCard.ActualWidth}x{previewCard.ActualHeight}, radius={previewCard.CornerRadius.TopLeft}, fallbackFont={fallback.FontSize}, fallbackColor={((SolidColorBrush)fallback.Foreground).Color}");
            Check(Math.Abs(previewCard.ActualWidth - (profileSection.ActualWidth - 34)) < 1 && Math.Abs(previewCard.ActualHeight - 178) < 2 && previewCard.CornerRadius.TopLeft == 16 && previewCard.BorderThickness.Left == 1 &&
                fallback.FontSize == 30 && ((SolidColorBrush)fallback.Foreground).Color == accent.Color,
                "Profile preview card/ring/initial does not match the pinned presentation");
            Program.Log($"TRACE profile body: title={titleLines[0].ActualHeight}/{titleLines[1].ActualHeight}, previewY={previewOrigin.Y}, ring={ring.ActualWidth}x{ring.ActualHeight}/{ring.BorderThickness.Left}, gutter={((ScrollViewer)dialog.Content).Margin.Right}");
            Check(titleLines[0].ActualHeight == 18 && titleLines[1].ActualHeight == 20 && Math.Abs(previewOrigin.Y - 163) <= 1 &&
                ring.ActualWidth == 100 && ring.ActualHeight == 100 && ring.BorderThickness.Left == 2 && ((ScrollViewer)dialog.Content).Margin.Right == 8,
                "Profile native max line boxes, inner ring or missing scrollbar gutter shift its matched body geometry");
            Check(presets.Children.OfType<ToggleButton>().Count() == 12 && presets.Children.OfType<ToggleButton>().All(tile => tile.ActualWidth > 40 && tile.ActualWidth <= 88 && Math.Abs(tile.ActualWidth - tile.ActualHeight) < 1),
                "Profile farm pictures are not square tiles of at most 88px");
            Check(profileSection.CornerRadius.TopLeft == 10 && ((TextBox)Read(editor, "_nameBox")!).CornerRadius.TopLeft == 10 && ((PasswordBox)Read(editor, "_pinBox")!).CornerRadius.TopLeft == 10,
                "Profile section/field corners do not use the current computed10px contract");
            var contentScroll = (ScrollViewer)dialog.Content;
            contentScroll.ChangeView(null, contentScroll.ScrollableHeight, null, true); await Layout(frame);
            await Capture(dialog, $"account-profile-editor-access-matched-{width}.png");
            var limits = All<Grid>(dialog).Single(grid => grid.Name == "ProfileAccessLimits");
            Check(limits.Children.Count == 3 && Grid.GetRow((FrameworkElement)limits.Children[1]) == (width < 640 ? 1 : 0) && Grid.GetColumn((FrameworkElement)limits.Children[1]) == (width < 640 ? 0 : 1) &&
                Grid.GetRow((FrameworkElement)limits.Children[2]) == (width < 640 ? 2 : 1),
                "Profile advisory/playback controls do not follow the pinned access grid order");
            contentScroll.ChangeView(null, 0, null, true); await Layout(frame);
        }
        Click(All<Button>(dialog).Single(button => button.Name == "CloseButton")); await showing;
    }
    private static async Task HomeImportAsync(Frame frame, SettingsPage page, SettingsViewModel vm, State wire)
    {
        wire.SavedHomeOverrides = [JsonSerializer.SerializeToElement(new { id = "saved-admin", section_id = "old-admin", hidden = true, config = new { source = "trakt" } })];
        frame.Width = 900; await Layout(frame); Show(page, "HomeScreen");
        await Until(() => vm.CanEditHomeSections && !vm.IsLoadingHomeSections);
        var launch = (Button)page.FindName("HomeImportButton"); Invoke(page, "HomeImport_Click", launch, new RoutedEventArgs());
        await Until(() => NativeDialogs.IsRealized(Read(page, "_layoutTransferPreview") as ContentDialog));
        var input = (ContentDialog)Read(page, "_layoutTransferPreview")!;
        await Until(() => All<Button>(input).Any(button => button.Name == "PrimaryButton"));
        var source = All<TextBox>(input).Single(box => box.AcceptsReturn);
        source.Text = "{invalid-fixture"; Click(All<Button>(input).Single(button => button.Name == "PrimaryButton"));
        await Until(() => input.IsPrimaryButtonEnabled && All<TextBlock>(input).Any(text => text.Text.Contains("valid JSON")));
        Check(ReferenceEquals(Read(page, "_layoutTransferPreview"), input) && source.Text == "{invalid-fixture" && wire.HomeWrites == 0,
            "Invalid pasted layout closed the dialog, lost text or wrote a section");
        var pasted = HomeLayoutTransfer.Serialize(new HomeLayoutFile { ServerId = "fixture-server", Pages = [new HomeLayoutPage { Overrides = [new SectionOverride { IsUserAdded = true, UserSectionType = "recently_added", UserTitle = "Imported fixture", UserConfig = new() { ["source"] = "trakt" } }] }] });
        source.Text = pasted; Click(All<Button>(input).Single(button => button.Name == "PrimaryButton"));
        await Until(() => Read(page, "_layoutTransferPreview") is ContentDialog dialog && !ReferenceEquals(dialog, input) && NativeDialogs.IsRealized(dialog));
        var preview = (ContentDialog)Read(page, "_layoutTransferPreview")!;
        await Until(() => All<Button>(preview).Any(button => button.Name == "PrimaryButton"));
        Check(All<TextBlock>(preview).Any(text => text.Text.Contains("Replaces this profile's layout on: Home.")), "Import preview did not name the page it replaces");
        Check(!All<TextBlock>(preview).Any(text => text.Text.Contains("legacy Trakt")), "Import preview still promises special legacy row preservation");
        await Capture(preview, "account-home-import-preview-wide.png"); frame.Width = 460; await Layout(frame);
        await Capture(preview, "account-home-import-preview-narrow.png");
        wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(All<Button>(preview).Single(button => button.Name == "PrimaryButton")); await Until(() => wire.HomeWrites == 1);
        var pending = !preview.IsPrimaryButtonEnabled && ((bool)Read(page, "_layoutTransferBusy")!);
        wire.HomeGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture import rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => !((bool)Read(page, "_layoutTransferBusy")!) || preview.IsPrimaryButtonEnabled && All<TextBlock>(preview).Any(text => text.Text.Contains("Fixture import rejection")));
        wire.HomeGate = null;
        Check(wire.HomeWrites == 1, "Rejected Home import silently retried while preserving retired overrides");
        Check(pending, "Home import duplicate Apply remains available while pending");
        Check(ReferenceEquals(Read(page, "_layoutTransferPreview"), preview) && Popups(frame).SelectMany(All<ContentDialog>).Contains(preview),
            "Rejected Home import closed its preview instead of retaining the pasted draft for retry");
        await Capture(preview, "account-home-import-rejected.png");
        Click(All<Button>(preview).Single(button => button.Name == "PrimaryButton"));
        await Until(() => wire.HomeWrites == 2 && !((bool)Read(page, "_layoutTransferBusy")!));
        Check(wire.HomePayload!.Value.GetProperty("overrides").EnumerateArray().Any(row => row.GetProperty("user_title").GetString() == "Imported fixture"), "Import retry lost its typed mapped section");
        Check(wire.HomePayload.Value.GetProperty("overrides").GetArrayLength() == 1, "Same-server import kept a removed legacy override");
        Click(launch); await Until(() => NativeDialogs.IsRealized(Read(page, "_layoutTransferPreview") as ContentDialog));
        var reopened = (ContentDialog)Read(page, "_layoutTransferPreview")!;
        await Until(() => All<Button>(reopened).Any(button => button.Name == "CloseButton"));
        Check(All<TextBox>(reopened).Single(box => box.AcceptsReturn).Text.Length == 0, "Completed Home import leaked its pasted layout into a new import");
        All<TextBox>(reopened).Single(box => box.AcceptsReturn).Text = pasted;
        Click(All<Button>(reopened).Single(button => button.Name == "CloseButton")); await Until(() => !((bool)Read(page, "_layoutTransferBusy")!));
        Check(wire.HomeWrites == 2, "Canceled reopened Home import performed a write");
        Program.Log("PASS actual Home import paste validation/mapped preview/pending/rejection retained draft/retry/success/reopen/Cancel no-write");
    }
    private static async Task HomeSaveAsync(Frame frame, SettingsPage page, SettingsViewModel vm, State wire)
    {
        wire.HomeWrites = 0; wire.HomeTitle = "Saved Home fixture";
        await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
        frame.Width = 900; await Layout(frame); Show(page, "HomeScreen"); await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 1);
        var original = vm.HomeSections.Single(); wire.HomeStatus = HttpStatusCode.UnprocessableEntity;
        var editing = (Task)Invoke(page, "EditHomeSectionAsync", original)!;
        await Until(() => Popups(frame).Any(node => All<TextBlock>(node).Any(text => text.Text == "Edit row")));
        var sheet = Popups(frame).Single(node => All<TextBlock>(node).Any(text => text.Text == "Edit row"));
        await Until(() => All<TextBox>(sheet).Any(box => Equals(box.Header, "Row name")));
        All<TextBox>(sheet).Single(box => Equals(box.Header, "Row name")).Text = "Rejected Home edit";
        Click(Buttons(sheet).Single(button => Equals(button.Content, "Save"))); await editing;
        Check(wire.HomeWrites == 1 && vm.HomeSections.Single().Title == "Saved Home fixture" && vm.ErrorMessage?.Contains("Fixture Home rejection") == true,
            "Rejected Home section edit did not restore server-confirmed state with a visible error");
        Check(wire.HomePayload is { } oldServerBody && !oldServerBody.TryGetProperty("listed_ids", out _) && oldServerBody.TryGetProperty("overrides", out _),
            "A server without scoped_override_replace was sent listed_ids");
        wire.HomeStatus = HttpStatusCode.OK; editing = (Task)Invoke(page, "EditHomeSectionAsync", vm.HomeSections.Single())!;
        await Until(() => Popups(frame).Any(node => All<TextBlock>(node).Any(text => text.Text == "Edit row")));
        sheet = Popups(frame).Single(node => All<TextBlock>(node).Any(text => text.Text == "Edit row"));
        await Until(() => All<TextBox>(sheet).Any(box => Equals(box.Header, "Row name")));
        All<TextBox>(sheet).Single(box => Equals(box.Header, "Row name")).Text = "Retried Home edit";
        Click(Buttons(sheet).Single(button => Equals(button.Content, "Save"))); await editing;
        Check(wire.HomeWrites == 2 && vm.HomeSections.Single().Title == "Retried Home edit", "Home section edit retry did not save the native editor result");
        wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = vm.HomeSections.Single(); vm.ToggleSectionVisibility(current);
        var first = vm.SaveHomeSectionsCommand.ExecuteAsync(current.Id);
        await Until(() => wire.HomeWrites == 3);
        current.Featured = true;
        var second = vm.SaveHomeSectionsCommand.ExecuteAsync(current.Id);
        Check(wire.HomeWrites == 3 && vm.IsSavingHomeSections, "Rapid Home row edits started overlapping whole-page writes");
        var gate = wire.HomeGate; wire.HomeGate = null; gate.SetResult(Reply(new { }));
        await Task.WhenAll(first, second);
        Check(wire.HomeWrites == 4 && vm.HomeSections.Single().Hidden && vm.HomeSections.Single().Featured,
            "Queued Home row save lost a newer toggle or refetched a stale optimistic draft");
        Program.Log("PASS actual Home section editor422 rollback/reopen/retry wire");
        await HomeScopedSaveAsync(vm, wire);
        await HomeOneHeroAsync(frame, page, vm, wire);
        await HomeRowRefusalAsync(frame, page, vm, wire);
    }

    // A page has one hero banner (official #6379): picking one, or adding a featured row, makes the others regular rows
    // in the same save.
    private static async Task HomeOneHeroAsync(Frame frame, SettingsPage page, SettingsViewModel vm, State wire)
    {
        wire.HeroRows = true; wire.SavedHomeOverrides = []; wire.HomeStatus = HttpStatusCode.OK;
        try
        {
            frame.Width = 900; await Layout(frame);
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            Show(page, "HomeScreen"); await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 2);
            await Layout(frame);
            int Badges() => All<TextBlock>(page).Count(text => text.Text == "Hero banner");
            bool? Sent(string id) => wire.HomePayload!.Value.GetProperty("overrides").EnumerateArray()
                .Where(row => RowId(row) == id).Select(row => row.TryGetProperty("featured", out var value) ? value.GetBoolean() : (bool?)null).SingleOrDefault();
            await Until(() => Badges() == 1);

            var more = All<Button>(page).Single(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "More actions for Second fixture row");
            var menu = (MenuFlyout)more.Flyout;
            var writes = wire.HomeWrites;
            menu.ShowAt(more); await Layout(frame);
            var pick = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == "Use as hero banner");
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(pick).GetPattern(PatternInterface.Invoke)!).Invoke();
            menu.Hide();
            await Until(() => wire.HomeWrites == writes + 1 && !vm.IsSavingHomeSections && vm.CanEditHomeSections && vm.HomeSections.Count == 2);
            Check(Sent("home-fixture") == false && Sent("home-second") == true,
                "Picking a hero did not make the other row a regular row in the same save: " + wire.HomePayload);
            Check(!vm.HomeSections.Single(row => row.Id == "home-fixture").Featured && vm.HomeSections.Single(row => row.Id == "home-second").Featured,
                "The reloaded page does not show the new hero");
            await Layout(frame); await Until(() => Badges() == 1);
            async Task CaptureRowsAsync(string name)
            {
                All<Button>(page).Last(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "More actions for Second fixture row")
                    .StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .6 });
                await Task.Delay(300); await Layout(frame);
                await Capture(frame, name);
            }
            await CaptureRowsAsync("home-one-hero-900.png");
            frame.Width = 480; await Layout(frame);
            await CaptureRowsAsync("home-one-hero-480.png");
            frame.Width = 900; await Layout(frame);

            // A row of collections cannot be the hero: its menu does not offer it, and the hero stays where it is.
            static SettingsSectionEntry Shelf(string id, string title, bool featured) => new()
            { Id = id, Title = title, SectionType = SiloPlayer.Core.Services.HomeRowCollections.SectionType, Featured = featured, ItemLimit = 20, IsCustom = true, Customized = true };
            MenuFlyoutItem HeroAction(string title)
            {
                var button = All<Button>(page).Last(candidate => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(candidate) == "More actions for " + title);
                return ((MenuFlyout)button.Flyout).Items.OfType<MenuFlyoutItem>().Single(item => item.Text is "Use as hero banner" or "Stop using as hero banner");
            }
            vm.AddHomeSection(Shelf("home-shelf", "Fixture shelf", featured: false));
            await Layout(frame);
            var shelfAction = HeroAction("Fixture shelf");
            Check(shelfAction.Text == "Use as hero banner" && !shelfAction.IsEnabled, "A row of collections still offers to be the hero banner");
            Check(HeroAction("First fixture row").IsEnabled && HeroAction("Second fixture row") is { IsEnabled: true, Text: "Stop using as hero banner" },
                "The other rows lost their hero actions");
            writes = wire.HomeWrites;
            vm.AddHomeSection(Shelf("home-flagged-shelf", "Flagged shelf", featured: true));
            await Layout(frame);
            Check(vm.HomeSections.Single(row => row.Id == "home-second").Featured, "A flagged row of collections took the hero");
            Check(HeroAction("Flagged shelf") is { IsEnabled: true, Text: "Stop using as hero banner" }, "A stored flag on a row of collections cannot be cleared");
            await vm.SaveHomeSectionsCommand.ExecuteAsync(null);
            await Until(() => wire.HomeWrites == writes + 1 && !vm.IsSavingHomeSections && vm.CanEditHomeSections);
            Check(Sent("home-second") == true, "Adding a flagged row of collections changed the hero in the save: " + wire.HomePayload);
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 2);
            await Layout(frame);
            Check(vm.HomeSections.Single(row => row.Id == "home-second").Featured, "The hero did not survive the row of collections");

            writes = wire.HomeWrites;
            vm.AddHomeSection(new SettingsSectionEntry { Id = "home-third", Title = "Third fixture row", SectionType = "recently_added", Featured = true, ItemLimit = 20, IsCustom = true, Customized = true });
            await Layout(frame);
            Check(Badges() == 1, "Adding a featured row left two hero badges on screen");
            await vm.SaveHomeSectionsCommand.ExecuteAsync(null);
            await Until(() => wire.HomeWrites == writes + 1 && !vm.IsSavingHomeSections);
            Check(Sent("home-third") == true && Sent("home-second") == false && Sent("home-fixture") == false,
                "Adding a featured row did not take the hero from the others in the same save: " + wire.HomePayload);
            Program.Log("PASS actual Home editor keeps one hero banner per page through picking and adding one");

            // The settings read masks a hidden hero. Queue another edit before the show request returns.
            wire.SavedHomeOverrides = [JsonSerializer.SerializeToElement(new { id = "home-fixture", section_type = "recently_added", hidden = true, featured = true })];
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            var restored = vm.HomeSections.Single(row => row.Id == "home-fixture");
            var other = vm.HomeSections.Single(row => row.Id == "home-second");
            Check(restored.Hidden && !restored.Featured, "The hidden hero was not masked on read");
            writes = wire.HomeWrites;
            wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.ToggleSectionVisibility(restored);
            var show = vm.SaveHomeSectionsCommand.ExecuteAsync(restored.Id);
            await Until(() => wire.HomeWrites == writes + 1);
            var firstChoice = Sent(restored.Id);
            vm.ToggleSectionVisibility(other);
            var toggle = vm.SaveHomeSectionsCommand.ExecuteAsync(other.Id);
            var gate = wire.HomeGate; wire.HomeGate = null; gate.SetResult(Reply(new { }));
            await Task.WhenAll(show, toggle);
            Check(wire.HomeWrites == writes + 2 && firstChoice == true && Sent(restored.Id) == true,
                "A queued toggle lost the restored hero choice: " + wire.HomePayload);
            Check(vm.HomeSections.Single(row => row.Id == restored.Id).Featured && vm.HomeSections.Single(row => row.Id == other.Id).Hidden,
                "The restored hero and queued toggle did not survive reload");
        }
        finally { wire.HeroRows = false; wire.SavedHomeOverrides = []; }
    }
    private static void ResetScopedFlag()
        => typeof(SettingsApi).GetField("_scopedSectionSave", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(App.Services.GetRequiredService<SettingsApi>(), null);
    private static string RowId(JsonElement row) => row.GetProperty("id").GetString()!;

    // The Home layout save on a server that takes listed_ids, and on one that does not (official #5826): the exact bodies sent, and what the server keeps.
    private static async Task HomeScopedSaveAsync(SettingsViewModel vm, State wire)
    {
        static JsonElement Row(string json) => JsonSerializer.Deserialize<JsonElement>(json);
        // Saved overrides of rows this profile's editor never shows: an admin row that is off, a built row of a library it cannot see, a removal marker.
        List<JsonElement> Saved() =>
        [
            Row("""{"id":"home-fixture","hidden":false}"""),
            Row("""{"id":"ov-off","section_id":"off","hidden":true,"title":"Kept rename"}"""),
            Row("""{"id":"ov-private","is_user_added":true,"user_section_type":"collection","user_title":"Private library row","position":5}"""),
            Row("""{"id":"ov-gone","section_id":"gone","removed":true}"""),
        ];
        async Task EditAsync()
        {
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 1);
            var row = vm.HomeSections.Single(); vm.ToggleSectionVisibility(row);
            await vm.SaveHomeSectionsCommand.ExecuteAsync(row.Id);
            await Until(() => !vm.IsSavingHomeSections && vm.CanEditHomeSections);
        }
        void Scenario(bool scoped, HttpStatusCode flags)
        {
            wire.ScopedFlag = scoped; wire.FlagsStatus = flags; wire.FlagReads = 0; wire.HomeProblem = null; wire.HomeStatus = HttpStatusCode.OK;
            wire.SavedHomeOverrides = Saved(); ResetScopedFlag();
        }

        // A current server: listed_ids names the one row the editor showed, no removal marker for the row it never read, and the unseen rows survive.
        Scenario(scoped: true, HttpStatusCode.OK);
        var writes = wire.HomeWrites;
        await EditAsync();
        Check(wire.HomeWrites == writes + 1 && wire.FlagReads == 1, "A current server's Home save did not read the flag once and write once");
        var body = wire.HomePayload!.Value;
        Check(body.GetProperty("listed_ids").EnumerateArray().Select(id => id.GetString()).SequenceEqual(["home-fixture"]),
            "A scoped Home save listed " + body.GetProperty("listed_ids").GetRawText() + " instead of the one row the editor showed");
        Check(body.GetProperty("overrides").EnumerateArray().Select(RowId).SequenceEqual(["home-fixture"]), "A scoped Home save sent rows beyond the one the editor showed: " + body.GetProperty("overrides").GetRawText());
        Check(wire.SavedHomeOverrides.Select(RowId).SequenceEqual(["ov-off", "ov-private", "ov-gone", "home-fixture"]),
            "A scoped Home save deleted saved overrides of rows the editor never showed: " + string.Join(",", wire.SavedHomeOverrides.Select(RowId)));
        await EditAsync();
        Check(wire.FlagReads == 1 && wire.HomePayload!.Value.TryGetProperty("listed_ids", out _), "The capability was read again for the same account and profile");

        // A server that answers the flags but not the member: the whole page, as before.
        Scenario(scoped: false, HttpStatusCode.OK);
        await EditAsync();
        Check(wire.FlagReads == 1 && !wire.HomePayload!.Value.TryGetProperty("listed_ids", out _) && wire.HomePayload!.Value.TryGetProperty("overrides", out _),
            "A server without scoped_override_replace was sent listed_ids");

        // A server without the route (404): the same, and not asked again.
        Scenario(scoped: true, HttpStatusCode.NotFound);
        await EditAsync(); await EditAsync();
        Check(wire.FlagReads == 1 && !wire.HomePayload!.Value.TryGetProperty("listed_ids", out _), "A server without the flags route was sent listed_ids or asked twice");

        // A transient flags failure on a current server aborts the save; a retry still saves only the shown rows.
        Scenario(scoped: true, HttpStatusCode.ServiceUnavailable);
        writes = wire.HomeWrites;
        var savedHidden = wire.HomeHidden;
        await EditAsync();
        Check(wire.FlagReads == 1 && wire.HomeWrites == writes, "A failed flag read still sent a Home save");
        Check(vm.HomeSections.Single().Hidden == savedHidden && vm.ErrorMessage == "Could not save your rows",
            "A failed flag read did not restore the saved row and show the ordinary save-failed text");
        wire.FlagsStatus = HttpStatusCode.OK;
        await EditAsync();
        Check(wire.FlagReads == 2 && wire.HomeWrites == writes + 1 && wire.HomePayload!.Value.TryGetProperty("listed_ids", out _),
            "Retrying after a failed flag read did not send a scoped save");
        Check(wire.SavedHomeOverrides.Select(RowId).SequenceEqual(["ov-off", "ov-private", "ov-gone", "home-fixture"]),
            "A retry after a failed flag read deleted unseen overrides");

        // The new refusals show the ordinary save-failed text, not the server's English detail.
        Scenario(scoped: true, HttpStatusCode.OK);
        wire.HomeProblem = new { type = "https://fixture.invalid/docs/api/v2/problems/validation_failed", title = "Validation failed", status = 422,
            detail = "The request did not pass validation; see errors.", errors = new[] { new { location = "body.overrides", code = "duplicate", detail = "A write reuses the id of a saved row." } } };
        await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
        await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 1);
        vm.ToggleSectionVisibility(vm.HomeSections.Single());
        await vm.SaveHomeSectionsCommand.ExecuteAsync(vm.HomeSections.Single().Id);
        await Until(() => !vm.IsSavingHomeSections);
        Check(vm.ErrorMessage == "Could not save your rows: A write reuses the id of a saved row.", "A scoped-save refusal showed '" + vm.ErrorMessage + "' instead of the web's reason");
        wire.HomeProblem = null; wire.ScopedFlag = false; wire.FlagsStatus = HttpStatusCode.OK; ResetScopedFlag();
        Program.Log("PASS actual Home save sends listed_ids only to a server that reports scoped_override_replace, keeps unseen rows, and shows the server's reason for a refusal");
    }
    private static async Task LanguagesAsync(SettingsViewModel vm, State wire)
    {
        typeof(SettingsViewModel).GetField("_metadataLanguageOverrides", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["pt-br"] = "sr-latn" });
        wire.MetadataStatus = HttpStatusCode.UnprocessableEntity;
        await vm.SetMetadataLanguageOverrideAsync("pt-BR", "en-GB");
        Check(wire.MetadataWrites == 1 && vm.MetadataLanguageOverrides.GetValueOrDefault("pt-br") == "sr-latn",
            "Rejected metadata-language exception leaves the optimistic replacement visible instead of the saved off-list tag");
        wire.MetadataGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = vm.SetMetadataLanguageOverrideAsync("pt-BR", "zh-Hant");
        await Until(() => wire.MetadataWrites == 2);
        var second = vm.SetMetadataLanguageOverrideAsync("pt-BR", null);
        await Task.Delay(100);
        Check(wire.MetadataWrites == 2, "Metadata-language exception writes overlap instead of preserving rollback order");
        wire.MetadataGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture metadata-language rejection" }, HttpStatusCode.UnprocessableEntity));
        await Task.WhenAll(first, second); wire.MetadataGate = null;
        Check(wire.MetadataWrites == 3 && vm.MetadataLanguageOverrides.GetValueOrDefault("pt-br") == "sr-latn",
            "Concurrent rejected replacement/removal leaves an unpersisted exception draft");
        wire.MetadataStatus = HttpStatusCode.OK;
        await vm.SetMetadataLanguageOverrideAsync("pt-BR", "en-GB");
        Check(wire.MetadataWrites == 4 && vm.MetadataLanguageOverrides.GetValueOrDefault("pt-br") == "en-gb"
            && wire.MetadataPayload!.Value.GetProperty("value").GetProperty("pt-br").GetString() == "en-gb",
            "Metadata-language retry did not persist/commit the normalized typed mapping");
        Program.Log("PASS actual metadata-language exception422 rollback/off-list preservation/serialized concurrent failure/retry payload");
    }
    private static async Task DevicesAsync(Frame frame, SettingsPage page, State wire)
    {
        Show(page, "Devices"); await Until(() => Buttons(page).Any(button => button.Tag is UserDevice));
        var list = (StackPanel)page.FindName("DevicesContentHost");
        var rows = Buttons(list).Where(button => button.Tag is UserDevice).ToArray();
        Check(rows.Length == 3 && rows.All(button => ((UserDevice)button.Tag).DeviceId != "dormant"), "Dormant zero-override device was not hidden while current/customized remained visible");
        var reveal = Buttons(list).Single(button => Equals(button.Content, "Show 1 inactive devices")); Click(reveal);
        await Until(() => Buttons(list).Count(button => button.Tag is UserDevice) == 4);
        var search = All<TextBox>(list).Single(box => box.PlaceholderText.StartsWith("Search "));
        search.Text = "Dormant"; await Until(() => Buttons(list).Count(button => button.Tag is UserDevice) == 1);
        Check(((UserDevice)Buttons(list).Single(button => button.Tag is UserDevice).Tag).DeviceId == "dormant", "Device search does not reveal a dormant match");
        search.Text = ""; await Until(() => Buttons(list).Count(button => button.Tag is UserDevice) == 4);
        Click(Buttons(list).Single(button => button.Content?.ToString()?.StartsWith("Everyone") == true));
        await Until(() => All<TextBlock>(list).Any(text => text.Text == "PRIMARY (3)"));
        var picker = All<ComboBox>(list).Single(combo => Equals(combo.PlaceholderText, "All profiles"));
        Check(((ComboBoxItem)picker.Items[1]).Tag?.ToString() == "fixture", "Household profile picker does not place current profile first");
        Click(Buttons(list).First(button => button.Tag is UserDevice { DeviceId: "current" }));
        await Until(() => All<TextBlock>(list).Any(text => text.Text == "Household limit"));
        var locked = Row(list, "HDR"); Check(All<ToggleSwitch>(locked).Single().IsEnabled == false, "Household-locked HDR control permits editing");
        frame.Width = 1400; await Layout(frame); await Capture(frame, "account-devices-wide.png");
        var back = Buttons(list).Single(button => Equals(button.Content, "Back to devices"));
        Check(back.Visibility == Visibility.Collapsed, "Wide device browser uses the narrow list/detail path rather than both panes");
        frame.Width = 460; await Layout(frame); Check(back.Visibility == Visibility.Visible, "Narrow device detail lacks Back to devices");
        await Capture(frame, "account-device-detail-narrow.png"); Click(back);
        Check(back.Visibility == Visibility.Collapsed, "Back to devices did not return to the narrow list");
        Click(Buttons(list).First(button => button.Tag is UserDevice { DeviceId: "current" }));
        await Until(() => All<TextBlock>(list).Any(text => text.Text == "Theme music"));
        var toggle = All<ToggleSwitch>(Row(list, "Theme music")).Single(); wire.DeviceGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        toggle.IsOn = true; await Until(() => wire.DeviceWrites == 1); Check(!toggle.IsEnabled, "Device mutation leaves its control enabled while pending");
        wire.DeviceGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture device rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => wire.EffectiveReads >= 1 && All<ToggleSwitch>(Row(list, "Theme music")).Single().IsEnabled);
        wire.DeviceGate = null;
        Check(!All<ToggleSwitch>(Row(list, "Theme music")).Single().IsOn, "Rejected device save did not reload inherited effective value");
        All<ToggleSwitch>(Row(list, "Theme music")).Single().IsOn = true;
        await Until(() => wire.DeviceWrites == 2 && All<ToggleSwitch>(Row(list, "Theme music")).Single().IsOn && All<ToggleSwitch>(Row(list, "Theme music")).Single().IsEnabled);
        var inherited = Row(list, "Show forced subtitles"); Click(Buttons(inherited).Single(button => Equals(button.Content, "Use your setting")));
        await Until(() => wire.DeviceDeletes == 1 && !Buttons(Row(list, "Show forced subtitles")).Any(button => Equals(button.Content, "Use your setting")));
        Check(wire.LastDeviceQuery?.Contains("scope=profile_device") == true && wire.LastDeviceQuery.Contains("device_id=current") && wire.LastDeviceQuery.Contains("profile_id=fixture"), "Device reset did not send scoped inheritance DELETE");
        Program.Log("PASS actual devices dormant/search/household/current-first/list-detail/locked/pending/rejection/retry/inheritance DELETE");
    }
    private static async Task ProfileAsync(Frame frame, State wire)
    {
        frame.Width = 1100; await Layout(frame);
        var constructor = typeof(ProfileEditorDialog).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single();
        var editor = constructor.Invoke([frame.XamlRoot, new Profile { Id = "fixture", Name = "Primary", IsPrimary = true, MaxContentRating = "future-ceiling", MaxAdvisoryAge = 12 }, Array.Empty<Library>(), false, App.Services.GetRequiredService<AuthApi>(), true, false, false]);
        var dialog = (ContentDialog)Read(editor, "_dialog")!;
        var showing = dialog.ShowAsync(); await Until(() => All<Button>(dialog).Any(button => button.Name == "PrimaryButton"));
        var avatar = (Microsoft.UI.Xaml.Shapes.Ellipse)Read(editor, "_avatarPreview")!; Check(avatar.Width == 96 && avatar.Height == 96, "Profile avatar is not source96px");
        await Capture(dialog, "account-profile-editor-wide.png"); frame.Width = 460; await Layout(frame); await Capture(dialog, "account-profile-editor-narrow.png");
        var name = (TextBox)Read(editor, "_nameBox")!; name.Text = "Edited fixture"; wire.ProfileGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(All<Button>(dialog).Single(button => button.Name == "PrimaryButton")); await Until(() => wire.ProfileWrites == 1);
        Check(!dialog.IsPrimaryButtonEnabled, "Profile Save remains available during request");
        wire.ProfileGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture profile rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => dialog.IsPrimaryButtonEnabled); wire.ProfileGate = null;
        Check(name.Text == "Edited fixture" && showing.Status == Windows.Foundation.AsyncStatus.Started, "Rejected profile loses draft or closes");
        await Capture(dialog, "account-profile-editor-rejected.png");
        Click(All<Button>(dialog).Single(button => button.Name == "PrimaryButton")); await showing;
        Program.Log($"TRACE profile retry writes={wire.ProfileWrites}, saved={((Profile?)ReadProperty(editor, "SavedProfile"))?.Name}");
        Check(wire.ProfileWrites == 2 && ((Profile?)ReadProperty(editor, "SavedProfile"))?.Name == "Edited fixture", "Profile retry failed to save actual draft");
        Check(wire.ProfilePayload?.GetProperty("max_content_rating").GetString() == "future-ceiling", "Profile Save lost unknown saved rating");
        var cancelEditor = constructor.Invoke([frame.XamlRoot, new Profile { Id = "fixture", Name = "Primary", IsPrimary = true }, Array.Empty<Library>(), false, App.Services.GetRequiredService<AuthApi>(), true, false, false]);
        var cancelDialog = (ContentDialog)Read(cancelEditor, "_dialog")!;
        var cancelShowing = cancelDialog.ShowAsync(); await Until(() => All<Button>(cancelDialog).Any(button => button.Name == "CloseButton"));
        ((TextBox)Read(cancelEditor, "_nameBox")!).Text = "Unsaved fixture";
        Click(All<Button>(cancelDialog).Single(button => button.Name == "CloseButton")); await cancelShowing;
        Check(wire.ProfileWrites == 2 && ReadProperty(cancelEditor, "SavedProfile") == null, "Profile Cancel wrote the unsaved draft");
        Program.Log("PASS actual ProfileEditor geometry/pending/422 retained draft/retry/future-rating payload");
    }
    private static async Task TourAsync(Frame frame, State wire)
    {
        frame.Width = 900; await Layout(frame);
        var tour = new FeatureTourDialog(new() { TourId = "fixture-tour", Steps = [new() { Id = "one", Kind = "welcome", Illustration = "welcome", Title = "Welcome to Fixture Silo", Body = "Make this profile feel like yours." }, new() { Id = "two", Kind = "feature_card", Title = "Second step", Body = "Fixture final step" }] }) { XamlRoot = frame.XamlRoot };
        var showing = tour.ShowAsync(); await Until(() => All<Button>(tour).Any(button => button.Name == "PrimaryButton"));
        foreach (var width in new[] { 900, 460 })
        {
            frame.Width = width; await Layout(frame);
            var heading = All<TextBlock>(tour).Single(text => text.Text == "Welcome to Fixture Silo");
            var background = All<Border>(tour).Single(border => border.Name == "BackgroundElement");
            Program.Log($"TRACE Tour requested={width}, Frame={frame.ActualWidth}, XamlRoot={tour.XamlRoot.Size.Width}, heading={heading.FontSize}/{heading.LineHeight}, background={background.ActualWidth}x{background.ActualHeight}, requestedBackground={background.Width}, maxBackground={background.MaxWidth}, corner={background.CornerRadius.TopLeft}, dialogCorner={tour.CornerRadius.TopLeft}");
            await Capture(tour, $"account-tour-{width}.png");
            Check(heading.FontSize == (width < 640 ? 20 : 24) && Math.Abs(background.ActualWidth - (width < 640 ? width - 32 : 512)) < 1 && background.CornerRadius.TopLeft == 20,
                "Tour realized heading/card width/radius differs from the pinned responsive shell");
            Check(!All<TextBlock>(tour).Any(text => text.Text == "Feature tour"), "Tour renders an extra visible heading outside its server step");
            var tile = All<Border>(tour).Single(border => border.Name == "TourIllustration");
            var secondaryColor = ((SolidColorBrush)Application.Current.Resources["SecondaryBackgroundBrush"]).Color;
            Check(tile.ActualWidth == 48 && tile.ActualHeight == 48 && tile.CornerRadius.TopLeft == 16 && ((SolidColorBrush)tile.Background).Color == secondaryColor,
                "Tour48px illustration tile uses card/surface instead of the pinned secondary background");
        }
        wire.TourGate = new(TaskCreationOptions.RunContinuationsAsynchronously); Click(All<Button>(tour).Single(button => button.Name == "PrimaryButton"));
        await Until(() => wire.TourWrites == 1);
        var skipPending = !All<Button>(tour).Single(button => button.Name == "CloseButton").IsEnabled;
        wire.TourGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture tour rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => tour.IsPrimaryButtonEnabled); wire.TourGate = null;
        Check(skipPending && (int)Read(tour, "_index")! == 0, "Tour advanced or leaves Skip available during a pending progress write");
        Check((int)Read(tour, "_index")! == 0 && showing.Status == Windows.Foundation.AsyncStatus.Started && ((TextBlock)Read(tour, "_saveError")!).Text.Length > 0, "Failed Next dismissed/advanced tour or hid failure");
        await Capture(tour, "account-tour-rejected.png"); Click(All<Button>(tour).Single(button => button.Name == "PrimaryButton"));
        await Until(() => (int)Read(tour, "_index")! == 1); wire.TourGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(All<Button>(tour).Single(button => button.Name == "PrimaryButton")); await Until(() => wire.TourWrites == 3);
        wire.TourGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture Done rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => tour.IsPrimaryButtonEnabled); wire.TourGate = null;
        Check(showing.Status == Windows.Foundation.AsyncStatus.Started && !(bool)Read(tour, "_finished")!, "Failed Done dismissed tour");
        Click(All<Button>(tour).Single(button => button.Name == "PrimaryButton")); await showing;
        Check(wire.TourPayload!.Value.GetProperty("completed").GetBoolean(), "Tour Done omitted completed progress");
        var skip = new FeatureTourDialog(new() { TourId = "fixture-skip", Steps = [new() { Id = "one", Kind = "welcome", Title = "Skip fixture" }] }) { XamlRoot = frame.XamlRoot };
        var skipping = skip.ShowAsync(); await Until(() => All<Button>(skip).Any(button => button.Name == "CloseButton"));
        wire.TourGate = new(TaskCreationOptions.RunContinuationsAsynchronously); Click(All<Button>(skip).Single(button => button.Name == "CloseButton"));
        await Until(() => wire.TourWrites == 5); wire.TourGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture Skip rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => skip.IsPrimaryButtonEnabled); wire.TourGate = null;
        Check(skipping.Status == Windows.Foundation.AsyncStatus.Started && !(bool)Read(skip, "_finished")!, "Failed Skip dismissed tour");
        Click(All<Button>(skip).Single(button => button.Name == "CloseButton")); await skipping;
        Check(wire.TourPayload!.Value.GetProperty("skipped").GetBoolean(), "Tour Skip omitted skipped progress");
        Program.Log("PASS actual Tour Next/Done/Skip pending/rejection/retry and revision-checked wire");
    }
    private static async Task RecipeAsync(Frame frame)
    {
        frame.Width = 900; await Layout(frame);
        var groups = JsonSerializer.Deserialize<JsonElement>("""[{"match":"all","rules":[{"field":"year","op":"gte","value":2000}]},{"match":"any","rules":[{"field":"genre","op":"is","value":"Drama"}]}]""");
        var section = new SettingsSectionEntry { Id = "recipe-fixture", IsCustom = true, SectionType = "custom_filter", Title = "Grouped fixture", ItemLimit = 20, Config = new() { ["match"] = "any", ["groups"] = groups, ["media_scope"] = "movie" } };
        var original = JsonSerializer.Serialize(section.Config);
        var catalog = new RecipeCatalogResponse();
        var showing = RecipeGalleryDialog.ShowEditorAsync(frame.XamlRoot, catalog, section);
        await Until(() => Popups(frame).Any(root => All<TextBlock>(root).Any(text => text.Text == "Edit row")));
        var root = Popups(frame).Single(root => All<TextBlock>(root).Any(text => text.Text == "Edit row"));
        var sheet = All<Grid>(root).Single(grid => grid.Name == "HomeRowForm");
        await Until(() => sheet.ActualWidth > 0); await Layout(frame); ((FrameworkElement)root).UpdateLayout();
        Program.Log($"TRACE Home sheet wide client={frame.ActualWidth}x{frame.ActualHeight}, xamlRoot={frame.XamlRoot.Size.Width}x{frame.XamlRoot.Size.Height}, sheet={sheet.ActualWidth}x{sheet.ActualHeight}");
        Check(Math.Abs(sheet.ActualWidth - 900) < 1, "Home row form did not fill the viewport below1024px");
        await Capture((FrameworkElement)root, "account-home-sheet-wide.png"); frame.Width = 460; await Layout(frame);
        Check(Math.Abs(sheet.ActualWidth - 460) < 1, "Home editor did not fit narrow viewport"); await Capture((FrameworkElement)root, "account-home-sheet-narrow.png");
        Click(Buttons(root).Single(button => Equals(button.Content, "Cancel"))); Check(await showing == null && JsonSerializer.Serialize(section.Config) == original, "Canceled Home recipe mutates saved grouped config");
        showing = RecipeGalleryDialog.ShowEditorAsync(frame.XamlRoot, catalog, section);
        await Until(() => Popups(frame).Any(node => All<TextBlock>(node).Any(text => text.Text == "Edit row")));
        root = Popups(frame).Single(node => All<TextBlock>(node).Any(text => text.Text == "Edit row"));
        await Until(() => All<TextBox>(root).Any(input => Equals(input.Header, "Row name")));
        All<TextBox>(root).Single(input => Equals(input.Header, "Row name")).Text = "Edited grouped fixture";
        Click(Buttons(root).Single(button => Equals(button.Content, "Save"))); var result = await showing;
        Check(result?.Title == "Edited grouped fixture" && JsonSerializer.Serialize(result.Config["groups"]) == groups.GetRawText(), "Recipe Save flattened grouped filters or ignored edited title");
        frame.Width = 900; await Layout(frame);
        var mood = new RecipeDefinition { Type = "mood_collection", Presets = [new() { Key = "mood_feel_good", DisplayName = "Feel-good films", DescriptionShort = "Comedy rated 7.0+ with 100+ votes." }] };
        catalog.Categories["mood"] = [mood];
        var moodRow = new SettingsSectionEntry { IsCustom = true, SectionType = "mood_collection", Title = "My tuned mood", Config = new() { ["mood"] = "unknown", ["min_rating"] = 9, ["future"] = true } };
        showing = RecipeGalleryDialog.ShowEditorAsync(frame.XamlRoot, catalog, moodRow, "Movies");
        await Until(() => Popups(frame).Any(node => All<RadioButton>(node).Count() == 8));
        root = Popups(frame).Single(node => All<RadioButton>(node).Count() == 8);
        var choices = All<RadioButton>(root).ToArray();
        Check(choices.All(button => button.IsChecked != true), "An unmatched draft guessed a mood selection");
        Check(All<TextBlock>(root).Any(text => text.Text == "Comedy rated 7.0+ with 100+ votes"), "Mood choices omitted the current server description");
        Check(All<TextBlock>(root).Any(text => text.Text == "You'll see your changes on Movies after you save."), "Profile preview copy lost the scoped page");
        choices.Single(button => Equals(button.Tag,"mood_feel_good")).IsChecked = true;
        await Until(() => choices.All(button => button.IsEnabled));
        await Capture((FrameworkElement)root,"account-home-variants-wide.png");
        frame.Width = 460; await Layout(frame); ((FrameworkElement)root).UpdateLayout();
        foreach (var button in choices) { Program.Log($"TRACE narrow variant {button.Tag}: width={button.ActualWidth}, form={frame.ActualWidth}, xamlRoot={frame.XamlRoot.Size.Width}"); Check(button.ActualWidth > 0 && button.ActualWidth <= frame.ActualWidth - 40 + 1, "Variant cards overflowed the narrow Home form"); }
        await Capture((FrameworkElement)root,"account-home-variants-narrow.png");
        Click(Buttons(root).Single(button => Equals(button.Content,"Save"))); result = await showing;
        Check(result != null && Equals(result.Config["mood"],"feel_good") && result.Config["min_rating"].ToString() == "9" && result.Config.ContainsKey("future") && result.Title == "My tuned mood", "Selecting a variant overwrote custom rating/name/unknown tuning");
        Check(Equals(moodRow.Config!["mood"],"unknown"), "Editor mutated original row before its caller saved");
        Program.Log("PASS actual Home forms wide/narrow/Cancel/Save grouped preservation; unmatched variants, scoped preview, server hints and retained custom tuning.");
    }
    private static async Task PluginsAsync(Frame frame, SettingsPage page, SettingsViewModel vm)
    {
        Show(page, "Plugins"); await Until(() => !vm.IsLoadingPlugins && vm.PluginSettingsList.Count == 1);
        Check(All<TextBox>((DependencyObject)page.FindName("PluginCardsContainer")).Any(input => Equals(input.Header, "Schema-only text")), "Schema-only plugin definition has no editable field");
        var routes = Buttons((DependencyObject)page.FindName("PluginCardsContainer"));
        Check(routes.Any(button => Equals(button.Content, "Fixture plugin page")) && !routes.Any(button => Equals(button.Content, "Admin only")), "Plugin routes do not respect non-admin navigability");
        foreach (var width in new[] { 1400, 460 })
        { frame.Width = width; await Layout(frame); await Capture(frame, $"account-plugin-schema-route-{width}.png"); }
        Program.Log("PASS schema-only plugin field/non-admin route availability wide/narrow");
    }
    private static async Task OverlaysAsync(Frame frame, SettingsPage page, State wire)
    {
        var service = App.Services.GetRequiredService<CardOverlayService>(); wire.OverlayMaster = false; service.Invalidate();
        Show(page, "CardOverlays"); await Until(() => service.IsLoaded);
        Check(((FrameworkElement)page.FindName("CardOverlaysDisabledBanner")).Visibility == Visibility.Visible && !((FrameworkElement)page.FindName("CardOverlaysContentHost")).IsHitTestVisible, "Overlay administrator master disable leaves card controls available");
        await Capture(frame, "account-overlay-master-disabled.png"); wire.OverlayMaster = true; wire.OverlayProfileEnabled = false; await service.RefreshPreferencesAsync();
        await (Task)Invoke(page, "LoadCardOverlaySettingsAsync")!;
        Check(!((FrameworkElement)page.FindName("CardOverlaysContentHost")).IsHitTestVisible, "Profile badge disable leaves overlay body available");
        wire.OverlayProfileEnabled = true; wire.OverlayOverride = true; await service.RefreshPreferencesAsync(); await (Task)Invoke(page, "LoadCardOverlaySettingsAsync")!;
        wire.OverlayGeneralGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = All<ComboBox>((DependencyObject)page.FindName("CardOverlaysGeneralHost")).Single();
        mode.SelectedIndex = 1; await Until(() => wire.OverlayGeneralWrites == 1);
        var pending = !mode.IsEnabled;
        wire.OverlayGeneralGate.SetResult(Reply(new { error = "validation_failed", message = "Fixture General rejection" }, HttpStatusCode.UnprocessableEntity));
        await Until(() => All<ComboBox>((DependencyObject)page.FindName("CardOverlaysGeneralHost")).Single().IsEnabled); wire.OverlayGeneralGate = null;
        mode = All<ComboBox>((DependencyObject)page.FindName("CardOverlaysGeneralHost")).Single();
        Check(pending && ((ComboBoxItem)mode.SelectedItem).Tag?.ToString() == "both" && page.ViewModel.ErrorMessage?.Contains("Fixture General rejection") == true,
            "Overlay General pending/rejection did not restore the server-confirmed quick-action mode with an error");
        mode.SelectedIndex = 2; await Until(() => wire.OverlayGeneralWrites == 2 && service.QuickActionMode == "watched");
        foreach (var width in new[] { 1400, 460 })
        {
            frame.Width = width; await Layout(frame);
            foreach (var variant in new[] { "Movie", "Show", "Requested" })
            {
                var button = (Button)page.FindName("Overlay" + variant + "PreviewButton");
                Check(button.Visibility == Visibility.Visible, "Overlay " + variant + " preview is unavailable despite the active capability");
                Click(button); await Layout(frame);
                Check((string)Read(page, "_cardOverlayPreviewVariant")! == variant.ToLowerInvariant(), "Overlay preview variant click did not update the real badge data");
                await Capture(frame, $"account-overlay-{variant.ToLowerInvariant()}-{width}.png");
            }
        }
        var restore = Buttons((DependencyObject)page.FindName("CardOverlaysGeneralHost")).Single(button => Equals(button.Content, "Restore default server settings")); Click(restore);
        await Until(() => Popups(frame).Any(node => All<ContentDialog>(node).Any()));
        var confirm = Popups(frame).SelectMany(All<ContentDialog>).Single(); Click(All<Button>(confirm).Single(button => button.Name == "PrimaryButton"));
        await Until(() => wire.OverlayDeletes == 1 && !service.HasProfileOverride);
        Check(!Buttons((DependencyObject)page.FindName("CardOverlaysGeneralHost")).Any(button => Equals(button.Content, "Restore default server settings")), "Overlay DELETE did not restore inherited state");
        await Capture(frame, "account-overlay-defaults-restored.png"); Program.Log("PASS actual overlay General pending/rejection/retry/movie/show/requested/master/profile disable/confirmed default inheritance DELETE");
    }
    private static Grid Row(DependencyObject root, string label) => All<Grid>(root).First(grid => grid.Children.FirstOrDefault() is StackPanel copy && copy.Children.OfType<TextBlock>().Any(text => text.Text == label));
    private static void Show(SettingsPage page, string tab) => Invoke(page, "ShowSettingsDetail", page.FindName(tab + "Tab"));
    private static object? Read(object value, string name) => value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value);
    private static object? ReadProperty(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value);
    private static object? Invoke(object value, string name, params object[] args) => value.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(value, args);
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static IEnumerable<Button> Buttons(DependencyObject root) => All<Button>(root);
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject { if (root is T value) yield return value; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in All<T>(VisualTreeHelper.GetChild(root, i))) yield return child; }
    private static IEnumerable<DependencyObject> Popups(Frame frame) => VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).Select(popup => popup.Child);
    private static void Check(bool valid, string message) { if (!valid) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> ready) { for (var i = 0; i < 160; i++) { try { if (ready()) return; } catch (InvalidOperationException) { } await Task.Delay(25); } throw new TimeoutException("Account advanced native state timed out"); }
    private static async Task Layout(Frame frame) { ((Window)frame.Tag).AppWindow.ResizeClient(new((int)frame.Width, 740)); frame.UpdateLayout(); await Task.Delay(150); frame.UpdateLayout(); }
    private static async Task Capture(FrameworkElement element, string name)
    {
        element.UpdateLayout(); await Task.Delay(150); var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        Program.Log($"TRACE advanced capture {name}: actual={element.ActualWidth}x{element.ActualHeight}, bitmap={bitmap.PixelWidth}x{bitmap.PixelHeight}");
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, "Advanced native render was empty");
        var file = await (await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory))).CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite); var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray()); await encoder.FlushAsync();
    }
    private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK)
    { var response = new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") }; response.Headers.ETag = new("\"fixture\""); return response; }
    internal sealed partial class State
    {
        internal int DeviceWrites, DeviceDeletes, EffectiveReads, ProfileWrites, TourWrites, OverlayDeletes, MetadataWrites, HomeWrites, OverlayGeneralWrites;
        internal int ExtraDevices;
        internal bool ThemeMusic, DeviceOverride = true, OverlayMaster = true, OverlayProfileEnabled = true, OverlayOverride;
        internal string? LastDeviceQuery;
        internal JsonElement? ProfilePayload, TourPayload, MetadataPayload, HomePayload;
        internal HttpStatusCode HomeStatus = HttpStatusCode.OK;
        internal TaskCompletionSource<HttpResponseMessage>? HomeGate, OverlayGeneralGate;
        internal string OverlayQuickActionMode = "both";
        internal string HomeTitle = "Saved Home fixture";
        internal bool HomeHidden, HomeFeatured, HomeServerRow;
        internal List<JsonElement> SavedHomeOverrides = [];
        // Two rows, the first the hero until a save says otherwise (official #6379).
        internal bool HeroRows;
        private object HeroRow(string id, string title, bool first, int position)
        {
            var saved = SavedHomeOverrides.LastOrDefault(row => row.TryGetProperty("id", out var value) && value.GetString() == id);
            var featured = saved.ValueKind == JsonValueKind.Object && saved.TryGetProperty("featured", out var choice) ? choice.GetBoolean() : first;
            var hidden = saved.ValueKind == JsonValueKind.Object && saved.TryGetProperty("hidden", out var flag) && flag.GetBoolean();
            return new { id, section_type = "recently_added", title, hidden, featured = !hidden && featured, item_limit = 20, is_custom = true, position, config = new { } };
        }
        // Home layout save (official #5826): whether the server reports scoped_override_replace, what the flags route answers, and a 422 problem for a write.
        internal bool ScopedFlag;
        internal HttpStatusCode FlagsStatus = HttpStatusCode.OK;
        internal int FlagReads;
        internal object? HomeProblem;
        // Replaces the recipe catalog while a check needs other row kinds.
        internal object? HomeRecipes;
        internal HttpStatusCode MetadataStatus = HttpStatusCode.OK;
        internal TaskCompletionSource<HttpResponseMessage>? MetadataGate;
        internal TaskCompletionSource<HttpResponseMessage>? DeviceGate, ProfileGate, TourGate;
        private readonly Dictionary<string, JsonElement> _defaults;
        internal State()
        { using var stream = typeof(DeviceSettingDisplay).Assembly.GetManifestResourceStream("SiloPlayer.Core.Models.Settings.device-settings.json")!; using var document = JsonDocument.Parse(stream); _defaults = document.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("key").GetString()!, row => row.GetProperty("default_value").Clone()); }
        internal Task<HttpResponseMessage>? Handle(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; var method = request.Method.Method;
            if (HandleLayoutBaseline(path) is { } baseline) return baseline;
            if (path == "/api/v2/system/identity") return Task.FromResult(Reply(new { server_id = "fixture-server" }));
            if (path == "/api/v2/profile/sections/flags")
            {
                FlagReads++;
                if (FlagsStatus != HttpStatusCode.OK) return Task.FromResult(Reply(new { title = "Fixture flags refusal", status = (int)FlagsStatus }, FlagsStatus));
                // An older server answers only the first member; a current one also says it takes listed_ids.
                return Task.FromResult(Reply(ScopedFlag ? new { allow_profile_custom_sections = true, home_layout_baseline = true, scoped_override_replace = true } : (object)new { allow_profile_custom_sections = true }));
            }
            if (path == "/api/v2/sections/recipes" && HomeRecipes != null) return Task.FromResult(Reply(HomeRecipes));
            if (path == "/api/v2/sections/recipes") return Task.FromResult(Reply(new { categories = new[] { new { category = "Browse", recipes = new[] { new { type = "recently_added", name = "Recently added", admin_only = false } } } } }));
            if (path == "/api/v2/profile/sections/settings" && HeroRows)
                return Task.FromResult(Reply(new { items = new[] { HeroRow("home-fixture", "First fixture row", true, 0), HeroRow("home-second", "Second fixture row", false, 1) } }));
            if (path == "/api/v2/profile/sections/settings") return Task.FromResult(Reply(new { items = new[] { new { id = "home-fixture", section_type = "recently_added", title = HomeTitle, hidden = HomeHidden, featured = HomeFeatured, item_limit = 20, is_custom = !HomeServerRow, position = 0, config = new { } } } }));
            if (path == "/api/v2/profile/sections" && method == "PUT") return HomeWrite(request, ct);
            if (path == "/api/v2/profile/sections") return Task.FromResult(Reply(new { items = SavedHomeOverrides }));
            if (path == "/api/v2/devices") return Task.FromResult(Reply(new { items = new[] { Device("current", "Current workstation", "fixture", "Primary", true, 1, DateTimeOffset.UtcNow.ToString("O")), Device("dormant", "Dormant tablet", "fixture", "Primary", false, 0, "2025-01-01T00:00:00Z"), Device("customized", "Customized old TV", "fixture", "Primary", false, 1, "2025-01-01T00:00:00Z"), Device("other", "Other profile desktop", "child", "Restricted", false, 0, DateTimeOffset.UtcNow.ToString("O")) }.Concat(Enumerable.Range(1, ExtraDevices).Select(n => Device($"extra-{n}", $"Living room player {n} with a longer name", "fixture", "Primary", false, 1, DateTimeOffset.UtcNow.ToString("O")))).ToArray(), page = new { has_more = false } }));
            if (path == "/api/v2/settings/values/effective")
            {
                var device = request.RequestUri.Query.Contains("device_id="); if (device) EffectiveReads++;
                var keys = request.RequestUri.Query.TrimStart('?').Split('&').Where(part => part.StartsWith("keys=")).Select(part => Uri.UnescapeDataString(part[5..]));
                return Task.FromResult(Reply(new { items = keys.Select(key => new { key, value = JsonSerializer.SerializeToElement<object?>(key switch { "ui.theme_music_enabled" when device => ThemeMusic, "playback.show_forced_subtitles" when device && DeviceOverride => false, "ui.card_overlays_enabled" => OverlayProfileEnabled, "ui.card_quick_actions" => OverlayQuickActionMode, _ => _defaults.GetValueOrDefault(key, JsonSerializer.SerializeToElement<object?>(null)) }), source = device && key == "playback.show_forced_subtitles" && DeviceOverride || !device && key == "ui.card_overlays" && OverlayOverride ? "profile_device" : "default", scope = device && key == "playback.show_forced_subtitles" && DeviceOverride ? "profile_device" : !device && key == "ui.card_overlays" && OverlayOverride ? "profile" : "default", constrained = device && key == "player.hdr_enabled", constraint_kind = device && key == "player.hdr_enabled" ? "locked" : null }).ToArray(), revision = 15 }));
            }
            if (path.StartsWith("/api/v2/settings/values/") && method is "PUT" or "DELETE") return SettingWrite(request, ct);
            if (path == "/api/v2/settings/overlay-config") return Task.FromResult(Reply(new { enabled = OverlayMaster }));
            if (path == "/api/v2/profiles/fixture" && method == "PATCH") return ProfileWrite(request, ct);
            if (path == "/api/v2/onboarding/state") return Task.FromResult(Reply(new { }));
            if (path == "/api/v2/onboarding/progress" && method == "PUT") return TourWrite(request, ct);
            if (path == "/api/v2/settings/plugins") return Task.FromResult(Reply(new { items = new[] { new { id = 77, plugin_id = "fixture-plugin", version = "1.0", user_config_schema = new[] { new { key = "plain", title = "Schema-only text", description = "Fixture schema without admin-form", json_schema = "{\"type\":\"string\"}" } }, routes = new[] { new { path = "/fixture", navigation_label = "Fixture plugin page", navigable = true, access = "user" }, new { path = "/admin", navigation_label = "Admin only", navigable = true, access = "admin" } } } } }));
            if (path == "/api/v2/settings/plugins/77") return Task.FromResult(Reply(new { values = new Dictionary<string, string> { ["plain"] = "Fixture value" } }));
            return null;
        }
        private static object Device(string id, string name, string profile, string owner, bool current, int changes, string seen) => new { device_id = id, device_name = name, device_platform = "Windows desktop", profile_id = profile, profile_name = owner, is_current_device = current, changed_count = changes, last_seen_at = seen };
        private async Task<HttpResponseMessage> SettingWrite(HttpRequestMessage request, CancellationToken ct)
        {
            var key = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath[24..]);
            if (key == "catalog.metadata_language_overrides" && request.Method == HttpMethod.Put)
            {
                MetadataPayload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)); MetadataWrites++;
                return MetadataGate != null ? await MetadataGate.Task.WaitAsync(ct) : Reply(new { error = "validation_failed", message = "Fixture metadata-language rejection" }, MetadataStatus);
            }
            if (key == "ui.card_quick_actions" && request.Method == HttpMethod.Put)
            {
                var payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)); OverlayGeneralWrites++;
                var result = OverlayGeneralGate != null ? await OverlayGeneralGate.Task.WaitAsync(ct) : Reply(new { });
                if (result.IsSuccessStatusCode) OverlayQuickActionMode = payload.GetProperty("value").GetString()!;
                return result;
            }
            if (request.RequestUri.Query.Contains("scope=profile_device"))
            {
                LastDeviceQuery = request.RequestUri.Query;
                if (request.Method == HttpMethod.Delete) { DeviceDeletes++; DeviceOverride = false; return Reply(new { }, HttpStatusCode.NoContent); }
                DeviceWrites++; var result = DeviceGate != null ? await DeviceGate.Task.WaitAsync(ct) : Reply(new { });
                if (result.IsSuccessStatusCode && key == "ui.theme_music_enabled") ThemeMusic = true;
                return result;
            }
            if (request.Method == HttpMethod.Delete && key == "ui.card_overlays") { OverlayDeletes++; OverlayOverride = false; return Reply(new { }, HttpStatusCode.NoContent); }
            return Reply(new { });
        }
        private async Task<HttpResponseMessage> ProfileWrite(HttpRequestMessage request, CancellationToken ct)
        { ProfilePayload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)); ProfileWrites++; return ProfileGate != null ? await ProfileGate.Task.WaitAsync(ct) : Reply(new { id = "fixture", name = ProfilePayload.Value.GetProperty("name").GetString(), is_primary = true, allowed_library_ids = Array.Empty<string>() }); }
        private async Task<HttpResponseMessage> TourWrite(HttpRequestMessage request, CancellationToken ct)
        { TourPayload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)); TourWrites++; return TourGate != null ? await TourGate.Task.WaitAsync(ct) : Reply(new { }); }
        private async Task<HttpResponseMessage> HomeWrite(HttpRequestMessage request, CancellationToken ct)
        {
            var payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)); HomePayload = payload; HomeWrites++;
            var response = HomeProblem != null ? Reply(HomeProblem, HttpStatusCode.UnprocessableEntity)
                : HomeGate != null ? await HomeGate.Task.WaitAsync(ct) : Reply(new { error = "validation_failed", message = "Fixture Home rejection" }, HomeStatus);
            if (response.IsSuccessStatusCode)
            {
                var writes = payload.GetProperty("overrides").EnumerateArray().Select(row => row.Clone()).ToList();
                // userstore.MergeSectionOverrides: with listed_ids only the listed and named rows are replaced; without it the body is the page.
                if (payload.TryGetProperty("listed_ids", out var listed))
                {
                    string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
                    var listedKeys = listed.EnumerateArray().Select(id => id.GetString()!).ToHashSet();
                    var namedSections = writes.Select(row => Text(row, "section_id")).Where(id => id != null).ToHashSet();
                    var namedIds = writes.Where(row => Text(row, "section_id") == null).Select(row => Text(row, "id")).Where(id => id != null).ToHashSet();
                    writes = SavedHomeOverrides.Where(row =>
                    {
                        var section = Text(row, "section_id"); var key = section ?? Text(row, "id");
                        return !(listedKeys.Contains(key!) || (section != null ? namedSections : namedIds).Contains(key));
                    }).Concat(writes).ToList();
                }
                SavedHomeOverrides = writes;
                foreach (var row in SavedHomeOverrides.Where(row => row.TryGetProperty("id", out var id) && id.GetString() == "home-fixture"))
                {
                    if (row.TryGetProperty("title", out var title)) HomeTitle = title.GetString()!;
                    HomeHidden = row.TryGetProperty("hidden", out var hidden) && hidden.GetBoolean();
                    HomeFeatured = row.TryGetProperty("featured", out var featured) && featured.GetBoolean();
                }
            }
            return response;
        }
    }
}
