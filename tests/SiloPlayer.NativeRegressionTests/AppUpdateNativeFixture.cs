using System.Net;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using SiloPlayer;
using SiloPlayer.Core.Models.Updates;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Updates;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Views;

internal static partial class AppUpdateNativeFixture
{
    // The installed version stamp is pipeline owned and keeps rising, so the offered synthetic release follows it
    // instead of a fixed number. Two patches ahead keeps both the stable and the beta.12 offer newer than any installed beta.
    private static string OfferedVersion
    {
        get { var installed = typeof(App).Assembly.GetName().Version!; return $"{installed.Major}.{installed.Minor}.{installed.Build + 2}"; }
    }

    internal static void Configure(IServiceCollection services)
    {
        services.AddTransient<SiloPlayer.ViewModels.LoginViewModel>();
        services.AddSingleton<UpdateWire>();
        services.AddSingleton(provider => new AppUpdateService(new HttpClient(provider.GetRequiredService<UpdateWire>()),
            Path.Combine(Program.ResultDirectory, "updates"), typeof(App).Assembly.GetName().Version!)
            { InstalledReleaseVersion = ReleaseVersion.FromAssembly(typeof(App).Assembly),
                PersistChannel = channel =>
                {
                    var preferences = provider.GetRequiredService<SettingsService>(); var settings = preferences.Load();
                    settings.UpdateChannel = channel; preferences.Save(settings);
                },
                PreferIncrementalUpdates = (Environment.GetEnvironmentVariable("SILO_NATIVE_UPDATE_EXIT") ?? "").StartsWith("full-fallback", StringComparison.Ordinal) });
        services.AddSingleton<SafeInstaller>();
        services.AddSingleton<SafeStagedInstaller>();
        services.AddSingleton<IAppUpdateInstaller>(provider => (Environment.GetEnvironmentVariable("SILO_NATIVE_UPDATE_EXIT") ?? "").StartsWith("staged-drain-", StringComparison.Ordinal)
            ? provider.GetRequiredService<SafeStagedInstaller>() : provider.GetRequiredService<SafeInstaller>());
    }

    internal static async Task CheckAsync(MainWindow window, IServiceProvider services)
    {
        var root = (FrameworkElement)window.Content;
        var scenario = Environment.GetEnvironmentVariable("SILO_NATIVE_UPDATE_EXIT") ?? "automatic";
        var navigation = services.GetRequiredService<NavigationService>(); navigation.Navigate<HomePage>();
        await Until(() => navigation.Frame?.Content is HomePage { IsLoaded: true });
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        var nav = (NavigationView)root.FindName("NavView"); nav.IsPaneVisible = true; nav.IsPaneOpen = true;
        var updates = services.GetRequiredService<AppUpdateService>();
        if (scenario.StartsWith("preparation", StringComparison.Ordinal)) { await CheckPreparationAsync(window, updates, scenario); return; }
        if (scenario == "panel-focus") { await CheckPanelFocusAsync(window); return; }
        if (scenario == "panel-focus-return") { await CheckFocusReturnAsync(window); return; }
        if (scenario == "later-notice") { await CheckLaterNoticeAsync(window, updates); return; }
        if (scenario == "panel-details")
        {
            var type = Assembly.LoadFrom(Path.Combine(Program.AppDirectory, "Updater", "SiloPlayer.UpdateHost.dll"))
                .GetType("SiloPlayer.UpdateHost.UpdateProgressWindow", true)!;
            var panel = (Window)Activator.CreateInstance(type, true, WinRT.Interop.WindowNative.GetWindowHandle(window).ToInt64())!;
            try { await CheckFirstDetailsAsync(panel, "helper-view-in-process"); }
            finally { panel.Close(); }
            return;
        }
        if (scenario == "full-success")
        {
            Directory.CreateDirectory(updates.CacheDirectory);
            var result = Path.Combine(updates.CacheDirectory, "last-result.json");
            await File.WriteAllTextAsync(result, JsonSerializer.Serialize(new { state = "installed", message = "Update installed successfully.", version = typeof(App).Assembly.GetName().Version!.ToString(4) }));
            var read = typeof(MainWindow).GetMethod("ReadUpdateResultAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Task ReadResultAsync() => (Task)read.Invoke(window, null)!;
            await ReadResultAsync();
            var installed = ReleaseVersion.FromAssembly(typeof(App).Assembly);
            var text = "Silo was updated successfully to " + installed.Text + (installed.IsPrerelease ? " (Beta)" : "") + ".";
            await Until(() => Descendants<TextBlock>(root).Any(x => x.Text == text));
            if (File.Exists(result)) throw new InvalidOperationException("Full-update success feedback was not consumed.");
            await ReadResultAsync();
            if (Descendants<TextBlock>(root).Count(x => x.Text == text) != 1) throw new InvalidOperationException("Success feedback repeated.");
            await Task.Delay(400); // Capture after the existing260ms toast entry animation.
            DependencyObject successToast = Descendants<TextBlock>(root).Single(x => x.Text == text);
            while (successToast is not Border) successToast = VisualTreeHelper.GetParent(successToast)
                ?? throw new InvalidOperationException("Success feedback is detached.");
            if (((Border)successToast).Opacity < .9) throw new InvalidOperationException("Success feedback remains transparent.");
            await CaptureAsync(root, "full-update-success.png");
            foreach (var recorded in new object?[] { null, "not-a-version", "0.0.0.0", 42 })
            {
                var message = "Synthetic unverified update result: " + (recorded?.ToString() ?? "missing version");
                var feedback = new Dictionary<string, object?> { ["state"] = "installed", ["message"] = message };
                if (recorded is not null) feedback["version"] = recorded;
                await File.WriteAllTextAsync(result, JsonSerializer.Serialize(feedback));
                await ReadResultAsync();
                var warning = "Previous update: " + message;
                await Until(() => Descendants<TextBlock>(root).Any(x => x.Text == warning));
                if (File.Exists(result)) throw new InvalidOperationException("Unverified full-update result was not consumed.");
                await ReadResultAsync();
                if (Descendants<TextBlock>(root).Count(x => x.Text == warning) != 1)
                    throw new InvalidOperationException("Unverified update feedback repeated.");
            }
            Program.Log("PASS: full-update success uses the verified installed semantic identity/designation; missing, malformed and mismatched result versions warn and are consumed once without setup.");
            return;
        }
        if (scenario == "channels")
        {
            services.GetRequiredService<UpdateWire>().ChannelCatalog = true;
            await CheckChannelsAsync(window, root, services, updates, navigation);
            return;
        }
        if (scenario == "content-fit")
            services.GetRequiredService<UpdateWire>().Notes = "## Synthetic changelog\n" + string.Join("\n\n", Enumerable.Repeat(
                "Long release notes describe the update in readable text. Preferences and update controls must remain reachable when this content exceeds the available window height.", 30));
        if (scenario == "background")
        {
            using var stop = new CancellationTokenSource();
            var loop = (Task)typeof(MainWindow).GetMethod("RunUpdateChecksAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [stop.Token])!;
            try
            {
                var until = DateTime.UtcNow.AddSeconds(10);
                while (updates.State.Release is null && DateTime.UtcNow < until) await Task.Delay(25);
                var announcement = "Silo " + OfferedVersion + " is available.";
                await Until(() => ((Button)root.FindName("UpdateAvailableButton")).Visibility == Visibility.Visible
                    && Descendants<TextBlock>(root).Any(text => text.Text == announcement));
                await Task.Delay(400); // Allow the toast's260ms entry animation to finish before capture.
                DependencyObject toast = Descendants<TextBlock>(root).Single(text => text.Text == announcement);
                while (toast is not Border) toast = VisualTreeHelper.GetParent(toast)
                    ?? throw new InvalidOperationException("Update toast is detached.");
                if (((Border)toast).Opacity < .9) throw new InvalidOperationException("Automatic update toast remains transparent.");
                if (services.GetRequiredService<UpdateWire>().Downloads != 0 || services.GetRequiredService<SafeInstaller>().Calls != 0)
                    throw new InvalidOperationException("Notification-only background discovery downloaded or installed without consent.");
                await CaptureAsync(root, "automatic-update-notice.png");
                Program.Log("PASS: actual background scheduler discovers the update and renders the green persistent indicator and actionable toast without a manual check, download or installation.");
            }
            finally { stop.Cancel(); await loop; }
            return;
        }
        await updates.CheckAsync();
        if (scenario.StartsWith("staged-drain-", StringComparison.Ordinal))
        {
            await CheckStagedDrainAsync(window, services, updates, scenario, closed.Task);
            return;
        }
        var indicator = root.FindName("UpdateAvailableButton") as Button
            ?? throw new InvalidOperationException("The persistent update indicator is missing.");
        await Until(() => indicator.Visibility == Visibility.Visible);
        Program.Log("Update fixture: green indicator available.");
        if (indicator.Foreground is not SolidColorBrush color || color.Color.G <= color.Color.R)
            throw new InvalidOperationException("Update availability is not visibly green.");
        Click(indicator);
        var field = typeof(MainWindow).GetField("_appUpdateDialog", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Until(() => field.GetValue(window) is ContentDialog { IsLoaded: true });
        var dialog = (ContentDialog)field.GetValue(window)!;
        var notes = Descendants<TextBlock>((DependencyObject)dialog.Content).Single(x => x.Name == "AppUpdateReleaseNotes");
        if (!notes.Text.Contains("Synthetic changelog", StringComparison.Ordinal)) throw new InvalidOperationException("In-app changelog is missing.");
        await CaptureAsync((FrameworkElement)dialog.Content, "update-dialog.png");
        if (scenario == "automatic") await CheckBodyGutterAsync(window, root, dialog);
        if (scenario.StartsWith("full-fallback", StringComparison.Ordinal))
        {
            await CheckFullFallbackAsync(window, services, updates, dialog, field, closed.Task, scenario);
            return;
        }
        if (scenario == "content-fit")
        {
            await CheckDialogContentFitAsync(window, root, dialog, updates, services.GetRequiredService<UpdateWire>());
            if (services.GetRequiredService<UpdateWire>().Downloads != 0 || services.GetRequiredService<SafeInstaller>().Calls != 0)
                throw new InvalidOperationException("Dialog fit verification downloaded or installed an update.");
            dialog.Hide(); await Until(() => field.GetValue(window) is null);
            return;
        }
        if (scenario == "host-centering")
        {
            dialog.Hide(); await Until(() => field.GetValue(window) is null);
            await CheckHostWindowAsync(window);
            if (services.GetRequiredService<UpdateWire>().Downloads != 0 || services.GetRequiredService<SafeInstaller>().Calls != 0)
                throw new InvalidOperationException("Progress view verification downloaded or installed an update.");
            return;
        }
        if (scenario == "centering")
        {
            await CheckDialogCenteringAsync(window, root, nav, dialog);
            if (services.GetRequiredService<UpdateWire>().Downloads != 0 || services.GetRequiredService<SafeInstaller>().Calls != 0)
                throw new InvalidOperationException("Dialog geometry verification downloaded or installed an update.");
            dialog.Hide(); await Until(() => field.GetValue(window) is null);
            Program.Log("PASS: actual Silo updates surface stays centered over the complete app XamlRoot across narrow/wide resize, navigation pane changes, translated owner and maximized owner without any download or installation.");
            return;
        }
        var mode = Descendants<ComboBox>((DependencyObject)dialog.Content).Single(x => x.Name == "AppUpdateModeCombo");
        if (mode.SelectedIndex != 0 || services.GetRequiredService<UpdateWire>().Downloads != 0)
            throw new InvalidOperationException("Notification-only mode downloaded automatically.");
        if (scenario == "rate-limit")
        {
            var wire = services.GetRequiredService<UpdateWire>(); wire.LimitMetadata = true;
            var check = Descendants<Button>(dialog).Single(button => button.Content is string text && text == "Check for updates");
            Click(check);
            await Until(() => updates.State.Error?.Contains("limiting update checks", StringComparison.Ordinal) == true
                && Descendants<TextBlock>((DependencyObject)dialog.Content).Any(text => text.Text.Contains("limiting update checks", StringComparison.Ordinal)));
            var count = wire.MetadataRequests; Click(check); await Task.Delay(150);
            if (wire.MetadataRequests != count || !dialog.IsPrimaryButtonEnabled)
                throw new InvalidOperationException("Rate-limit cooldown allowed another metadata request or disabled the cached manual update.");
            Click(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
            await Until(() => updates.State.Error?.Contains("Could not download the update", StringComparison.Ordinal) == true);
            await Task.Delay(100);
            var safe = services.GetRequiredService<SafeInstaller>();
            if (wire.Downloads != 0 || safe.Calls != 0 || safe.ConfirmedCloses != 0 || closed.Task.IsCompleted || wire.MetadataRequests != count)
                throw new InvalidOperationException("GitHub cooldown allowed a download/installation or closed Silo.");
            await Until(() => Descendants<TextBlock>((DependencyObject)dialog.Content).Any(text => text.Text.Contains("limiting update checks", StringComparison.Ordinal)));
            await CaptureAsync(dialog, "rate-limited-update-dialog.png");
            dialog.Hide(); await Until(() => field.GetValue(window) is null);
            Program.Log("PASS: actual update dialog explains the absolute rate limit, suppresses repeated checks and manual downloads, and keeps Silo open without scheduling setup.");
            return;
        }
        if (scenario == "overlap")
        {
            var wire = services.GetRequiredService<UpdateWire>(); wire.HoldMetadata = true;
            Click(Descendants<Button>(dialog).Single(button => button.Content is string text && text == "Check for updates"));
            await wire.MetadataEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
            await Task.Delay(100);
            if (closed.Task.IsCompleted || wire.Downloads != 0) throw new InvalidOperationException("Update did not wait for the held check.");
            wire.ReleaseMetadata.TrySetResult();
            try { await closed.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (TimeoutException) { throw new InvalidOperationException("Update Now was dropped while Check for updates was running."); }
            var safe = services.GetRequiredService<SafeInstaller>();
            if (wire.Downloads != 1 || safe.Calls != 1 || safe.ConfirmedCloses != 1 || !safe.Restart)
                throw new InvalidOperationException("Overlapping Update Now did not download, verify and schedule exactly once.");
            Program.Log("PASS: actual Check for updates/Update Now overlap downloads, verifies and schedules exactly once without executing setup.");
            return;
        }
        if (scenario == "later")
        {
            var wire = services.GetRequiredService<UpdateWire>(); wire.HoldDownload = true;
            Click(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
            await wire.DownloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click(Descendants<Button>(dialog).Single(button => button.Name == "CloseButton"));
            await Until(() => field.GetValue(window) is null);
            wire.ReleaseDownload.TrySetResult();
            await Until(() => !updates.State.IsDownloading); await Task.Delay(500);
            if (closed.Task.IsCompleted || services.GetRequiredService<SafeInstaller>().Calls != 0)
                throw new InvalidOperationException("Later failed to revoke pending manual installation.");
            updates.SetMode(AppUpdateMode.NotifyOnly);
            SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, IntPtr.Zero, IntPtr.Zero);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Program.Log("PASS: Later revokes pending manual installation without closing the app.");
            return;
        }
        mode.SelectedIndex = 1;
        await Until(() => updates.State.ReadyInstaller is not null);
        Program.Log("Update fixture: automatic mode downloaded the verified synthetic package.");
        if (services.GetRequiredService<SettingsService>().Load().UpdateMode != AppUpdateMode.Automatic || !dialog.IsPrimaryButtonEnabled)
            throw new InvalidOperationException("Automatic mode hid manual update or failed to persist.");
        mode.SelectedIndex = 0;
        if (updates.ShouldInstallOnExit) throw new InvalidOperationException("Notification-only selection failed to disarm automatic installation.");
        mode.SelectedIndex = 1;
        if (!dialog.IsPrimaryButtonEnabled) throw new InvalidOperationException("Manual update is unavailable in automatic mode.");
        dialog.Hide(); await Task.Delay(100);
        navigation.Navigate<SettingsPage>();
        await Until(() => navigation.Frame?.Content is SettingsPage { IsLoaded: true });
        var settings = (SettingsPage)navigation.Frame!.Content;
        settings.SelectSettingsSection("playback");
        var settingsMode = (ComboBox)settings.FindName("AppUpdateSettingsModeCombo");
        if (settingsMode.SelectedIndex != 1) throw new InvalidOperationException("Settings did not reflect the automatic preference.");
        settingsMode.SelectedIndex = 0;
        if (updates.Mode != AppUpdateMode.NotifyOnly) throw new InvalidOperationException("Settings failed to change update mode.");
        settingsMode.SelectedIndex = 1;
        navigation.Navigate<HomePage>();
        await Until(() => navigation.Frame?.Content is HomePage { IsLoaded: true });
        foreach (var size in new[] { (900, 650), (1920, 1080), (3440, 1440), (3840, 2160) })
        {
            window.AppWindow.ResizeClient(new(size.Item1, size.Item2)); await Task.Delay(350); root.UpdateLayout();
            if (indicator.Visibility == Visibility.Visible)
            {
                var bounds = indicator.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0, 0, indicator.ActualWidth, indicator.ActualHeight));
                if (bounds.X < 0 || bounds.Right > root.ActualWidth + 1 || bounds.Bottom > root.ActualHeight + 1)
                    throw new InvalidOperationException("Update indicator is clipped at " + size);
            }
            if (size.Item1 == 1920)
            {
                await CaptureAsync(root, "update-home-1080p.png");
                var badgeBounds = indicator.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0, 0, indicator.ActualWidth, indicator.ActualHeight));
                Program.Log($"Update footer: open={nav.OpenPaneLength} root={root.ActualWidth} badge={badgeBounds}.");
                for (var ancestor = VisualTreeHelper.GetParent(indicator); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                {
                    if (ancestor is not FrameworkElement element || element.ActualWidth <= 0) continue;
                    var ancestorBounds = element.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                    Program.Log($"Update footer ancestor: {element.GetType().Name}/{element.Name} {ancestorBounds}.");
                    if (badgeBounds.Right > ancestorBounds.Right + 1)
                        throw new InvalidOperationException("Update label extends outside its sidebar ancestor " + element.Name);
                }
            }
        }
        var installer = services.GetRequiredService<SafeInstaller>();
        if (installer.Calls != 0) throw new InvalidOperationException("Opening update details unexpectedly installed an update.");
        if (scenario == "notify") updates.SetMode(AppUpdateMode.NotifyOnly);
        if (scenario == "session") SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x11, IntPtr.Zero, IntPtr.Zero);
        if (scenario == "canceled-session")
        {
            SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x11, IntPtr.Zero, IntPtr.Zero);
            SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x16, IntPtr.Zero, IntPtr.Zero);
        }
        if (scenario == "manual")
        {
            Click(indicator);
            await Until(() => field.GetValue(window) is ContentDialog { IsLoaded: true });
            var active = (ContentDialog)field.GetValue(window)!;
            var primary = Descendants<Button>(active).Single(button => button.Name == "PrimaryButton");
            Click(primary);
        }
        else if (scenario == "automatic")
        {
            navigation.Navigate<LoginPage>();
            await Until(() => navigation.Frame?.Content is LoginPage { IsLoaded: true });
            var frame = navigation.Frame!;
            var login = (LoginPage)frame.Content;
            var link = Descendants<HyperlinkButton>(login).Single(button => Equals(button.Content, "Open sign-in link"));
            var handoff = installer.Handoff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, IntPtr.Zero, IntPtr.Zero);
                await Until(() => installer.Calls == 1);
                if (link.IsEnabled) throw new InvalidOperationException("Sign-in link remained enabled during update handoff.");
                frame.Navigate(typeof(PasswordRecoveryPage), "https://fixture.invalid/sign-in-link#fixture-link");
                if (!ReferenceEquals(frame.Content, login) || closed.Task.IsCompleted)
                    throw new InvalidOperationException("Recovery activation bypassed the pending shutdown guard.");
            }
            finally { handoff.TrySetResult(true); }
        }
        else SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, IntPtr.Zero, IntPtr.Zero);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var expectedCalls = scenario is "notify" or "session" ? 0 : 1;
        if (installer.Calls != expectedCalls || installer.ConfirmedCloses != expectedCalls)
            throw new InvalidOperationException($"Exit case {scenario}: scheduled={installer.Calls}, confirmed={installer.ConfirmedCloses}.");
        if (installer.Restart != (scenario == "manual")) throw new InvalidOperationException("Update handoff restart policy was wrong.");
        Program.Log("PASS: update exit case " + scenario + " preserves explicit/automatic consent and restart policy.");
        Program.Log("PASS: native green update indicator, changelog, notify-only/automatic preferences, persistent manual action, 900/1080p/ultrawide/4K bounds and safe automatic exit handoff.");
    }

    internal static async Task<Action> PrepareCompanionExitUpdateAsync(MainWindow window, IServiceProvider services)
    {
        var updates = services.GetRequiredService<AppUpdateService>();
        await updates.CheckAsync();
        var installer = await PrepareSyntheticStageAsync(window, services, updates);
        return () =>
        {
            if (installer.Arms != 1 || installer.PreparedCloses != 1 || installer.Cancels != 0)
                throw new InvalidOperationException("The updater did not receive exactly one confirmation of normal close.");
            Program.Log("PASS: The prepared manual update received confirmation of normal close.");
        };
    }

    private static async Task<SafeStagedInstaller> PrepareSyntheticStageAsync(MainWindow window, IServiceProvider services, AppUpdateService updates)
    {
        // A completed synthetic stage exercises the actual window-close/save/handoff
        // integration. Neither payload file is an executable, and no helper runs.
        var release = updates.State.Release!;
        var folder = Path.Combine(Program.ResultDirectory, "prepared");
        Directory.CreateDirectory(Path.Combine(folder, "client"));
        var files = new List<UpdateFileEntry>();
        foreach (var name in new[] { "SiloPlayer.exe", "SiloPlayer.dll" })
        {
            var bytes = Encoding.UTF8.GetBytes("Synthetic " + name + "; never executed");
            File.WriteAllBytes(Path.Combine(folder, "client", name), bytes);
            files.Add(new(name, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), files.Count, 1, new string('a', 64)));
        }
        var manifest = new UpdateManifest(1, release.Version.ToString(4), 2, new string('b', 64), files);
        var manifestPath = Path.Combine(folder, UpdateManifestValidation.ManifestName);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest); File.WriteAllBytes(manifestPath, manifestBytes);
        var manifestHash = Convert.ToHexString(SHA256.HashData(manifestBytes));
        var package = new PreparedUpdatePackage(folder, manifestPath, manifestHash, manifest);
        var prefix = "https://github.com/ellermw/SiloDesktopApp/releases/download/" + release.Tag + "/";
        release = release with { Incremental = new(new(prefix + UpdateManifestValidation.ManifestName), manifestHash, manifestBytes.Length,
            new(prefix + UpdateManifestValidation.PackName), manifest.PackSha256, manifest.PackSize) };
        typeof(AppUpdateService).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(updates,
            updates.State with { Release = release, PreparedPackage = package, ReadyInstaller = null });
        if (!await updates.ReverifyReadyAsync()) throw new InvalidOperationException("The synthetic prepared payload did not verify.");
        var installer = services.GetRequiredService<SafeStagedInstaller>();
        await installer.PrepareAsync(release, package, true, 0, CancellationToken.None);
        typeof(MainWindow).GetField("_manualUpdateRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        return installer;
    }

    private static async Task CheckStagedDrainAsync(MainWindow window, IServiceProvider services, AppUpdateService updates, string scenario, Task closed)
    {
        var installer = await PrepareSyntheticStageAsync(window, services, updates);
        var heldSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retiredIdentity = scenario is "staged-drain-foreign" or "staged-drain-aba";
        var save = scenario == "staged-drain-held" || retiredIdentity ? heldSave.Task : scenario == "staged-drain-faulted"
            ? Task.FromException(new IOException("Synthetic progress save failed.")) : Task.CompletedTask;
        var client = services.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>();
        var saveIdentity = client.CaptureIdentityContext();
        var player = services.GetRequiredService<PlayerService>();
        typeof(PlayerService).GetMethod("TrackFinalProgressSave", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(player, [save, saveIdentity, true]);
        if (retiredIdentity)
        {
            client.SetProfile("synthetic-update-successor");
            if (scenario == "staged-drain-aba") client.SetProfile(saveIdentity.ProfileId);
            if (client.IsCurrentIdentityContext(saveIdentity) || !player.PendingProgressSave.IsCompleted || heldSave.Task.IsCompleted)
                throw new InvalidOperationException("The retired save must be excluded from the current viewer's navigation barrier while remaining outstanding.");
        }
        var root = (Panel)window.Content;
        var nav = (NavigationView)root.FindName("NavView");
        var frame = (Frame)root.FindName("ContentFrame");
        try
        {
            if (scenario == "staged-drain-held")
            {
                // Exercise the loaded activation path without running saved-account startup.
                typeof(MainWindow).GetField("_navigationHostLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                var overlay = (UIElement)root.FindName("AudiobookNowListeningControl");
                var scope = new NowListeningFocusScope();
                scope.Open(root, overlay, null, () => true);
                try
                {
                    if (frame.IsEnabled) throw new InvalidOperationException("Now Listening did not disable the covered frame.");
                    SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, IntPtr.Zero, IntPtr.Zero);
                    await Until(() => frame.ReadLocalValue(Control.IsEnabledProperty) is false);
                }
                finally { scope.Close(overlay, returnFocus: false); }
                window.ActivateFromArgument(client.BaseUrl.TrimEnd('/') + "/sign-in-link#fixture-link");
                if (frame.Content is not HomePage || !nav.IsPaneVisible || frame.IsEnabled)
                    throw new InvalidOperationException("A pending recovery activation changed the guarded Home shell.");
            }
            else SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, IntPtr.Zero, IntPtr.Zero);
            if (scenario == "staged-drain-complete")
            {
                await closed.WaitAsync(TimeSpan.FromSeconds(9));
                if (installer.Arms != 1 || installer.PreparedCloses != 1 || installer.Cancels != 0)
                    throw new InvalidOperationException("A completed playback save did not authorize exactly one normal staged close.");
            }
            else
            {
                if (retiredIdentity && await Task.WhenAny(installer.Canceled.Task, closed).WaitAsync(TimeSpan.FromSeconds(9)) == closed)
                    throw new InvalidOperationException($"An outstanding {scenario} playback save authorized restart: arms={installer.Arms}, preparedCloses={installer.PreparedCloses}, cancels={installer.Cancels}, saveCompleted={heldSave.Task.IsCompleted}.");
                await installer.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(9)); await Task.Delay(100);
                if (installer.Arms != 0 || installer.PreparedCloses != 0 || installer.Cancels == 0 || closed.IsCompleted)
                    throw new InvalidOperationException($"Failed playback save closed Silo or authorized activation: arms={installer.Arms}, preparedCloses={installer.PreparedCloses}, cancels={installer.Cancels}, closed={closed.IsCompleted}.");
                var lifetime = (CancellationTokenSource)typeof(MainWindow).GetField("_appUpdateLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
                if (lifetime.IsCancellationRequested || (bool)typeof(MainWindow).GetField("_receiverShutdownStarted", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!)
                    throw new InvalidOperationException("A failed manual update left the still-open app's lifetime or close state stopped.");
                if ((bool)typeof(PlayerService).GetProperty("NativePlaybackBlocked", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!)
                    throw new InvalidOperationException("A failed manual update prevented the next playback from creating a renderer.");
                if (scenario == "staged-drain-held")
                {
                    await Until(() => frame.Content is PasswordRecoveryPage { IsLoaded: true } && !nav.IsPaneVisible);
                    if (!frame.IsEnabled || !Descendants<Button>(frame).Any(button => button.IsEnabled && button.Visibility == Visibility.Visible))
                        throw new InvalidOperationException("Recovery controls stayed disabled after Now Listening and the failed handoff ended.");
                }
            }
            Program.Log($"PASS: actual MainWindow {scenario} preserves the completed-stage playback-save gate: prepares={installer.Prepares}, arms={installer.Arms}, preparedCloses={installer.PreparedCloses}, cancels={installer.Cancels}; no helper/installer executed.");
        }
        finally { heldSave.TrySetResult(); }
    }

    private static async Task CheckHostWindowAsync(MainWindow owner)
    {
        var path = Path.Combine(Program.AppDirectory, "Updater", "SiloPlayer.UpdateHost.dll");
        var type = Assembly.LoadFrom(path).GetType("SiloPlayer.UpdateHost.UpdateProgressWindow", throwOnError: true)!;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        var progressWindow = (Window)Activator.CreateInstance(type, true, hwnd.ToInt64())!;
        // This fixture's windows are transparent and never in front; keep the panel shown so it renders.
        type.GetProperty("ManagesVisibility")!.SetValue(progressWindow, false);
        TransparentFixtureWindow.Configure(progressWindow);
        var apply = type.GetMethod("Apply", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("The progress view has no production presentation entry point.");
        // The app embeds a compatibility copy of Core types. Construct frames in
        // the helper's own assembly identity rather than passing the app copy.
        var messageType = apply.GetParameters().Single().ParameterType;
        object Message(string kind, string text, long completed = 0, long total = 0)
            => Activator.CreateInstance(messageType, kind, null, text, completed, total, 0, 0L, null)!;
        object Download(long completed, long total, int files, int count, long fileBytes, long fileTotal)
            => Activator.CreateInstance(messageType, "download", null, null, completed, total, 0, 0L, null, files, count, fileBytes, fileTotal)!;
        var status = (TextBlock)type.GetProperty("Status")!.GetValue(progressWindow)!;
        var bar = (ProgressBar)type.GetProperty("Progress")!.GetValue(progressWindow)!;
        var percent = (TextBlock)type.GetProperty("Percent")!.GetValue(progressWindow)!;
        var cancel = (Button)type.GetProperty("Cancel")!.GetValue(progressWindow)!;
        var details = (HyperlinkButton)type.GetProperty("Details")!.GetValue(progressWindow)!;
        var restartNow = (Button)type.GetProperty("RestartNow")!.GetValue(progressWindow)!;
        var later = (Button)type.GetProperty("Later")!.GetValue(progressWindow)!;
        var content = (FrameworkElement)progressWindow.Content;
        try
        {
            progressWindow.AppWindow.Show(false);
            var progressHwnd = WinRT.Interop.WindowNative.GetWindowHandle(progressWindow);
            foreach (var size in new nint[] { 0, 1 })
                if (TaskbarIdentityNativeFixture.IconFingerprint(progressHwnd, size) != TaskbarIdentityNativeFixture.IconFingerprint(hwnd, size))
                    throw new InvalidOperationException("Updater title-bar/taskbar icon differs from the bundled Silo icon.");
            Program.Log("PASS: actual updater window uses bundled Silo pixels for small title-bar and large taskbar icons.");
            foreach (var point in new[] { (X: 140, Y: 120, Width: 1000, Height: 800), (X: 260, Y: 160, Width: 620, Height: 700), (X: -220, Y: -150, Width: 700, Height: 650) })
            {
                owner.AppWindow.Move(new(point.X, point.Y)); owner.AppWindow.ResizeClient(new(point.Width, point.Height));
                await Task.Delay(650); AssertHostBounds();
            }

            // Collapsed: "Updating…", the bar with its percentage, and Details.
            apply.Invoke(progressWindow, [Download(6_291_456, 10_485_760, 37, 61, 524_288, 1_048_576)]);
            await Task.Delay(400);
            if (status.Text != "Updating…" || bar.IsIndeterminate || Math.Abs(bar.Value - 60) > .01 || percent.Text != "60%"
                || !IsShown(details, content) || !IsShown(cancel, content))
                throw new InvalidOperationException("Collapsed update panel did not show Updating…, its percentage, Details and Cancel.");
            var collapsed = HostRect();
            await CaptureAsync(content, "update-panel-collapsed.png");

            // Details expands upward: same bottom edge, taller panel, download counts shown.
            Invoke(details);
            await Task.Delay(400);
            var expanded = HostRect();
            if (expanded.Bottom - expanded.Top <= collapsed.Bottom - collapsed.Top + 40 || Math.Abs(expanded.Bottom - collapsed.Bottom) > 2 || expanded.Left != collapsed.Left
                || !Descendants<TextBlock>(content).Any(t => t.Text == "37 / 61" && IsShown(t, content)) || !Descendants<TextBlock>(content).Any(t => t.Text == "Hide details"))
                throw new InvalidOperationException($"Details did not expand the panel upward: collapsed={collapsed.Top}..{collapsed.Bottom}, expanded={expanded.Top}..{expanded.Bottom}.");
            AssertHostBounds();
            await CaptureAsync(content, "update-panel-expanded.png");
            Invoke(details);
            await Task.Delay(400);
            var again = HostRect();
            if (again.Top != collapsed.Top || again.Bottom != collapsed.Bottom || Descendants<TextBlock>(content).Any(t => t.Text == "37 / 61" && IsShown(t, content)))
                throw new InvalidOperationException("Details did not collapse back to the minimal panel.");
            Program.Log($"PASS: actual update panel docks bottom-right, expands upward ({collapsed.Bottom - collapsed.Top}px -> {expanded.Bottom - expanded.Top}px, bottom fixed) and collapses back.");

            // Ready: Restart now or Later; Later explains the next start finishes the update.
            var ask = (Task<bool>)type.GetMethod("AskRestartAsync")!.Invoke(progressWindow, [CancellationToken.None])!;
            await Task.Delay(400);
            if (!IsShown(restartNow, content) || !IsShown(later, content) || IsShown(bar, content) || ask.IsCompleted)
                throw new InvalidOperationException("Ready update panel did not ask Restart now or Later.");
            AssertHostBounds();
            await CaptureAsync(content, "update-panel-ready.png");
            Click(later);
            if (!ask.IsCompleted || await ask) throw new InvalidOperationException("Later did not answer the ready question.");
            await Task.Delay(400);
            if (!Descendants<TextBlock>(content).Any(t => t.Text.Contains("next time you start Silo", StringComparison.Ordinal) && IsShown(t, content)) || (string)cancel.Content != "Close")
                throw new InvalidOperationException("Later did not explain that the next start finishes the update.");
            await CaptureAsync(content, "update-panel-later.png");
            Program.Log("PASS: actual update panel asks Restart now or Later once downloaded; Later explains the next start finishes the update.");

            apply.Invoke(progressWindow, [Message("progress", "Installing alongside current version", 50, 100)]);
            await Task.Delay(100);
            if (status.Text != "Installing alongside current version" || bar.IsIndeterminate || Math.Abs(bar.Value - 50) > .01)
                throw new InvalidOperationException("Actual progress view did not render deterministic installation progress.");
            apply.Invoke(progressWindow, [Message("failed", "Silo has not confirmed startup yet. Your previous version is preserved; launch Silo again to recover if the new version exited. No running app will be closed.")]);
            await Task.Delay(400);
            content.UpdateLayout();
            var cancelBounds = cancel.TransformToVisual(content).TransformBounds(new Windows.Foundation.Rect(0, 0, cancel.ActualWidth, cancel.ActualHeight));
            var host = HostRect();
            var hostHeight = (host.Bottom - host.Top) / content.XamlRoot.RasterizationScale;
            if (cancelBounds.Y < 0 || cancelBounds.Bottom > Math.Min(content.ActualHeight, hostHeight) + 1)
                throw new InvalidOperationException("Updater failure status clips its actionable Close control.");
            await CaptureAsync(content, "update-host-error.png");
            if (owner.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.Maximize(); await Task.Delay(650); AssertHostBounds(); presenter.Restore();
            }
            Program.Log("PASS: actual update panel follows owner client bounds, remains in monitor work area, renders real progress/error states and preserves its actionable control without any worker/elevation.");
        }
        finally { progressWindow.Close(); }

        NativeRect HostRect()
        {
            if (!GetWindowRect(WinRT.Interop.WindowNative.GetWindowHandle(progressWindow), out var actual)) throw new System.ComponentModel.Win32Exception();
            return actual;
        }
        void AssertHostBounds()
        {
            if (!GetClientRect(hwnd, out var ownerRect)) throw new System.ComponentModel.Win32Exception();
            var origin = new NativePoint(); if (!ClientToScreen(hwnd, ref origin)) throw new System.ComponentModel.Win32Exception();
            var info = new NativeMonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) throw new System.ComponentModel.Win32Exception();
            var actual = HostRect();
            var width = actual.Right - actual.Left; var height = actual.Bottom - actual.Top;
            var margin = (int)Math.Round(16 * content.XamlRoot.RasterizationScale);
            var expectedX = Math.Clamp(origin.X + ownerRect.Right - margin - width, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width));
            var expectedY = Math.Clamp(origin.Y + ownerRect.Bottom - margin - height, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height));
            Program.Log($"Update panel: ownerClient={origin.X},{origin.Y},{ownerRect.Right},{ownerRect.Bottom}; work={info.Work.Left},{info.Work.Top},{info.Work.Right},{info.Work.Bottom}; actual={actual.Left},{actual.Top},{width},{height}; expected={expectedX},{expectedY}.");
            if (Math.Abs(actual.Left - expectedX) > 2 || Math.Abs(actual.Top - expectedY) > 2)
                throw new InvalidOperationException("Update panel is not docked to the owner's bottom-right corner inside the work area.");
        }
    }

    private static void Invoke(HyperlinkButton button) => ((IInvokeProvider)new HyperlinkButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static bool IsShown(FrameworkElement element, FrameworkElement root)
    {
        for (DependencyObject? current = element; current is not null && !ReferenceEquals(current, root); current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
        return element.Visibility == Visibility.Visible && element.ActualHeight > 0;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeMonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    private static async Task CheckDialogCenteringAsync(MainWindow window, FrameworkElement root, NavigationView nav, ContentDialog dialog)
    {
        var surface = Descendants<Border>(dialog).Single(border => border.Name == "BackgroundElement");
        var cases = new[]
        {
            (Width: 460, Height: 760, Open: false, Visible: true, X: -20000, Y: -20000),
            (Width: 900, Height: 700, Open: true, Visible: true, X: -20000, Y: -20000),
            (Width: 1280, Height: 900, Open: true, Visible: true, X: -15000, Y: -13000),
            (Width: 1280, Height: 900, Open: false, Visible: true, X: -15000, Y: -13000),
            (Width: 1280, Height: 900, Open: false, Visible: false, X: 120, Y: 90)
        };
        var index = 0;
        foreach (var item in cases)
        {
            window.AppWindow.Move(new(item.X, item.Y));
            window.AppWindow.ResizeClient(new(item.Width, item.Height));
            nav.IsPaneVisible = item.Visible; nav.IsPaneOpen = item.Open;
            await Task.Delay(450); root.UpdateLayout(); dialog.UpdateLayout();
            AssertCentered("case" + ++index);
            if (index is 1 or 3 or 5) await CaptureAsync(dialog, "update-centered-" + index + ".png");
        }
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.Maximize();
            await Task.Delay(450); root.UpdateLayout(); dialog.UpdateLayout();
            AssertCentered("maximized"); await CaptureAsync(dialog, "update-centered-maximized.png");
            presenter.Restore();
        }

        void AssertCentered(string label)
        {
            var owner = root.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, root.ActualWidth, root.ActualHeight));
            var bounds = surface.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
            var dx = bounds.X + bounds.Width / 2 - (owner.X + owner.Width / 2);
            var dy = bounds.Y + bounds.Height / 2 - (owner.Y + owner.Height / 2);
            Program.Log($"Update dialog {label}: root={owner}; surface={bounds}; centerDelta={dx:R},{dy:R}; rasterScale={root.XamlRoot.RasterizationScale:R}; pane={nav.IsPaneVisible}/{nav.IsPaneOpen}.");
            if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2)
                throw new InvalidOperationException($"Silo updates is offset from the complete app center in {label}: {dx:R},{dy:R}.");
            if (bounds.X < owner.X - 1 || bounds.Y < owner.Y - 1 || bounds.Right > owner.Right + 1 || bounds.Bottom > owner.Bottom + 1)
                throw new InvalidOperationException("The centered update surface is clipped in " + label);
        }
    }

    // Scrollbar gutter: the release notes body fits a tall window with no gutter. In a 900x440 window it scrolls with its notes and
    // preferences clear of the bar, while Check for updates, Update now and Later stay outside the scroll area and inside the window,
    // at default and Extra Large text.
    private static async Task CheckBodyGutterAsync(MainWindow window, FrameworkElement root, ContentDialog dialog)
    {
        var size = window.AppWindow.ClientSize;
        ScrollViewer Body() => Descendants<ScrollViewer>(dialog).Single(x => x.Name == "AppUpdateBodyScroll");
        window.AppWindow.ResizeClient(new(1920, 1400)); await Task.Delay(350); root.UpdateLayout(); dialog.UpdateLayout();
        // The body is capped at 480px; with the fixture's update available it may already overflow at that cap.
        if (Body().ScrollableHeight <= .5) ScrollbarGutterSurfaces.Fits(Body(), 0, "Update notes, 1920x1400");
        else Program.Log($"TRACE Update notes, 1920x1400: the 480px body overflows by {Body().ScrollableHeight:0.#}px even in a tall window; it has no fitting state here (right padding {Body().Padding.Right:0.#}).");
        await CaptureAsync(dialog, "gutter-update-notes-fits.png");
        window.AppWindow.ResizeClient(new(900, 440)); await Task.Delay(350); root.UpdateLayout(); dialog.UpdateLayout();
        var buttons = ScrollbarGutterSurfaces.Commands(dialog).Append(Descendants<Button>(dialog).Single(x => x.Name == "AppUpdateCheckButton")).ToList();
        await ScrollbarGutterSurfaces.OverflowAsync(Body, (DependencyObject)dialog.Content, "Update notes, 900x440", dialog, "gutter-update-notes",
            (viewer, at) => ScrollbarGutterSurfaces.Reachable(buttons, viewer, at));
        window.AppWindow.ResizeClient(size); await Task.Delay(350); root.UpdateLayout();
        Body().ChangeView(null, 0, null, true); await Task.Delay(100);
    }

    private static async Task CheckDialogContentFitAsync(MainWindow window, FrameworkElement root, ContentDialog dialog, AppUpdateService updates, UpdateWire wire)
    {
        var surface = Descendants<Border>(dialog).Single(x => x.Name == "BackgroundElement");
        var check = Descendants<Button>(dialog).Single(x => x.Content as string == "Check for updates");
        var primary = Descendants<Button>(dialog).Single(x => x.Name == "PrimaryButton");
        var later = Descendants<Button>(dialog).Single(x => x.Name == "CloseButton");
        var mode = Descendants<ComboBox>(dialog).Single(x => x.Name == "AppUpdateModeCombo");
        var sizes = new[] { (3840, 2160), (1920, 1080), (1280, 720), (900, 540), (460, 700) };
        foreach (var (width, height) in sizes)
        {
            window.AppWindow.ResizeClient(new(width, height));
            await Task.Delay(180); root.UpdateLayout(); dialog.UpdateLayout();
            AssertVisible(check); AssertVisible(primary); AssertVisible(later);
            var before = Box(check);
            var scroll = Descendants<ScrollViewer>(dialog.Content as DependencyObject ?? dialog)
                .SingleOrDefault(x => x.Content is StackPanel panel && Descendants<ComboBox>(panel).Contains(mode));
            if (scroll is null || scroll.ScrollableHeight <= 0)
                throw new InvalidOperationException("Long update content has no bounded body scroller containing its preferences.");
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await Task.Delay(100);
            if (Math.Abs(Box(check).Y - before.Y) > 1)
                throw new InvalidOperationException("Check for updates moves out of reach when the body scrolls.");
            mode.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(100); AssertVisible(mode);
            check.Focus(FocusState.Programmatic);
            await Task.Delay(50); AssertVisible(check);
            scroll.ChangeView(null, 0, null, true);
            if (width is 3840 or 900 or 460) await CaptureAsync(dialog, $"update-content-fit-{width}.png");
            Program.Log($"PASS: long update content {width}x{height}, raster={root.XamlRoot.RasterizationScale:R}; Check and footer fully visible, preferences scroll/focus into view.");
        }
        foreach (var text in Descendants<TextBlock>(dialog.Content as DependencyObject ?? dialog)) text.FontSize *= 1.5;
        window.AppWindow.ResizeClient(new(900, 600));
        await Task.Delay(200); dialog.UpdateLayout();
        AssertVisible(check); AssertVisible(primary); AssertVisible(later);
        mode.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(100); AssertVisible(mode);
        wire.Notes = "## Synthetic changelog after recheck\nA short release summary.";
        var requests = wire.MetadataRequests; Click(check);
        await Until(() => wire.MetadataRequests > requests && !updates.State.IsChecking);
        await Until(() => Descendants<TextBlock>(dialog).Any(x => x.Name == "AppUpdateReleaseNotes" && x.Text.Contains("after recheck")));
        AssertVisible(check); AssertVisible(primary); AssertVisible(later);
        await CaptureAsync(dialog, "update-content-fit-large-text-refreshed.png");
        Program.Log("PASS: enlarged body text and live metadata recheck preserve complete Check/Update/Later controls and refresh the release notes without closing the dialog.");

        Windows.Foundation.Rect Box(FrameworkElement item) => item.TransformToVisual(null).TransformBounds(new(0, 0, item.ActualWidth, item.ActualHeight));
        void AssertVisible(FrameworkElement item) => AssertWithinViewport(item, surface);
    }

    private static void AssertWithinViewport(FrameworkElement item, FrameworkElement surface)
    {
            static Windows.Foundation.Rect Box(FrameworkElement value) => value.TransformToVisual(null).TransformBounds(new(0, 0, value.ActualWidth, value.ActualHeight));
            var bounds = Box(item); var outer = Box(surface);
            if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.X < outer.X - 1 || bounds.Y < outer.Y - 1 || bounds.Right > outer.Right + 1 || bounds.Bottom > outer.Bottom + 1)
                throw new InvalidOperationException($"Update control {item.Name}/{(item as Button)?.Content} exceeds the dialog: {bounds}; surface={outer}.");
            for (DependencyObject? parent = VisualTreeHelper.GetParent(item); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is FrameworkElement clip && (parent is ScrollViewer || parent.GetType().Name == "ScrollContentPresenter"))
                {
                    var viewport = Box(clip);
                    if (bounds.Y < viewport.Y - 1 || bounds.Bottom > viewport.Bottom + 1)
                        throw new InvalidOperationException($"Update control {item.Name}/{(item as Button)?.Content} is clipped by {clip.Name}/{parent.GetType().Name}: {bounds}; viewport={viewport}.");
                }
    }

    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition()) { if (DateTime.UtcNow >= until) throw new TimeoutException("Update UI condition did not settle."); await Task.Delay(20); }
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i); if (child is T found) yield return found;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout(); var raster = new RenderTargetBitmap(); await raster.RenderAsync(element);
        if (raster.PixelWidth == 0 || raster.PixelHeight == 0) throw new InvalidOperationException("Update capture has no pixels.");
        var pixels = (await raster.GetPixelsAsync()).ToArray();
        var file = await (await StorageFolder.GetFolderFromPathAsync(Program.ResultDirectory)).CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)raster.PixelWidth, (uint)raster.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }
    private sealed class SafeInstaller : IAppUpdateInstaller
    {
        public bool IsSupported => true;
        public string? LauncherRoot;
        public bool CanScheduleFullInstaller => LauncherRoot is null || UpdateInstallation.SupportsVersionedFullInstaller(LauncherRoot);
        public int Calls; public bool Restart; public int ConfirmedCloses;
        public TaskCompletionSource<bool>? Handoff;
        public Task<bool> ScheduleAsync(AppRelease release, string path, bool restart, CancellationToken ct)
        {
            if (!CanScheduleFullInstaller) return Task.FromResult(false);
            if (!File.Exists(path)) throw new InvalidOperationException("Missing synthetic staged package.");
            Calls++; Restart = restart; return Handoff?.Task ?? Task.FromResult(true);
        }
        public void ConfirmNormalClose() { if (Calls != 0) ConfirmedCloses++; }
    }
    private sealed class SafeStagedInstaller : IAppUpdateInstaller, IStagedAppUpdateInstaller
    {
        public bool IsSupported => true;
        public DateTimeOffset? AuthorityCooldownUntil => null;
        public bool HasPreparedHandoff { get; private set; }
        public int Prepares, Arms, Cancels, PreparedCloses;
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> PrepareAsync(AppRelease release, PreparedUpdatePackage package, bool restart, long ownerWindow, CancellationToken ct)
        { Prepares++; HasPreparedHandoff = true; return Task.FromResult(true); }
        public void ArmNormalClose() { if (!HasPreparedHandoff) throw new InvalidOperationException("No prepared transaction."); Arms++; }
        public void CancelPreparedHandoff() { if (HasPreparedHandoff) Cancels++; HasPreparedHandoff = false; Canceled.TrySetResult(); }
        public Task<bool> ScheduleAsync(AppRelease release, string installerPath, bool restart, CancellationToken ct)
            => throw new InvalidOperationException("A prepared transaction must not schedule a legacy installer.");
        public void ConfirmNormalClose() { if (HasPreparedHandoff) PreparedCloses++; }
    }
    private static async Task CheckChannelsAsync(MainWindow window, FrameworkElement root, IServiceProvider services,
        AppUpdateService updates, NavigationService navigation)
    {
        await CheckStagedCloseConfirmationAsync();
        navigation.Navigate<SettingsPage>();
        await Until(() => navigation.Frame?.Content is SettingsPage { IsLoaded: true });
        var settings = (SettingsPage)navigation.Frame!.Content; settings.SelectSettingsSection("Playback");
        var combo = settings.FindName("AppUpdateSettingsChannelCombo") as ComboBox
            ?? throw new InvalidOperationException("Settings is missing the Stable/Beta channel selection.");
        if (combo.SelectedIndex != 0 || updates.Channel != AppUpdateChannel.Stable) throw new InvalidOperationException("Stable is not the native default.");
        var warning = (TextBlock)settings.FindName("AppUpdateSettingsBetaWarning");
        var operation = (SemaphoreSlim)typeof(AppUpdateService).GetField("_operation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(updates)!;
        await operation.WaitAsync();
        try
        {
            combo.SelectedIndex = 1;
            if (!updates.IsChangingChannel || services.GetRequiredService<SettingsService>().Load().UpdateChannel != updates.Channel)
                throw new InvalidOperationException("Settings did not persist the channel before draining old work.");
            navigation.Navigate<HomePage>();
            await Until(() => navigation.Frame?.Content is HomePage { IsLoaded: true });
            if (!updates.IsChangingChannel) throw new InvalidOperationException("Leaving Settings canceled the app-owned transition.");
        }
        finally { operation.Release(); }
        await Until(() => updates.Channel == AppUpdateChannel.Beta && !updates.IsChangingChannel && updates.State.Release?.IsBeta == true);
        navigation.Navigate<SettingsPage>(); await Until(() => navigation.Frame?.Content is SettingsPage { IsLoaded: true });
        settings = (SettingsPage)navigation.Frame!.Content; settings.SelectSettingsSection("Playback");
        combo = (ComboBox)settings.FindName("AppUpdateSettingsChannelCombo");
        warning = (TextBlock)settings.FindName("AppUpdateSettingsBetaWarning");
        await Until(() => updates.Channel == AppUpdateChannel.Beta && updates.State.Release?.IsBeta == true && warning.Visibility == Visibility.Visible);
        if (services.GetRequiredService<SettingsService>().Load().UpdateChannel != AppUpdateChannel.Beta)
            throw new InvalidOperationException("Native channel selection did not persist.");
        if (warning.Visibility != Visibility.Visible || !warning.Text.Contains("bugs", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Beta selection has no visible warning.");
        var installed = (TextBlock)settings.FindName("AppUpdateInstalledVersionText");
        var identity = ReleaseVersion.FromAssembly(typeof(App).Assembly);
        if (!installed.Text.Contains(identity.Text, StringComparison.Ordinal) || !installed.Text.Contains(identity.Designation, StringComparison.Ordinal))
            throw new InvalidOperationException("Installed semantic version/designation is missing.");
        var settingsScroll = Descendants<ScrollViewer>(settings).First();
        await Until(() => settingsScroll.ScrollableHeight > 0);
        settingsScroll.ChangeView(null, settingsScroll.ScrollableHeight, null, true);
        await Until(() => Math.Abs(settingsScroll.VerticalOffset - settingsScroll.ScrollableHeight) < 2);
        root.UpdateLayout(); AssertWithinViewport(combo, root); AssertWithinViewport(warning, root);
        await CaptureAsync(root, "channels-settings-beta.png");
        navigation.Navigate<HomePage>(); await Until(() => navigation.Frame?.Content is HomePage { IsLoaded: true });
        var showing = window.ShowAppUpdateDialogAsync();
        var field = typeof(MainWindow).GetField("_appUpdateDialog", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Until(() => field.GetValue(window) is ContentDialog { IsLoaded: true });
        var dialog = (ContentDialog)field.GetValue(window)!;
        var selection = Descendants<ComboBox>(dialog).Single(c => c.Name == "AppUpdateChannelCombo");
        if (selection.SelectedIndex != 1 || !Descendants<TextBlock>(dialog).Any(t => t.Text.Contains(OfferedVersion + "-beta.12", StringComparison.Ordinal)))
            throw new InvalidOperationException("Dialog did not show the eligible semantic beta.");
        await CaptureAsync((FrameworkElement)dialog.Content, "channels-dialog-beta.png");
        selection.SelectedIndex = 0;
        await Until(() => updates.Channel == AppUpdateChannel.Stable && !updates.IsChangingChannel && !updates.State.IsChecking
            && updates.State.Release is null && !dialog.IsPrimaryButtonEnabled && selection.IsEnabled);
        if (identity.IsPrerelease && !Descendants<TextBlock>(dialog).Any(t => t.Text.Contains("downgrade", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Ahead-of-stable beta does not explain waiting without downgrade.");
        selection.SelectedIndex = 1; await Until(() => updates.State.Release?.IsBeta == true && dialog.IsPrimaryButtonEnabled);
        dialog.Hide(); await showing;
        navigation.Navigate<SettingsPage>(); await Until(() => navigation.Frame?.Content is SettingsPage { IsLoaded: true });
        if (((ComboBox)((SettingsPage)navigation.Frame!.Content).FindName("AppUpdateSettingsChannelCombo")).SelectedIndex != 1)
            throw new InvalidOperationException("Reopened Settings lost the selected channel.");
        if (services.GetRequiredService<UpdateWire>().Downloads != 0 || services.GetRequiredService<SafeInstaller>().Calls != 0)
            throw new InvalidOperationException("Channel presentation started a package or setup.");
        Program.Log("PASS: native settings/dialog persist Stable/Beta, show semantic installed/available identities and beta warning, retire old offers, wait for Stable without downgrade and preserve reopen state without setup.");
    }

    private static async Task CheckStagedCloseConfirmationAsync()
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pipeField = typeof(WindowsAppUpdateInstaller).GetField("stagedPipe", flags)!;
        var transactionField = typeof(WindowsAppUpdateInstaller).GetField("stagedTransaction", flags)!;
        var armedField = typeof(WindowsAppUpdateInstaller).GetField("stagedCloseArmed", flags)!;
        foreach (var scenario in new[] { "connected", "peer-exited", "disposed", "unarmed" })
        {
            var installer = new WindowsAppUpdateInstaller(Path.Combine(Program.ResultDirectory, "synthetic-close-cache"));
            var name = "SiloUpdate-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var connection = pipe.WaitForConnectionAsync(deadline.Token);
            await client.ConnectAsync(deadline.Token); await connection;
            var transaction = Guid.NewGuid().ToString("N");
            pipeField.SetValue(installer, pipe); transactionField.SetValue(installer, transaction);
            if (!installer.HasPreparedHandoff) throw new InvalidOperationException("Synthetic handoff did not connect.");
            if (scenario != "unarmed") installer.ArmNormalClose();
            if (scenario == "peer-exited") client.Dispose();
            if (scenario == "disposed") pipe.Dispose();
            installer.ConfirmNormalClose(); // Must not throw even if the earlier IsConnected observation is stale.
            if (installer.HasPreparedHandoff || pipeField.GetValue(installer) is not null
                || transactionField.GetValue(installer) is not null || (bool)armedField.GetValue(installer)!)
                throw new InvalidOperationException("Close confirmation retained a dead or already-consumed handoff.");
            installer.ConfirmNormalClose(); // Once-only/no-send path.
            if (scenario == "connected")
            {
                var message = await UpdateHostProtocol.ReadAsync(client, deadline.Token);
                if (message.Kind != "close" || message.TransactionId != transaction)
                    throw new InvalidOperationException("Armed normal close lost its transaction confirmation.");
            }
            if (scenario == "unarmed" && await client.ReadAsync(new byte[1], deadline.Token) != 0)
                throw new InvalidOperationException("Unarmed handoff sent a close confirmation.");
        }
        Program.Log("PASS: staged close confirms only armed handoffs and tolerates exited/disposed pipes without aborting normal close; synthetic pipes only, no updater/setup.");
    }

    private static async Task CheckFullFallbackAsync(MainWindow window, IServiceProvider services, AppUpdateService updates,
        ContentDialog dialog, FieldInfo field, Task closed, string scenario)
    {
        var installer = services.GetRequiredService<SafeInstaller>();
        var primary = Descendants<Button>(dialog).Single(b => b.Name == "PrimaryButton");
        Click(primary); await Until(() => updates.State.ReadyInstaller is not null && (closed.IsCompleted || dialog.PrimaryButtonText == "Install full update"));
        if (closed.IsCompleted || installer.Calls != 0 || field.GetValue(window) != dialog || dialog.PrimaryButtonText != "Install full update")
            throw new InvalidOperationException("First click closed/scheduled Silo before explicit full-migration confirmation.");
        if (!Descendants<TextBlock>(dialog).Any(t => t.Visibility == Visibility.Visible && t.Text.Contains("full installer", StringComparison.OrdinalIgnoreCase)
            && t.Text.Contains("close", StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Full migration close/save explanation is missing.");
        await CaptureAsync((FrameworkElement)dialog.Content, "full-fallback-confirmation.png");

        // This fixture assembly has the default 1.0.0.0 FileVersion. Read it as
        // an old root launcher; never execute it or change a registered install.
        var oldRoot = Path.Combine(Program.ResultDirectory, "old-launcher-installation");
        Directory.CreateDirectory(oldRoot);
        File.Copy(typeof(AppUpdateNativeFixture).Assembly.Location, Path.Combine(oldRoot, "SiloPlayer.exe"), overwrite: true);
        installer.LauncherRoot = oldRoot;
        if (installer.CanScheduleFullInstaller) throw new InvalidOperationException("Old-launcher fixture unexpectedly supports full migration.");
        var refresh = typeof(MainWindow).GetMethod("RefreshUpdateDialog", BindingFlags.Instance | BindingFlags.NonPublic)!;
        refresh.Invoke(window, null);
        if (dialog.IsPrimaryButtonEnabled || dialog.PrimaryButtonText != "Manual installer required"
            || !Descendants<TextBlock>(dialog).Any(t => t.Visibility == Visibility.Visible && t.Text == UpdateInstallation.ManualFullInstallerMessage))
            throw new InvalidOperationException("Old launcher still offers in-app installation instead of manual guidance.");
        var link = Descendants<HyperlinkButton>(dialog).Single(b => b.Name == "AppUpdateFullRelease");
        if (link.Visibility != Visibility.Visible || link.NavigateUri?.AbsoluteUri != "https://github.com/ellermw/SiloDesktopApp/releases/tag/" + updates.State.Release!.Tag)
            throw new InvalidOperationException("Manual migration has no release-page link.");
        if (await installer.ScheduleAsync(updates.State.Release!, updates.State.ReadyInstaller!, true, default))
            throw new InvalidOperationException("Old-launcher schedule was accepted.");
        typeof(MainWindow).GetField("_manualUpdateRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        var allowClose = await (Task<bool>)typeof(MainWindow).GetMethod("PrepareAppUpdateExitAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
        if (allowClose || closed.IsCompleted || installer.Calls != 0 || installer.ConfirmedCloses != 0
            || ((CancellationTokenSource)typeof(MainWindow).GetField("_appUpdateLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).IsCancellationRequested)
            throw new InvalidOperationException("Rejected old-launcher migration did not leave Silo open and running.");
        installer.LauncherRoot = null;
        refresh.Invoke(window, null);
        if (!dialog.IsPrimaryButtonEnabled || dialog.PrimaryButtonText != "Install full update")
            throw new InvalidOperationException("Compatible full-migration action did not recover.");
        Program.Log("PASS: old root launcher rejects full scheduling, shows manual guidance with a release link and vetoes manual-update close without stopping Silo.");

        if (scenario == "full-fallback-manual") Click(primary);
        else
        {
            Click(Descendants<Button>(dialog).Single(b => b.Name == "CloseButton")); await Until(() => field.GetValue(window) is null);
            updates.SetMode(AppUpdateMode.Automatic);
            if (updates.ShouldInstallOnExit) throw new InvalidOperationException("Full migration armed automatic exit setup.");
            SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, IntPtr.Zero, IntPtr.Zero);
        }
        await closed.WaitAsync(TimeSpan.FromSeconds(10));
        var expected = scenario == "full-fallback-manual" ? 1 : 0;
        if (installer.Calls != expected || installer.ConfirmedCloses != expected || (expected != 0 && !installer.Restart))
            throw new InvalidOperationException("Explicit full fallback consent/restart policy was not preserved.");
        Program.Log("PASS: native full fallback downloads/verifies first, keeps Silo open for explicit second-click consent, preserves Later/automatic no-migration policy and normal-close restart intent; only synthetic SafeInstaller executed.");
    }

    private sealed class UpdateWire : HttpMessageHandler
    {
        private readonly byte[] _package = "Synthetic update, never executable"u8.ToArray();
        public int Downloads;
        public bool HoldDownload;
        public bool HoldMetadata;
        public bool LimitMetadata;
        public bool ChannelCatalog;
        public int MetadataRequests;
        public string Notes = "## Synthetic changelog\nFixed playback.\n- UI updates";
        public TaskCompletionSource MetadataEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DownloadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDownload = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                MetadataRequests++;
                if (LimitMetadata)
                {
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(45));
                    return limited;
                }
                if (HoldMetadata) { MetadataEntered.TrySetResult(); await ReleaseMetadata.Task.WaitAsync(ct); }
                var version = ChannelCatalog ? request.RequestUri.AbsolutePath.EndsWith("/latest") ? "1.2.516" : OfferedVersion + "-beta.12" : OfferedVersion;
                var release = new { tag_name = "v" + version, draft = false, prerelease = version.Contains('-'), body = Notes, published_at = "2026-10-28T12:00:00Z",
                    assets = new[] { new { name = "SiloInstaller-Windows-x64.exe", state = "uploaded", size = _package.Length, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(_package)), browser_download_url = "https://github.com/ellermw/SiloDesktopApp/releases/download/v"+version+"/SiloInstaller-Windows-x64.exe" } } };
                var json = ChannelCatalog && request.RequestUri.AbsolutePath.EndsWith("/releases") ? JsonSerializer.Serialize(new[] { release }) : JsonSerializer.Serialize(release);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (request.RequestUri.Host != "github.com") throw new InvalidOperationException("Native update fixture attempted remote networking.");
            Downloads++; DownloadEntered.TrySetResult();
            if (HoldDownload) await ReleaseDownload.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_package) };
        }
    }
}
