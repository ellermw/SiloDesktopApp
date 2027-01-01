using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views.Dialogs;

internal static class MarkerVersionPickerNativeFixture
{
    internal static async Task RunAsync(FrameworkElement owner, FieldInfo servicesSlot, IServiceProvider original)
    {
        var parentServices = (IServiceProvider)servicesSlot.GetValue(null)!;
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://marker-versions.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", Role = "admin" });
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "marker-version-settings"));
        var accessibility = new AccessibilityService(local, new ThemeService(local, new SettingsApi(client)));
        servicesSlot.SetValue(null, new Services(original, client, auth, accessibility));

        var first = new FileVersion { FileId = 11, FileName = "Theatrical.WEB-DL.mkv", Resolution = "2160p", FileSize = 4_000_000_000 };
        var part1 = new FileVersion { FileId = 12, FileName = "Split.Part1.mkv", Resolution = "1080p", PresentationPartIndex = 1, PresentationPartTotal = 2 };
        var part2 = new FileVersion { FileId = 13, FileName = "Split.Part2.mkv", Resolution = "1080p", PresentationPartIndex = 2, PresentationPartTotal = 2 };
        var alternate = new FileVersion { FileId = 21, FileName = "Directors.WEB-DL.mkv", Resolution = "2160p", FileSize = 4_000_000_000 };
        FileVersion[] versions = [part1, first, alternate, part2];
        PlaybackVariant[] variants =
        [
            new() { EditionKey = "theatrical", EditionRaw = "Cinema Cut", Parts = [new() { PartIndex = 1, Versions = [first] }] },
            new() { EditionKey = "theatrical", EditionRaw = "Cinema Cut", Parts = [new() { PartIndex = 1, Versions = [part1] }, new() { PartIndex = 2, Versions = [part2] }] },
            new() { EditionKey = "director", EditionRaw = "Cinema Cut", Parts = [new() { PartIndex = 1, Versions = [alternate] }] },
        ];

        try
        {
            var dialog = New(versions, variants, alternate.FileId);
            var showing = dialog.ShowAsync();
            try
            {
                await Until(() => dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 21"));
                var picker = Picker(dialog) ?? throw new InvalidOperationException("Marker version chooser was not rendered.");
                Check(File(picker.SelectedItem).FileId == 21 && Start(dialog).Text == "1:21" && HasText(dialog, "Directors.WEB-DL.mkv"),
                    "The editor opens on the title page's selected file and shows its file name.");
                var options = picker.Items.Cast<ComboBoxItem>().ToArray();
                Check(options.Select(option => File(option).FileId).SequenceEqual([11, 12, 13, 21]),
                    "The chooser retains title edition and quality order, with later split parts after the main versions.");
                Check(Label(options[0]).Contains("Cinema Cut · 2160p · 4.0 GB · WEB-DL") && Label(options[0]).Contains(first.FileName!) &&
                    Label(options[3]).Contains(alternate.FileName!) && Label(options[1]).Contains("Part 1") && Label(options[2]).Contains("Part 2"),
                    "Colliding editions show source, size and file names, and split parts carry their number.");
                Check(AutomationProperties.GetName(picker) == "Version" && picker.TransformToVisual(dialog).TransformPoint(new()).Y <
                    Start(dialog).TransformToVisual(dialog).TransformPoint(new()).Y, "The Version chooser is labelled and sits above the marker fields.");
                await CaptureAsync(dialog, picker, "default");

                wire.HoldFirst = true;
                picker.SelectedIndex = 0;
                await Until(() => wire.FirstMarkerStarted.Task.IsCompleted && wire.FirstHistoryStarted.Task.IsCompleted);
                Check(picker.IsEnabled && !dialog.IsPrimaryButtonEnabled && Start(dialog).Text.Length == 0 && !HasText(dialog, "History 21"),
                    "Choosing a file resets draft and history and keeps the chooser available during the read.");
                picker.SelectedIndex = 1;
                await Until(() => dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 12"));
                wire.ReleaseFirst.TrySetResult();
                await Task.WhenAll(wire.FirstMarkerDelivered.Task, wire.FirstHistoryDelivered.Task).WaitAsync(TimeSpan.FromSeconds(4));
                await Task.Delay(150);
                Check(Start(dialog).Text == "1:12" && dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 12") && !HasText(dialog, "History 11"),
                    "A late marker or history response from the previous file cannot overwrite the current form.");

                Start(dialog).Text = "1:24";
                wire.SaveGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
                await Until(() => wire.Requests.Any(request => request == "PUT /api/v2/markers/files/12"));
                Check(!picker.IsEnabled && !Start(dialog).IsEnabled, "Saving locks the version chooser and marker fields.");
                wire.SaveGate.TrySetResult();
                await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                Check(dialog.HasSaved && wire.Starts[11] == 71 && wire.Starts[12] == 84 && wire.Starts[21] == 81 && wire.Requests.Count(request => request.StartsWith("PUT ")) == 1,
                    "Saving the second file updates only that file and submits exactly one mutation.");
            }
            finally
            {
                wire.ReleaseFirst.TrySetResult(); wire.SaveGate?.TrySetResult(); wire.SaveGate = null;
                dialog.Hide(); await showing;
            }

            var settings = local.Load(); settings.UiTextScale = "x-large"; local.Save(settings);
            dialog = New(versions, variants, alternate.FileId); showing = dialog.ShowAsync();
            try
            {
                await Until(() => dialog.IsPrimaryButtonEnabled);
                var picker = Picker(dialog)!;
                Check(Math.Abs(picker.FontSize - 17.5) < .01, $"Extra Large should size the 14px marker picker to 17.5. Actual size {picker.FontSize}.");
                await Until(() => HasText(dialog, "History 21"));
                bool Sized(string value, double size) => Descendants<TextBlock>(dialog)
                    .Any(text => text.Text == value && Math.Abs(text.FontSize - size) < .01);
                Check(Sized("Version", 17.5) && Math.Abs(Start(dialog).FontSize - 17.5) < .01 &&
                    Sized("Directors.WEB-DL.mkv", 15) && Sized("History 21", 15),
                    "The version label, time input, file name and loaded history use Extra Large before the test reapplies typography.");
                await CaptureAsync(dialog, picker, "extra-large");
                accessibility.ApplySaved(dialog);
                Check(Math.Abs(picker.FontSize - 17.5) < .01, "Applying the saved scale again must not enlarge the picker twice.");
            }
            finally { dialog.Hide(); await showing; }

            auth.SetCurrentUser(new() { Id = "fixture", Role = "user", Permissions = [AuthorizationPolicy.MarkerEdit] });
            var before = wire.Requests.Count;
            dialog = New([first], null, null); showing = dialog.ShowAsync();
            try
            {
                await Until(() => dialog.IsPrimaryButtonEnabled);
                Check(Math.Abs(Start(dialog).FontSize - 17.5) < .01, "Single-file marker fields use Extra Large without a version picker.");
                Check(Picker(dialog) == null && Start(dialog).Text == "1:11" &&
                    wire.Requests.Skip(before).SequenceEqual(["GET /api/v2/markers/files/11"]) &&
                    !Descendants<TextBlock>(dialog).Any(text => text.Text == "Recent changes" && ((FrameworkElement)text.Parent).Parent is Border { Visibility: Visibility.Visible }),
                    "An authorized non-admin edits a single file without a chooser or history request.");
            }
            finally { dialog.Hide(); await showing; }

            before = wire.Requests.Count;
            dialog = New([new FileVersion()], null, null); showing = dialog.ShowAsync();
            try
            {
                await Until(() => dialog.IsPrimaryButtonEnabled);
                Check(Picker(dialog) == null && Start(dialog).Text == "1:30" &&
                    wire.Requests.Skip(before).SequenceEqual(["GET /api/v2/markers/items/fixture"]),
                    "No usable version falls back to the original item route without a chooser.");
            }
            finally { dialog.Hide(); await showing; }

            auth.SetCurrentUser(new() { Id = "fixture", Role = "admin" });
            wire.MissingFileId = alternate.FileId;
            before = wire.Requests.Count;
            dialog = New(versions, variants, alternate.FileId); showing = dialog.ShowAsync();
            try
            {
                await Until(() => HasText(dialog, "Could not load markers for the selected version."));
                var picker = Picker(dialog)!;
                Check(picker.IsEnabled && picker.Parent is Grid { Visibility: Visibility.Visible } &&
                    File(picker.SelectedItem).FileId == alternate.FileId && !Start(dialog).IsEnabled && !dialog.IsPrimaryButtonEnabled &&
                    !wire.Requests.Skip(before).Any(request => request.Contains("/markers/items/", StringComparison.Ordinal)),
                    "A missing file keeps the selected version and disables editing without loading title markers.");
                picker.SelectedIndex = 2;
                await Until(() => dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 13"));
                Check(Start(dialog).Text == "1:13" && TitleFallback(dialog)?.Visibility != Visibility.Visible &&
                    !wire.Requests.Skip(before).Any(request => request.Contains("/markers/items/", StringComparison.Ordinal)),
                    "Choosing another version restores file editing without switching to title scope.");
            }
            finally { dialog.Hide(); await showing; wire.MissingFileId = null; }

            wire.MissingFileId = alternate.FileId;
            before = wire.Requests.Count;
            dialog = New([first, part1, alternate], null, alternate.FileId); showing = dialog.ShowAsync();
            try
            {
                await Until(() => TitleFallback(dialog)?.Visibility == Visibility.Visible);
                Invoke(TitleFallback(dialog)!);
                await Until(() => dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 11"));
                Check(Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("11") && text.Text.Contains(first.FileName!)) &&
                    !HasText(dialog, "You’re editing the title’s marker settings, not the selected version’s.") &&
                    !HasText(dialog, "History 12") && !wire.Requests.Skip(before).Any(request => request.Contains("/admin/markers/items/")),
                    "With two surviving versions the editor names the resolved file and shows only its history.");
                Start(dialog).Text = "1:34";
                var save = Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton");
                wire.MissingFileId = first.FileId;
                Invoke(save);
                await Until(() => wire.Requests.Skip(before).Contains("GET /api/v2/markers/files/11") && dialog.IsPrimaryButtonEnabled);
                Check(!wire.Requests.Skip(before).Any(request => request.StartsWith("PUT ")) &&
                    wire.Requests.Skip(before).Count(request => request == "GET /api/v2/markers/items/fixture") == 1,
                    "A structured missing-file response never redirects the save to the item.");
                wire.MissingFileId = alternate.FileId;
                Invoke(save);
                await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                Check(dialog.HasSaved && wire.Starts[11] == 94 && wire.Starts[12] == 84 &&
                    wire.Requests.Skip(before).Where(request => request.StartsWith("PUT ")).SequenceEqual(["PUT /api/v2/markers/files/11"]),
                    "A missing selection does not turn the resolved file save into an item write.");
            }
            finally { dialog.Hide(); await showing; wire.MissingFileId = null; }

            wire.LegacyItemRoutesOnly = true;
            wire.ItemFileId = 0;
            before = wire.Requests.Count;
            dialog = New(versions, variants, alternate.FileId); showing = dialog.ShowAsync();
            try
            {
                await Until(() => TitleFallback(dialog)?.Visibility == Visibility.Visible);
                Check(!dialog.IsPrimaryButtonEnabled && Picker(dialog) is { IsEnabled: true, Parent: Grid { Visibility: Visibility.Visible } } &&
                    !wire.Requests.Skip(before).Any(request => request.Contains("/markers/items/", StringComparison.Ordinal)),
                    "A legacy file-route 404 keeps the chooser and waits for explicit title-scope opt-in.");
                Invoke(TitleFallback(dialog)!);
                await Until(() => dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 0"));
                var reads = wire.Requests.Skip(before).ToArray();
                Check(Picker(dialog) is not { Parent: Grid { Visibility: Visibility.Visible } } && Start(dialog).Text == "1:30" &&
                    HasText(dialog, "You’re editing the title’s marker settings, not the selected version’s.") &&
                    reads.Contains("GET /api/v2/markers/files/21") && reads.Contains("GET /api/v2/markers/items/fixture") &&
                    reads.Contains("GET /api/v2/admin/markers/items/fixture/history?limit=25"),
                    "Opting into title scope hides the chooser and loads the title’s markers and history.");
                Start(dialog).Text = "1:35";
                Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
                await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                Check(dialog.HasSaved && wire.Starts[0] == 95 && wire.Starts[21] == 81 &&
                    wire.Requests.Skip(before).Where(request => request.StartsWith("PUT ")).SequenceEqual(["PUT /api/v2/markers/items/fixture"]),
                    "Saving after opting into title scope edits only the title through the original item route.");
            }
            finally { dialog.Hide(); await showing; }

            foreach (var itemFileId in new int?[] { 0, null })
            {
                wire.ItemFileId = itemFileId;
                before = wire.Requests.Count;
                dialog = New([], null, null); showing = dialog.ShowAsync();
                try
                {
                    await Until(() => TitleFallback(dialog)?.Visibility == Visibility.Visible);
                    Check(Picker(dialog) == null && !Start(dialog).IsEnabled && !dialog.IsPrimaryButtonEnabled &&
                        wire.Requests.Skip(before).SequenceEqual(["GET /api/v2/markers/items/fixture"]),
                        "Without a chooser, a zero or missing file ID requires consent before editing or saving.");
                    Invoke(TitleFallback(dialog)!);
                    await Until(() => dialog.IsPrimaryButtonEnabled && HasText(dialog, "History 0"));
                    Check(Start(dialog).IsEnabled && HasText(dialog, "You’re editing the title’s marker settings, not the selected version’s.") &&
                        !wire.Requests.Skip(before).Any(request => request.StartsWith("PUT ")),
                        "Title opt-in loads the item markers and history without writing.");
                    Start(dialog).Text = itemFileId == 0 ? "1:38" : "1:39";
                    Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
                    await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                    Check(dialog.HasSaved && wire.Starts[0] == (itemFileId == 0 ? 98 : 99) &&
                        wire.Requests.Skip(before).Where(request => request.StartsWith("PUT ")).SequenceEqual(["PUT /api/v2/markers/items/fixture"]),
                        "A no-picker title edit saves exactly once after consent.");
                }
                finally { dialog.Hide(); await showing; }
            }

            wire.ItemFileId = 11;
            foreach (var withPicker in new[] { true, false })
            {
                before = wire.Requests.Count;
                dialog = withPicker ? New(versions, variants, alternate.FileId) : New([], null, null);
                showing = dialog.ShowAsync();
                try
                {
                    if (withPicker)
                    {
                        await Until(() => TitleFallback(dialog)?.Visibility == Visibility.Visible);
                        Invoke(TitleFallback(dialog)!);
                    }
                    await Until(() => dialog.IsPrimaryButtonEnabled);
                    Check(Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("11")) &&
                        !wire.Requests.Skip(before).Any(request => request.Contains("/admin/markers/items/")),
                        "Even a title-only server can identify the displayed file without mixing version histories.");
                    Start(dialog).Text = withPicker ? "1:36" : "1:37";
                    var save = Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton");
                    Invoke(save);
                    await Until(() => dialog.IsPrimaryButtonEnabled && Descendants<CheckBox>(dialog).Any(box => box.Visibility == Visibility.Visible));
                    var consent = Descendants<CheckBox>(dialog).Single(box => box.Visibility == Visibility.Visible);
                    Check(consent.IsChecked == false && wire.Requests.Skip(before).Count(request => request == "GET /api/v2/markers/items/fixture") == 2 &&
                        !wire.Requests.Skip(before).Any(request => request.StartsWith("PUT ")),
                        "A matching verification read does not authorize an unpinned title write, even after a picker fallback.");
                    // Rescan after the matching verification response, before any PUT can be processed.
                    if (!withPicker) wire.ItemFileId = 12;
                    consent.IsChecked = true;
                    if (!withPicker)
                    {
                        Invoke(save);
                        await Until(() => wire.Requests.Skip(before).Count(request => request == "GET /api/v2/markers/items/fixture") == 3 && dialog.IsPrimaryButtonEnabled);
                        Check(!wire.Requests.Skip(before).Any(request => request.StartsWith("PUT ")), "A changed primary blocks the legacy save.");
                        wire.ItemFileId = 11;
                    }
                    Invoke(save);
                    await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                    Check(dialog.HasSaved && wire.Starts[0] == (withPicker ? 96 : 97) &&
                        wire.Requests.Skip(before).Where(request => request.StartsWith("PUT ")).SequenceEqual(["PUT /api/v2/markers/items/fixture"]),
                        "Legacy saves with a positive file ID use exactly one item PUT, with or without a chooser.");
                }
                finally { dialog.Hide(); await showing; }
            }
        }
        finally { servicesSlot.SetValue(null, parentServices); }

        MarkerEditorDialog New(IReadOnlyList<FileVersion> files, IReadOnlyList<PlaybackVariant>? groups, int? selected)
            => new("fixture", files, groups, selected) { XamlRoot = owner.XamlRoot };
    }

    private static string Label(ComboBoxItem item) => item.Content?.ToString() ?? "";
    private static FileVersion File(object item) => (FileVersion)((ComboBoxItem)item).Tag;
    private static ComboBox? Picker(DependencyObject dialog) => Descendants<ComboBox>(dialog)
        .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == "MarkerVersionPicker");
    private static Button? TitleFallback(DependencyObject dialog) => Descendants<Button>(dialog)
        .SingleOrDefault(button => Equals(button.Content, "Edit markers for the whole title instead"));
    private static TextBox Start(DependencyObject dialog) => Descendants<TextBox>(dialog).Single(input => AutomationProperties.GetName(input) == "Intro start");
    private static bool HasText(DependencyObject dialog, string text) => Descendants<TextBlock>(dialog).Any(block => block.Text == text);

    private static async Task CaptureAsync(ContentDialog dialog, ComboBox picker, string scale)
    {
        await MediaParityNativeFixture.CaptureAsync(dialog, $"marker-version-{scale}-closed.png");
        picker.IsDropDownOpen = true;
        try
        {
            FrameworkElement? popup = null;
            await Until(() => (popup = VisualTreeHelper.GetOpenPopupsForXamlRoot(dialog.XamlRoot)
                .Select(layer => layer.Child).OfType<FrameworkElement>()
                .FirstOrDefault(child => child.ActualWidth > 0 && Descendants<ComboBoxItem>(child).Any(item => item.Tag is FileVersion))) != null);
            var surface = Descendants<Border>(popup!).FirstOrDefault(border => border.Name == "PopupBorder") ?? popup!;
            await MediaParityNativeFixture.CaptureAsync(surface, $"marker-version-{scale}-open.png");
            Check(Descendants<ComboBoxItem>(surface).Where(item => item.Tag is FileVersion).All(item => item.FontSize >= picker.FontSize),
                $"The open {scale} chooser keeps its option text at the picker scale.");
        }
        finally { picker.IsDropDownOpen = false; }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Program.Log("PASS: " + description);
    }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Marker version picker did not settle.");
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T item) yield return item;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(node, index))) yield return child;
    }
    private sealed class Services(IServiceProvider original, SiloApiClient client, AuthService auth, AccessibilityService accessibility) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(SiloApiClient) ? client : type == typeof(AuthService) ? auth
            : type == typeof(AccessibilityService) ? accessibility : original.GetService(type);
    }
    private sealed class Wire : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Requests = new();
        internal readonly ConcurrentDictionary<int, int> Starts = new(new Dictionary<int, int> { [0] = 90, [11] = 71, [12] = 72, [13] = 73, [21] = 81 });
        internal readonly TaskCompletionSource FirstMarkerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FirstHistoryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FirstMarkerDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FirstHistoryDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? SaveGate;
        internal bool HoldFirst;
        internal bool LegacyItemRoutesOnly;
        internal int? ItemFileId = 11;
        internal int? MissingFileId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue(request.Method + " " + request.RequestUri.PathAndQuery);
            if (LegacyItemRoutesOnly && path.Contains("/markers/files/", StringComparison.Ordinal))
                return new(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found") };
            var segments = path.Split('/');
            var history = segments[^1] == "history";
            var id = int.TryParse(segments[history ? ^2 : ^1], out var fileId) ? fileId : 0;
            if (id == MissingFileId)
                return new(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":\"not_found\",\"message\":\"Media file not found.\"}") };
            if (id == 11 && HoldFirst && request.Method == HttpMethod.Get)
            {
                (history ? FirstHistoryStarted : FirstMarkerStarted).TrySetResult();
                await ReleaseFirst.Task;
                (history ? FirstHistoryDelivered : FirstMarkerDelivered).TrySetResult();
            }
            if (request.Method == HttpMethod.Put)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var start = body.RootElement.GetProperty("intro").GetProperty("start_seconds").GetInt32();
                if (SaveGate is { } gate) await gate.Task.WaitAsync(ct);
                Starts[id] = start;
            }
            var position = Starts[id];
            var range = new { start_seconds = position, end_seconds = 120 };
            object response = history
                ? new { history = new[] { new { created_at = "2026-10-09T16:04:00Z", username = $"History {id}", segment = "intro", action = "set", before = (object?)null, after = range } } }
                : id == 0 && ItemFileId == null ? new { intro = range }
                : new { file_id = (id == 0 ? ItemFileId : id).ToString(), intro = range };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response)) };
        }
    }
}
