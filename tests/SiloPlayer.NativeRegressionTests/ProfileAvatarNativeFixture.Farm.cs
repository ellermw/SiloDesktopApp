using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin.Users;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Views.Dialogs;

/// <summary>The farm avatar picker of the viewer's profile editor (official #6220), driven through the real dialog.</summary>
internal static partial class ProfileAvatarNativeFixture
{
    private const string Hint = "Select an avatar or leave it blank to show initials.";

    private static async Task FarmPickerAsync(Window window, Panel owner, Wire wire)
    {
        owner.Children.Clear();
        await ResizeAsync(window, owner, 1440, 1000);
        var bea = new Profile { Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "preset:farm-bea", AvatarSource = "preset" };

        // Settings must distinguish a stale card from a user cancelling the editor.
        var missing = await ProfileEditorDialog.ShowWithContextAsync(owner.XamlRoot, new Profile { Id = "deleted" });
        Check(missing.ProfileMissing && missing.Profile == null, "A deleted profile looked like an ordinary cancellation");

        // A stored farm picture: its category first, its tile marked, the preview showing it.
        var (dialog, closed) = await OpenAsync(owner, wire, bea);
        Check(Selected(dialog) == "farmers" && Tiles(dialog).Length == 16, "A stored farmer does not open the picker on Farmers with its sixteen pictures");
        Check(Marked(dialog) == "farm-bea" && Status(dialog) == "Bea with a red headband" && Loaded(Preview(dialog)) && Initials(dialog).Visibility == Visibility.Collapsed,
            "The stored picture is not the one marked and previewed, loaded");
        Check(Categories(dialog).All(button => Pattern(button) != null) && Categories(dialog).Count(button => Pattern(button)!.ToggleState == ToggleState.On) == 1,
            "The category buttons do not report a pressed state");
        Check(Columns(dialog) == 8, "The wide picker does not use eight columns");
        await ShowPickerAsync(dialog);
        Check(Tiles(dialog).All(tile => tile.ActualWidth is > 40 and <= 88 && Math.Abs(tile.ActualWidth - tile.ActualHeight) < 1),
            "The farm pictures are not round tiles of one size");
        Check(Tiles(dialog).All(tile => tile.Focus(FocusState.Keyboard) && AutomationProperties.GetName(tile).Length > 0 && ToolTipService.GetToolTip(tile) is string),
            "A farm picture cannot be reached by keyboard or has no name");
        await ShowPickerAsync(dialog);
        await CaptureAsync(dialog, "farm-editor-wide-farmers.png");
        foreach (var category in FarmAvatars.Categories)
        {
            await CategoryAsync(dialog, category.Id);
            Check(Selected(dialog) == category.Id && Tiles(dialog).Select(Id).SequenceEqual(category.Avatars.Select(avatar => avatar.Id)),
                "The " + category.Id + " button does not show the official pictures in order");
            Check(Tiles(dialog).Count(tile => tile.IsChecked == true) == (category.Id == "farmers" ? 1 : 0), "Another category marks a picture that was not chosen");
            if (category.Id != "farmers") await CaptureAsync(dialog, $"farm-editor-wide-{category.Id}.png");
        }

        // A picture the server cannot deliver reads as its name and still selects; pressing it again leaves initials.
        await CategoryAsync(dialog, "animals");
        Check(Fallback(Tile(dialog, "farm-hen")) is { Visibility: Visibility.Visible, Text: "Hen" }, "A picture that failed to load does not show its name");
        Toggle(Tile(dialog, "farm-hen")); await Task.Delay(200);
        Check(Marked(dialog) == "farm-hen" && Status(dialog) == "Hen", "A picture that failed to load cannot be chosen");
        await Task.Delay(500);
        Check(Preview(dialog).Visibility == Visibility.Collapsed && Initials(dialog) is { Visibility: Visibility.Visible, Text: "A" },
            "A picture that failed to load leaves an empty preview instead of initials");
        ((ScrollViewer)dialog.Content).ChangeView(null, 0, null, true);
        await CaptureAsync(dialog, "farm-editor-wide-failed-preview.png");
        Toggle(Tile(dialog, "farm-hen")); await Task.Delay(200);
        Check(Marked(dialog) == "" && Status(dialog) == "Initials fallback" && Preview(dialog).Visibility == Visibility.Collapsed,
            "Pressing the chosen picture again does not leave initials");
        await CaptureAsync(dialog, "farm-editor-wide-initials.png");
        var body = await SaveAsync(dialog, closed, wire);
        Check(body.ContainsKey("avatar") && body["avatar"] is null, "Clearing the picture does not send a null avatar");
        Program.Log("PASS: farm picker shows the five categories, marks, previews, deselects and clears the avatar with null.");

        // A reconnect while editing the active profile must not turn the result Settings needs into a cancellation.
        var client = (SiloApiClient)SiloPlayer.App.Services.GetService(typeof(SiloApiClient))!;
        client.SetProfile(bea.Id);
        (dialog, closed) = await OpenAsync(owner, wire, bea);
        All<TextBox>(dialog).Single(box => box.Text == "Avery").Text = "Avery Two";
        All<PasswordBox>(dialog).Single().Password = "1234";
        await Task.Delay(100);
        Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Transport catch-up did not run");
        body = await SaveAsync(dialog, closed, wire);
        Check(body["name"]!.GetValue<string>() == "Avery Two" && !body.ContainsKey("avatar"), "An unrelated edit writes the avatar");
        var result = await closed;
        Check(result.Profile?.Id == client.ProfileId && result.Pin == "1234", "Reconnect discarded the saved active profile or its submitted PIN");
        client.ClearProfile();

        (dialog, closed) = await OpenAsync(owner, wire, bea);
        await CategoryAsync(dialog, "animals");
        Toggle(Tile(dialog, "farm-cow")); await Task.Delay(200);
        body = await SaveAsync(dialog, closed, wire);
        Check(body["avatar"]!.GetValue<string>() == "preset:farm-cow", "A chosen picture is not saved as preset:farm-<id>");

        // A new profile starts with no picture, and sends the one chosen.
        (dialog, closed) = await OpenAsync(owner, wire, null);
        Check(Selected(dialog) == "animals" && Marked(dialog) == "" && Status(dialog) == "Initials fallback", "A new profile starts with a picture");
        All<TextBox>(dialog).First(box => box.PlaceholderText == "Alex").Text = "Robin";
        Toggle(Tile(dialog, "farm-pig")); await Task.Delay(200);
        body = await SaveAsync(dialog, closed, wire);
        Check(body["avatar"]!.GetValue<string>() == "preset:farm-pig", "A new profile does not send the chosen picture");

        // A retired reference marks nothing and stays stored.
        (dialog, closed) = await OpenAsync(owner, wire, new Profile { Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "preset:avatar-3", AvatarSource = "preset" });
        Check(Selected(dialog) == "animals" && Marked(dialog) == "" && Status(dialog) == "Initials fallback", "An unknown stored avatar marks a picture");
        body = await SaveAsync(dialog, closed, wire);
        Check(!body.ContainsKey("avatar"), "An unknown stored avatar is overwritten by a save that did not touch it");
        (dialog, closed) = await OpenAsync(owner, wire, new Profile
        {
            Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "preset:farm-red-tractor",
            AvatarSource = "preset", AvatarUrl = "https://avatars.invalid/profile-avatars/farm-red-tractor.png",
        });
        Check(Marked(dialog) == "" && Status(dialog) == "Profile avatar" && Loaded(Preview(dialog)),
            "A saved picture outside the fallback catalog lost its preview.");
        body = await SaveAsync(dialog, closed, wire);
        Check(!body.ContainsKey("avatar"), "A missing catalog caused a replacement avatar write.");
        Program.Log("PASS: farm picker save bodies: unrelated edit omits, chosen and new send preset:farm-*, unknown reference is kept.");

        await PendingUploadAsync(owner, wire);
        await AdminPreviewAsync(owner);

        await ResizeAsync(window, owner, 460, 900);
        (dialog, closed) = await OpenAsync(owner, wire, bea);
        await ShowPickerAsync(dialog);
        Check(Columns(dialog) == 4, "The narrow picker does not use four columns");
        var picker = Picker(dialog)!;
        Check(Categories(dialog).All(button =>
        {
            var left = button.TransformToVisual(picker).TransformPoint(new()).X;
            return left >= -.5 && left + button.ActualWidth <= picker.ActualWidth + .5 && button.ActualWidth > 40;
        }) && Categories(dialog).Select(button => Math.Round(button.TransformToVisual(picker).TransformPoint(new()).Y)).Distinct().Count() > 1,
            "Category buttons are clipped instead of wrapping in a narrow window");
        Check(Tiles(dialog).All(tile => Math.Abs(tile.ActualWidth - tile.ActualHeight) < 1), "Narrow farm pictures are not square");
        await CaptureAsync(dialog, "farm-editor-narrow.png");
        await CloseAsync(dialog, closed);

        // A server without the capability gets no picker; uploads are offered as before.
        await ResizeAsync(window, owner, 1440, 1000);
        wire.Farm = false;
        var reads = wire.CatalogReads.Count;
        (dialog, closed) = await OpenAsync(owner, wire, new Profile { Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "preset:avatar-3", AvatarSource = "preset" });
        Check(Picker(dialog) == null && All<ToggleButton>(dialog).All(tile => !Id(tile).StartsWith("farm-", StringComparison.Ordinal))
            && All<Button>(dialog).Any(button => button.Content as string == "Choose image") && Status(dialog) == "Initials fallback",
            "A server without farm avatars is still offered the picker");
        await CaptureAsync(dialog, "farm-editor-unsupported-wide.png");
        body = await SaveAsync(dialog, closed, wire);
        Check(!body.ContainsKey("avatar") && wire.CatalogReads.Count == reads, "A server without farm avatars receives an avatar write or catalog read");
        wire.Farm = true;
        Program.Log("PASS: farm picker wraps in a narrow window and is absent without farm_avatars_supported.");

        Check(wire.PublicPictures.Contains("/profile-avatars/farm-bea.png"), "The server without a catalog lost its public fallback");
        // A different origin keeps the legacy editor's warm pictures from masking premature public reads.
        client.SetBaseUrl("https://signed.avatars.invalid");
        wire.PublicPictures.Clear();
        // Official #6326. The names come from the response, including icons not in the bundled catalog.
        var additions = new Dictionary<string, string>
        {
            ["animals"] = "laughing-cow startled-hen winking-pig sleeping-sheep honking-goose highland-calf excited-puppy skeptical-owl laughing-horse startled-rabbit smirking-fox grumpy-llama happy-frog sleepy-duckling proud-turkey nervous-raccoon",
            ["farmers"] = "laughing-farmer surprised-farmer winking-farmer skeptical-farmer whistling-farmer grinning-farmer doubtful-farmer smiling-farmer",
            ["buildings"] = "greenhouse water-tower produce-stand watermill",
            ["machines"] = "red-tractor milk-tanker crop-duster farm-quad",
        };
        wire.Catalog = System.Text.Json.JsonSerializer.Serialize(new
        {
            categories = FarmAvatars.Categories.Select(group => new
            {
                id = group.Id, label = group.Label,
                presets = group.Avatars.Select(icon => icon.Id)
                    .Concat((additions.GetValueOrDefault(group.Id) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(icon => "farm-" + icon))
                    .Select(id => new { id, label = "Catalog " + id, url = "/profile-avatars/" + id + ".png",
                        image_url = "/api/v2/profile-avatars/" + id + ".0123456789abcdef0123456789abcdef.png?exp=4102444800&sig=fixture" }),
            }),
        });
        var tractor = new Profile { Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "preset:farm-red-tractor", AvatarSource = "preset",
            AvatarUrl = client.ResolveServerUrl("/api/v2/profile-avatars/farm-red-tractor.0123456789abcdef0123456789abcdef.png?exp=4102444800&sig=fixture") };
        var catalog = wire.Catalog;
        wire.Catalog = catalog.Replace("sig=fixture", "sig=fixture-expired");
        reads = wire.CatalogReads.Count;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.CatalogDelay = release.Task;
        (dialog, closed) = await OpenAsync(owner, wire, tractor);
        await UntilAsync(() => Loaded(Preview(dialog)), "The saved signed preview was not used during discovery");
        Check(wire.PublicPictures.IsEmpty, "Public pictures were read before discovery finished");
        Check(Tile(dialog, "farm-cow").Focus(FocusState.Keyboard), "Could not focus the fallback cow");
        wire.Catalog = catalog;
        release.SetResult();
        await UntilAsync(() => Status(dialog) == "Catalog farm-red-tractor", "Delayed discovery did not finish");
        await UntilAsync(() => wire.ExpiredPictures.Count >= 2 && wire.SignedPictures.Contains("farm-cow") &&
            All<Ellipse>(Tile(dialog, "farm-cow")).Any(Loaded) && Fallback(Tile(dialog, "farm-hen"))?.Visibility == Visibility.Visible,
            "Rejected cold pictures were not retried with the refreshed catalog");
        Check(wire.CatalogReads.Count == reads + 2 && wire.SignedPictures.Count(id => id == "farm-hen") == 1,
            "Rejected pictures did not share one bounded refresh");
        Check(wire.PublicPictures.IsEmpty, "Signed discovery or renewal fell back to public pictures");
        Check(Selected(dialog) == "animals" && FocusedTile(dialog) == "farm-cow", "Discovery moved focus to the stored preset's category");
        wire.CatalogDelay = null;
        var locales = LocaleService.Shared;
        var original = locales.Current.Resolution;
        try
        {
            wire.Catalog = catalog!.Replace("Catalog farm-red-tractor", "Roter Traktor");
            ApplyGerman();
            await UntilAsync(() => Status(dialog) == "Roter Traktor", "The new catalog did not replace the retained label");
            Check(FocusedTile(dialog) == "farm-cow", "The locale refresh lost keyboard focus");
            await CloseAsync(dialog, closed);
        }
        finally
        {
            wire.Catalog = catalog;
            locales.Apply(locales.Create(original));
        }

        (dialog, closed) = await OpenAsync(owner, wire, tractor);
        await UntilAsync(() => Selected(dialog) == "machines" && Marked(dialog) == "farm-red-tractor", "Newly discovered preset was not selected");
        Check(Status(dialog) == "Catalog farm-red-tractor" && wire.CatalogReads.Last() == "?locale=en", "Preview did not use the requested locale and catalog label");
        var total = 0;
        foreach (var group in FarmAvatars.Categories)
        {
            await CategoryAsync(dialog, group.Id);
            total += Tiles(dialog).Length;
        }
        Check(total == 72, "The expanded catalog should offer all 72 choices");
        await CategoryAsync(dialog, "animals");
        // Official #6775: with a catalog that signs them, the tiles read the signed pictures.
        await UntilAsync(() => wire.SignedPictures.Contains("farm-skeptical-owl"), "The catalog's signed picture was not read");
        var owl = Tile(dialog, "farm-skeptical-owl");
        Check(AutomationProperties.GetName(owl) == "Catalog farm-skeptical-owl", "New preset's localized accessible name missing");
        Toggle(owl);
        await Task.Delay(200);
        await CaptureAsync(dialog, "farm-editor-catalog-animals.png");
        Check(owl.Focus(FocusState.Keyboard), "Could not focus the chosen owl");
        wire.Catalog = null;
        try
        {
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.CatalogDelay = release.Task;
            ApplyGerman();
            Check(FocusedTile(dialog) == "farm-skeptical-owl" && Marked(dialog) == "farm-skeptical-owl" && Status(dialog) == "Catalog farm-skeptical-owl",
                "The pending locale request lost the focused selection or preview");
            release.SetResult();
            await UntilAsync(() => wire.CatalogReads.Last() == "?locale=de" && Loaded(Preview(dialog)), "Failed locale refresh lost the viewer picture");
            Check(FocusedTile(dialog) == "farm-skeptical-owl" && Marked(dialog) == "farm-skeptical-owl" && Status(dialog) == "Catalog farm-skeptical-owl",
                "Failed locale refresh lost the viewer selection or caption");
            body = await SaveAsync(dialog, closed, wire);
            Check(body["avatar"]!.GetValue<string>() == "preset:farm-skeptical-owl", "Discovered icon was not saved");
        }
        finally
        {
            wire.CatalogDelay = null;
            wire.Catalog = catalog;
            locales.Apply(locales.Create(original));
        }
        await AdminCatalogAsync(owner, client, wire);
        Program.Log("PASS: 72 server choices, saved category, localized labels, exact selected reference.");
    }

    private static string? FocusedTile(ContentDialog dialog) =>
        Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot) is ToggleButton tile ? Id(tile) : null;

    private static void ApplyGerman() => LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve("de", ["en-US"], "en-US")));

    private static async Task AdminCatalogAsync(Panel owner, SiloApiClient client, Wire wire)
    {
        client.SetBaseUrl("https://signed.avatars.invalid:8443");
        wire.PublicPictures.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.CatalogDelay = release.Task;
        var type = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Views.Admin.AdminUsersProfileForm", true)!;
        var saved = new JsonObject { ["id"] = "p2", ["name"] = "Avery", ["avatar"] = "preset:farm-red-tractor", ["avatar_source"] = "preset",
            ["avatar_url"] = "/profile-avatars/farm-red-tractor.png" };
        using var form = (IDisposable)type.GetConstructors(Hidden).Single().Invoke([saved, false, Array.Empty<JsonObject>(), new AdminProfileSupport(false, false, false, true), client, null, null]);
        var content = (FrameworkElement)type.GetProperty("Content", Hidden)!.GetValue(form)!;
        owner.Children.Add(content);
        var original = LocaleService.Shared.Current.Resolution;
        var catalog = wire.Catalog;
        try
        {
            ToggleButton? TileById(string id) => All<ToggleButton>(content).FirstOrDefault(tile => Id(tile) == id);
            await UntilAsync(() => TileById("farm-cow") != null, "The pending admin picker was not accessible");
            Check(wire.PublicPictures.IsEmpty, "Admin requested public pictures before discovery");
            release.SetResult();
            wire.CatalogDelay = null;
            await UntilAsync(() => TileById("farm-red-tractor")?.IsChecked == true, "Admin form did not mark a discovered avatar");
            await UntilAsync(() => All<Ellipse>(TileById("farm-red-tractor")!).Any(Loaded), "Signed admin tile did not load");
            Check(wire.PublicPictures.IsEmpty, "Admin requested public pictures despite signed discovery");
            Check(All<TextBlock>(content).Any(label => label.Text == "Catalog farm-red-tractor"), "Admin form lost the catalog caption");
            Toggle(TileById("farm-milk-tanker")!);
            var reads = wire.CatalogReads.Count;
            wire.Catalog = null;
            ApplyGerman();
            var picture = (Ellipse)type.GetField("_previewImage", Hidden)!.GetValue(form)!;
            var caption = (TextBlock)type.GetField("_previewLabel", Hidden)!.GetValue(form)!;
            await UntilAsync(() => wire.CatalogReads.Count > reads && wire.CatalogReads.Last() == "?locale=de" && Loaded(picture),
                "Failed locale refresh lost the admin picture");
            Check(TileById("farm-milk-tanker")?.IsChecked == true && caption.Text == "Catalog farm-milk-tanker",
                "Failed locale refresh lost the admin selection or caption");
            var body = (JsonObject)type.GetMethod("Body", Hidden)!.Invoke(form, null)!;
            Check(body["avatar"]?.GetValue<string>() == "preset:farm-milk-tanker", "Admin form did not save the discovered preset");
            Toggle(TileById("farm-milk-tanker")!);
            body = (JsonObject)type.GetMethod("Body", Hidden)!.Invoke(form, null)!;
            Check(picture.Visibility == Visibility.Collapsed && body.ContainsKey("avatar") && body["avatar"] == null,
                "The retained preset could not be cleared");
        }
        finally
        {
            wire.CatalogDelay = null;
            owner.Children.Remove(content);
            wire.Catalog = catalog;
            LocaleService.Shared.Apply(LocaleService.Shared.Create(original));
        }
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>The editor itself, for what only its own members can start: a chosen file.</summary>
    private static async Task<(object Editor, ContentDialog Dialog, Task Closed)> ConstructAsync(Panel owner, Profile profile)
    {
        var api = (AuthApi)SiloPlayer.App.Services.GetService(typeof(AuthApi))!;
        var editor = typeof(ProfileEditorDialog).GetConstructors(Hidden).Single().Invoke([owner.XamlRoot, profile, Array.Empty<Library>(), true, api, false, false, false]);
        typeof(ProfileEditorDialog).GetMethod("ConfigureFarmAvatars", Hidden)!.Invoke(editor, [true]);
        var dialog = (ContentDialog)typeof(ProfileEditorDialog).GetField("_dialog", Hidden)!.GetValue(editor)!;
        var closed = dialog.ShowAsync().AsTask();
        await UntilAsync(() => All<Button>(dialog).Any(button => button.Name == "CloseButton"), "The upload editor did not open");
        await Task.Delay(700);
        return (editor, dialog, closed);
    }

    private static Profile Cow() => new() { Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "preset:farm-cow", AvatarSource = "preset" };
    private static object? Field(object editor, string name) => typeof(ProfileEditorDialog).GetField(name, Hidden)!.GetValue(editor);
    private static Task UseFileAsync(object editor, byte[] bytes) =>
        (Task)typeof(ProfileEditorDialog).GetMethod("UseAvatarFileAsync", Hidden)!.Invoke(editor, ["photo.png", bytes, "image/png"])!;

    /// <summary>A chosen file is previewed and uploaded; a farm picture pressed after it, or while it is being read, replaces it.</summary>
    private static async Task PendingUploadAsync(Panel owner, Wire wire)
    {
        var photo = FarmAvatarArt.Png("photo");
        var (editor, dialog, closed) = await ConstructAsync(owner, Cow());
        await UseFileAsync(editor, photo);
        await Task.Delay(300);
        var hint = All<TextBlock>(Picker(dialog)!).Single(text => text.Text == Hint);
        var remove = All<Button>(dialog).Single(button => button.Content as string == "Remove");
        Check(Status(dialog) == "Custom upload selected" && hint.Visibility == Visibility.Collapsed && remove.Visibility == Visibility.Visible && Marked(dialog) == "",
            "A chosen file is not previewed over the stored picture");
        await CaptureAsync(dialog, "farm-editor-wide-upload.png");
        // Saved with the file: the edit leaves the avatar out, and the file follows it.
        wire.Upload = null;
        var body = await SaveAsync(dialog, closed, wire);
        Check(!body.ContainsKey("avatar") && wire.Upload is { } sent && sent.AsSpan().IndexOf(photo) >= 0, "A chosen file is not uploaded after an edit that leaves the avatar out");

        // A picture pressed after the file replaces it: only the preset is sent.
        (editor, dialog, closed) = await ConstructAsync(owner, Cow());
        await UseFileAsync(editor, photo);
        Toggle(Tile(dialog, "farm-cow")); await Task.Delay(300);
        hint = All<TextBlock>(Picker(dialog)!).Single(text => text.Text == Hint);
        remove = All<Button>(dialog).Single(button => button.Content as string == "Remove");
        Check(Status(dialog) == "Cow" && Marked(dialog) == "farm-cow" && hint.Visibility == Visibility.Visible && remove.Visibility != Visibility.Visible
            && Field(editor, "_avatarFileBytes") == null, "Choosing a farm picture does not drop the chosen file");
        wire.Upload = null;
        body = await SaveAsync(dialog, closed, wire);
        Check(body["avatar"]!.GetValue<string>() == "preset:farm-cow" && wire.Upload == null, "A dropped file is still uploaded, or the pressed picture is not sent");
        Program.Log("PASS: farm picker uploads a chosen file, and a picture pressed after it replaces it.");

        // A press while the file is still being read is the newer choice.
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(Program.ResultDirectory, "chosen-avatar.png"));
        await File.WriteAllBytesAsync(path, photo);
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var read = typeof(ProfileEditorDialog).GetMethod("ReadAvatarFileAsync", Hidden)!;
        (editor, dialog, closed) = await ConstructAsync(owner, Cow());
        var reading = (Task)read.Invoke(editor, [file])!;
        Check(!reading.IsCompleted, "The file was read before a picture could be pressed");
        Toggle(Tile(dialog, "farm-pig"));
        Check(dialog.IsPrimaryButtonEnabled, "Superseding the pending file did not restore Save");
        await reading; await Task.Delay(300);
        Check(Field(editor, "_avatarFileBytes") == null && Marked(dialog) == "farm-pig" && Status(dialog) == "Pig", "A slow file read undoes a later choice");
        await (Task)read.Invoke(editor, [file])!;
        await Task.Delay(300);
        Check(Field(editor, "_avatarFileBytes") is byte[] && Status(dialog) == "Custom upload selected", "A file chosen and left alone is not read");
        await CloseAsync(dialog, closed);
        Program.Log("PASS: farm picker drops a file read that finishes after a later choice.");

        // Hold the image bytes until a click already queued when Save was disabled has reached the editor.
        (editor, dialog, closed) = await ConstructAsync(owner, Cow());
        Toggle(Tile(dialog, "farm-pig"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowFile = await Windows.Storage.StorageFile.CreateStreamedFileAsync("photo.png", async stream =>
        {
            using (stream)
            {
                await release.Task;
                await stream.WriteAsync(photo.AsBuffer());
            }
        }, null);
        wire.LastWrite = null; wire.Upload = null; wire.Deletes = 0;
        reading = (Task)read.Invoke(editor, [slowFile])!;
        try
        {
            Check(!reading.IsCompleted && !dialog.IsPrimaryButtonEnabled, "Save is enabled during the file read");
            var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.PrimaryButtonClick += (_, _) => clicked.TrySetResult();
            // Force delivery to exercise the handler guard as well as the disabled button.
            dialog.IsPrimaryButtonEnabled = true;
            Invoke(All<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
            await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dialog.IsPrimaryButtonEnabled = false;
            Check(!reading.IsCompleted && !closed.IsCompleted && wire.LastWrite == null && wire.Upload == null && wire.Deletes == 0,
                "Save committed the previous avatar before the file was read");
        }
        finally { release.TrySetResult(); }
        await reading.WaitAsync(TimeSpan.FromSeconds(10));
        Check(dialog.IsPrimaryButtonEnabled && Status(dialog) == "Custom upload selected", "The completed read did not restore Save with the chosen file");
        body = await SaveAsync(dialog, closed, wire);
        Check(!body.ContainsKey("avatar") && wire.Upload is { } uploaded && uploaded.AsSpan().IndexOf(photo) >= 0 && wire.Deletes == 0,
            "Saving after a delayed read committed the stale preset or lost the upload");

        // Removing a stored upload: the server answers 204 and the editor closes with the avatar gone.
        (editor, dialog, closed) = await ConstructAsync(owner, new Profile { Id = "p1", Name = "Avery", IsPrimary = true, Avatar = "upload:x", AvatarSource = "upload", AvatarUrl = "https://avatars.invalid/photo.png" });
        Check(Status(dialog) == "Custom upload" && Loaded(Preview(dialog)), "A stored upload is not previewed");
        Invoke(All<Button>(dialog).Single(button => button.Content as string == "Remove")); await Task.Delay(200);
        Check(Status(dialog) == "Initials fallback", "Remove does not preview initials");
        wire.Deletes = 0;
        body = await SaveAsync(dialog, closed, wire);
        var saved = (Profile?)typeof(ProfileEditorDialog).GetProperty("SavedProfile")!.GetValue(editor);
        Check(!body.ContainsKey("avatar") && wire.Deletes == 1 && saved?.AvatarSource == "none", "Removing an upload reports the profile as it was before");
        Program.Log("PASS: farm picker removes a stored upload through the 204 delete.");
    }

    /// <summary>The administrator's preview: the same initials rule, and the web's caption for an upload it cannot address.</summary>
    private static async Task AdminPreviewAsync(Panel owner)
    {
        var type = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Views.Admin.AdminUsersProfileForm", true)!;
        var client = (SiloApiClient)SiloPlayer.App.Services.GetService(typeof(SiloApiClient))!;
        foreach (var (avatar, source, url, caption, picture) in new (string, string, string?, string, bool)[]
                 {
                     ("upload:x", "upload", null, "Initials fallback", false),
                     ("upload:x", "upload", "/photo.png", "Custom upload", true),
                     ("preset:farm-cow", "preset", "/profile-avatars/farm-cow.png", "Cow", true),
                     ("preset:farm-hen", "preset", "/profile-avatars/farm-hen.png", "Hen", false),
                     ("preset:farm-red-tractor", "preset", "/profile-avatars/farm-red-tractor.png", "Profile avatar", true),
                 })
        {
            var saved = new JsonObject { ["id"] = "p2", ["name"] = "Avery", ["avatar"] = avatar, ["avatar_source"] = source, ["avatar_url"] = url };
            var form = (IDisposable)type.GetConstructors(Hidden).Single().Invoke([saved, false, Array.Empty<JsonObject>(), new AdminProfileSupport(false, false, false, true), client, null, null]);
            var content = (FrameworkElement)type.GetProperty("Content", Hidden)!.GetValue(form)!;
            owner.Children.Add(content);
            object Part(string name) => type.GetField(name, Hidden)!.GetValue(form)!;
            var circle = (Ellipse)Part("_previewImage");
            var initial = (TextBlock)Part("_initial");
            bool Right() => ((TextBlock)Part("_previewLabel")).Text == caption && (picture ? Loaded(circle) && initial.Visibility == Visibility.Collapsed
                : circle.Visibility == Visibility.Collapsed && initial.Visibility == Visibility.Visible);
            // A picture that should fail is given time to fail; one that should open is waited for.
            await Task.Delay(900);
            for (var wait = 0; wait < 100 && !Right(); wait++) await Task.Delay(50);
            Check(Right(), $"Admin preview of {avatar} ({url ?? "no address"}) is wrong: caption={((TextBlock)Part("_previewLabel")).Text}, picture={circle.Visibility}, "
                + $"initials={initial.Visibility}, decoded={(circle.Fill as ImageBrush)?.ImageSource is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }}");
            owner.Children.Remove(content);
            form.Dispose();
        }
        Program.Log("PASS: admin profile preview shows initials until a picture opens and captions an unaddressable upload as initials.");
    }

    private static async Task<(ContentDialog, Task<ProfileEditorResult>)> OpenAsync(Panel owner, Wire wire, Profile? profile)
    {
        // Only the id on a retained card is reliable. The fresh list supplies the saved avatar and other fields.
        wire.OpeningProfile = profile;
        var closed = ProfileEditorDialog.ShowWithContextAsync(owner.XamlRoot, profile == null ? null : new Profile { Id = profile.Id });
        ContentDialog? dialog = null;
        await UntilAsync(() =>
        {
            dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(owner.XamlRoot).SelectMany(popup => All<ContentDialog>(popup.Child)).FirstOrDefault();
            return dialog != null && All<Button>(dialog).Any(button => button.Name == "PrimaryButton");
        }, "The profile editor did not open");
        // The pictures, or their names, settle after the dialog shows.
        await Task.Delay(700);
        return (dialog!, closed);
    }

    private static async Task<JsonObject> SaveAsync(ContentDialog dialog, Task closed, Wire wire)
    {
        wire.LastWrite = null;
        Invoke(All<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
        await closed.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Check(wire.LastWrite != null, "Saving wrote no profile");
        return wire.LastWrite!;
    }

    private static async Task CloseAsync(ContentDialog dialog, Task closed)
    {
        Invoke(All<Button>(dialog).Single(button => button.Name == "CloseButton"));
        await closed.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
    }

    private static async Task CategoryAsync(ContentDialog dialog, string category)
    {
        Invoke(Categories(dialog).Single(button => (string)button.Tag == category));
        await Task.Delay(600);
        await ShowPickerAsync(dialog);
    }

    /// <summary>Scrolls the editor so the picker is what a capture shows.</summary>
    private static async Task ShowPickerAsync(ContentDialog dialog)
    {
        var scroll = (ScrollViewer)dialog.Content;
        scroll.UpdateLayout();
        var top = Picker(dialog)!.TransformToVisual((UIElement)scroll.Content).TransformPoint(new()).Y;
        scroll.ChangeView(null, Math.Max(0, top - 12), null, true);
        await Task.Delay(250);
    }

    private static StackPanel? Picker(ContentDialog dialog) => All<StackPanel>(dialog).SingleOrDefault(panel => panel.Name == "FarmAvatarPicker");
    private static Button[] Categories(ContentDialog dialog) => All<Button>(Picker(dialog)!).Where(button => AutomationProperties.GetAutomationId(button).StartsWith("FarmCategory_", StringComparison.Ordinal)).ToArray();
    private static IToggleProvider? Pattern(Button button) => FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Toggle) as IToggleProvider;
    private static string Selected(ContentDialog dialog) => (string)Categories(dialog).Single(button => Pattern(button)?.ToggleState == ToggleState.On).Tag;
    private static TextBlock Initials(ContentDialog dialog) => All<TextBlock>(Card(dialog)).First();
    /// <summary>The circle holds a picture that opened.</summary>
    // Asked of the bitmap itself: the converter's load outcome is keyed on its managed wrapper, which a re-read need not give back.
    private static bool Loaded(Ellipse circle) => circle.Visibility == Visibility.Visible
        && circle.Fill is ImageBrush { ImageSource: Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 } };
    private static ToggleButton[] Tiles(ContentDialog dialog) => All<ToggleButton>(Picker(dialog)!).Where(tile => AutomationProperties.GetAutomationId(tile).StartsWith("FarmAvatar_", StringComparison.Ordinal)).ToArray();
    private static string Id(ToggleButton tile) => tile.Tag as string ?? "";
    private static ToggleButton Tile(ContentDialog dialog, string id) => Tiles(dialog).Single(tile => Id(tile) == id);
    private static string Marked(ContentDialog dialog) => string.Join(",", Tiles(dialog).Where(tile => tile.IsChecked == true).Select(Id));
    private static int Columns(ContentDialog dialog) => ((Grid)VisualTreeHelper.GetParent(Tiles(dialog)[0])).ColumnDefinitions.Count;
    private static TextBlock? Fallback(ToggleButton tile) => All<TextBlock>(tile).SingleOrDefault();
    private static Border Card(ContentDialog dialog) => All<Border>(dialog).Single(border => border.Name == "ProfileAvatarPreviewCard");
    private static string Status(ContentDialog dialog) => All<TextBlock>(Card(dialog)).Last().Text;
    private static Ellipse Preview(ContentDialog dialog) => All<Ellipse>(Card(dialog)).Single(ellipse => ellipse.Width == 96);
    private static void Toggle(ToggleButton tile) => new ToggleButtonAutomationPeer(tile).Toggle();
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in All<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static async Task UntilAsync(Func<bool> ready, string message)
    {
        for (var i = 0; i < 200; i++) { if (ready()) return; await Task.Delay(50); }
        throw new InvalidOperationException(message);
    }

    private static async Task ResizeAsync(Window window, Panel owner, int width, int height)
    {
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
        await UntilAsync(() => Math.Abs(owner.XamlRoot.Size.Width - width) < 2, "The window did not resize");
        await Task.Delay(200);
    }

    private static async Task CaptureAsync(ContentDialog dialog, string name)
    {
        var card = All<Border>(dialog).Single(border => border.Name == "BackgroundElement");
        card.UpdateLayout();
        await Task.Delay(400);
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(card);
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(System.IO.Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, Windows.Storage.CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
        Program.Log("PASS: " + name + " captured (" + bitmap.PixelWidth + "x" + bitmap.PixelHeight + ")");
    }
}
