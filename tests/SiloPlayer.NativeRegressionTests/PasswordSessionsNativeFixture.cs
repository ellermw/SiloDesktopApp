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
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class PasswordSessionsNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var servicesField = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = servicesField.GetValue(null);
        using var handler = new Wire();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://password-sessions-fixture.invalid");
        var authApi = new AuthApi(client);
        using var auth = new AuthService(client, authApi);
        auth.SetTokens("fixture-current-session", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("primary-fixture", profile: new() { Id = "primary-fixture", Name = "Primary", IsPrimary = true });
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "password-session-settings"));
        var api = new SettingsApi(client);
        var theme = new ThemeService(settings, api);
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authApi).AddSingleton<PlaybackApi>()
            .AddSingleton(new AccessibilityService(settings, theme))
            .AddSingleton(new SiloPlayer.Core.Localization.AppLanguagePreference(api))
            .AddSingleton(sp => new SiloPlayer.Core.Localization.AppLocaleCoordinator(
                sp.GetRequiredService<SiloPlayer.Core.Localization.AppLanguagePreference>(),
                SiloPlayer.Core.Localization.LocaleService.Shared, settings, () => ["en-US"], "en-US",
                AppLocalization.PostTo(parent.DispatcherQueue)))
            .AddTransient(_ => new SettingsViewModel(api, new CatalogApi(client), authApi,
                new HistoryImportApi(client), new WatchProvidersApi(client), auth, theme, settings,
                new AccessibilityService(settings, theme))).BuildServiceProvider();
        servicesField.SetValue(null, new FixtureServices(services, (IServiceProvider)previous!));
        SettingsPage? page = null;
        try
        {
            page = new SettingsPage { Width = 900, Height = 740 };
            parent.Children.Add(page);
            await Task.Delay(100);
            Invoke(page, "BuildSettingsOverview");
            var vm = (AccountPasswordViewModel)typeof(SettingsPage).GetField("_accountPassword", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!;
            async Task OpenAccount()
            {
                Invoke(page, "ShowSettingsDetail", page.FindName("AccountPasswordTab"));
                await Until(() => !vm.IsLoading);
            }
            var option = (CheckBox)page.FindName("AccountSignOutOtherSessions");
            var group = (StackPanel)page.FindName("AccountSignOutOtherSessionsGroup");
            var description = (TextBlock)page.FindName("AccountSignOutOtherSessionsDescription");
            var submit = (Button)page.FindName("AccountPasswordSubmit");
            var current = (PasswordBox)page.FindName("AccountCurrentPassword");
            var replacement = (PasswordBox)page.FindName("AccountNewPassword");
            var confirmation = (PasswordBox)page.FindName("AccountConfirmPassword");
            var message = (InfoBar)page.FindName("AccountPasswordMessage");
            foreach (var support in new bool?[] { null, false, true })
            {
                handler.Support = support;
                await OpenAccount();
                Check(group.Visibility == (support == true ? Visibility.Visible : Visibility.Collapsed), "Capability option visibility");
                Check(option.IsChecked == false, "Option starts unchecked on each visit");
            }
            var passwordHint = (TextBlock)page.FindName("AccountPasswordRequirements");
            var passwordError = (TextBlock)page.FindName("AccountNewPasswordError");
            handler.PolicyMinimum = 12;
            await OpenAccount();
            Check(passwordHint.Text == "At least 12 characters and no more than 72 bytes.", "Account password displays live server limits");
            current.Password = "current synthetic password";
            replacement.Password = confirmation.Password = "short";
            await Task.Delay(100);
            Invoke(page, "AccountPasswordSubmit_Click", submit, new RoutedEventArgs());
            Check(passwordError.Visibility == Visibility.Visible && passwordError.Text == "Use at least 12 characters.",
                "Account password errors are placed beside the new password");
            foreach (var width in new[] { 1440, 460 })
            {
                page.Width = width;
                await Task.Delay(150);
                await MediaParityNativeFixture.CaptureAsync(page, $"pw-account-{width}.png");
            }
            page.Width = 900;
            handler.PolicyMinimum = 8;
            await OpenAccount();

            Check(option.IsEnabled && AutomationProperties.GetHelpText(option).Contains("API keys"), "Option enabled with accessible explanation");
            var explanation = description.Text;
            description.Text = "Synthetic alternate session explanation.";
            await Until(() => AutomationProperties.GetHelpText(option) == description.Text);
            description.Text = explanation;
            await Until(() => AutomationProperties.GetHelpText(option) == description.Text);
            // Force a compact form to prove native text wrapping and ordering.
            var form = (StackPanel)page.FindName("AccountPasswordForm");
            form.Width = 300;
            page.UpdateLayout();
            Check(description.TextWrapping == TextWrapping.Wrap && description.ActualHeight > 24 &&
                description.ActualWidth <= 268 && group.ActualWidth <= 300, "Wrapped option description fits narrow form");
            var top = option.TransformToVisual(form).TransformPoint(new(0, 0)).Y;
            var next = submit.TransformToVisual(form).TransformPoint(new(0, 0)).Y;
            Check(top >= confirmation.TransformToVisual(form).TransformPoint(new(0, 0)).Y + confirmation.ActualHeight &&
                next >= top + group.ActualHeight, "Option layout does not overlap passwords or submit");

            async Task Fill()
            {
                current.Password = "fixture old password";
                replacement.Password = confirmation.Password = "fixture new password";
                await Task.Delay(100);
            }
            await Fill();
            Invoke(page, "AccountPasswordSubmit_Click", submit, new RoutedEventArgs());
            await Until(() => !vm.IsSubmitting);
            Check(!handler.Body.TryGetProperty("sign_out_other_sessions", out _), "Unchecked advertised option omits member");
            ((IToggleProvider)new CheckBoxAutomationPeer(option).GetPattern(PatternInterface.Toggle)).Toggle();
            Check(vm.SignOutOtherSessions, "Actual CheckBox toggle reaches view model");
            await Fill();
            handler.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(page, "AccountPasswordSubmit_Click", submit, new RoutedEventArgs());
            Check(vm.IsSubmitting && !option.IsEnabled && !submit.IsEnabled && !current.IsEnabled, "Pending submission disables actual controls");
            Check(handler.Body.GetProperty("sign_out_other_sessions").GetBoolean(), "Opted-in request sends true");
            handler.Pending.SetResult(new(HttpStatusCode.NoContent));
            await Until(() => !vm.IsSubmitting);
            handler.Pending = null;
            Check(option.IsChecked == false && current.Password.Length == 0 && replacement.Password.Length == 0 && confirmation.Password.Length == 0,
                "Success resets selection and native sensitive inputs");
            Check(message.Message == "Password changed. Other devices are signed out." && client.AccessToken == "fixture-current-session",
                "Success reflects sent choice and preserves current sign-in");
            option.IsChecked = true;
            handler.Allowed = false;
            await OpenAccount();
            Check(group.Visibility == Visibility.Collapsed && !option.IsEnabled && !submit.IsEnabled && option.IsChecked == false,
                "Read-only capability hides and clears option");
            handler.Allowed = true;
            await OpenAccount();
            foreach (var mode in new[] { "network", "credentials" })
                foreach (var scenario in new[] { "choice", "submit", "departure", "same-visit-submit" })
                    await DelayedLinkRefresh(mode, scenario);

            async Task DelayedLinkRefresh(string mode, string scenario)
            {
                await OpenAccount();
                await Until(() => (bool)typeof(SettingsPage).GetField("_signInLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!);
                var provider = new AuthProvider { InstallationId = 5, DisplayName = "Fixture Provider", Mode = mode };
                Invoke(page, "ShowAccountConnectForm", provider);
                var body = (StackPanel)page.FindName("AccountSignInBody");
                All<PasswordBox>(body).Single(box => Equals(box.Header, "Silo password")).Password = "fixture linking password";
                if (mode == "credentials")
                {
                    All<TextBox>(body).Single().Text = "fixture user";
                    All<PasswordBox>(body).Single(box => Equals(box.Header, "Fixture Provider password")).Password = "fixture provider password";
                }
                var delayed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                handler.IdentityPending = delayed;
                var reads = handler.DelayedIdentityReads;
                var connect = All<Button>(body).Single(button => Equals(button.Content, "Connect"));
                var readsBeforeConnect = handler.CapabilityReads;
                if (scenario == "same-visit-submit")
                {
                    option.IsChecked = true;
                    await Fill();
                    handler.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    Invoke(page, "AccountPasswordSubmit_Click", submit, new RoutedEventArgs());
                    Check(vm.IsSubmitting, "Same visit must have a pending opted-in password request");
                }
                ((IInvokeProvider)new ButtonAutomationPeer(connect).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => handler.DelayedIdentityReads == reads + 1);
                handler.IdentityPending = null;
                if (scenario == "same-visit-submit")
                {
                    delayed.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[],"can_unlink":false}""") });
                    await Until(() => (bool)typeof(SettingsPage).GetField("_signInLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!);
                    Check(handler.CapabilityReads == readsBeforeConnect && vm.IsSubmitting &&
                        !handler.PasswordCancellation.IsCancellationRequested,
                        $"Same-visit {mode} link refresh reloaded or canceled the password submission");
                    Check(option.IsChecked == true && !option.IsEnabled && !submit.IsEnabled &&
                        current.Password == "fixture old password" && replacement.Password == "fixture new password" &&
                        confirmation.Password == "fixture new password", "Same-visit link refresh cleared the pending form");
                    handler.Pending!.SetResult(new(HttpStatusCode.NoContent));
                    await Until(() => !vm.IsSubmitting);
                    handler.Pending = null;
                    Check(message.Message == "Password changed. Other devices are signed out." &&
                        handler.Body.GetProperty("sign_out_other_sessions").GetBoolean(),
                        "Same-visit link refresh lost request-specific success feedback");
                    return;
                }
                Invoke(page, "ShowSettingsOverview");
                if (scenario != "departure")
                {
                    await OpenAccount();
                    option.IsChecked = true;
                    await Fill();
                    if (scenario == "submit")
                    {
                        handler.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        Invoke(page, "AccountPasswordSubmit_Click", submit, new RoutedEventArgs());
                        Check(vm.IsSubmitting, "New visit must have a pending opted-in password request");
                    }
                }
                var capabilityReads = handler.CapabilityReads;
                delayed.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[],"can_unlink":false}""") });
                // Drain the old async-void control callback after its canceled
                // identity read returns; all transport is in memory.
                await Task.Delay(150);
                Check(handler.CapabilityReads == capabilityReads,
                    $"Delayed {mode} link refresh restarted password loading after {scenario}");
                if (scenario == "departure")
                    Check(!vm.CanChangePassword && !vm.SignOutOtherSessions, "Departed link refresh revived the password form");
                else
                {
                    Check(option.IsChecked == true && vm.SignOutOtherSessions && current.Password == "fixture old password",
                        $"Delayed {mode} link refresh cleared the newer visit's choice or inputs");
                    if (scenario == "submit")
                    {
                        Check(vm.IsSubmitting && !option.IsEnabled, "Delayed link refresh canceled the newer password submit");
                        handler.Pending!.SetResult(new(HttpStatusCode.NoContent));
                        await Until(() => !vm.IsSubmitting);
                        handler.Pending = null;
                        Check(message.Message == "Password changed. Other devices are signed out." &&
                            handler.Body.GetProperty("sign_out_other_sessions").GetBoolean(), "New visit lost request-specific success feedback");
                    }
                }
            }
            var codeHost = (StackPanel)page.FindName("AccountAppCodeHost");
            handler.AppKeys = """{"state":"available","sign_in":true,"app_codes":false}""";
            await OpenAccount();
            Check(codeHost.Children.Count == 0, "Closed enrollment does not show an app code action");
            Invoke(page, "ShowSettingsDetail", page.FindName("SessionsTab"));
            var devices = (StackPanel)page.FindName("SessionAppDevicesHost");
            await Until(() => All<TextBlock>(devices).Any(block => block.Text.Contains("Fixture connected app")));
            Check(All<Button>(devices).Any(button => AutomationProperties.GetAutomationId(button) == "RemoveSiloDevice"),
                "An existing app is removable while new enrollment is closed");
            Check(((StackPanel)page.FindName("SessionAppCodeHost")).Children.Count == 0,
                "Signed-in sessions hide app code setup independently of device removal");
            var sessions = (StackPanel)page.FindName("SessionCardsContainer");
            await Until(() => All<HyperlinkButton>(sessions).Any(link => (link.Content as string)?.Contains("signs back in", StringComparison.OrdinalIgnoreCase) == true));
            Button? DeviceButton(string id) => All<Button>(devices).SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == id);
            foreach (var failKeys in new[] { false, true })
            {
                handler.FailedRead = failKeys ? "/api/v2/auth/keys" : "/api/v2/auth/device/preapprovals";
                await OpenAccount();
                Invoke(page, "ShowSettingsDetail", page.FindName("SessionsTab"));
                var retry = failKeys ? "RetrySiloAppKeys" : "RetrySiloPreapprovals";
                var working = failKeys ? "WithdrawSiloPreapproval" : "RemoveSiloDevice";
                var missing = failKeys ? "RemoveSiloDevice" : "WithdrawSiloPreapproval";
                await Until(() => DeviceButton(retry) != null && DeviceButton(working) != null);
                var action = DeviceButton(working);
                Check(action!.IsEnabled && DeviceButton(missing) == null, "A failed read leaves the other section usable");
                handler.FailedRead = null;
                ((IInvokeProvider)new ButtonAutomationPeer(DeviceButton(retry)!).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => DeviceButton(missing) != null && DeviceButton(retry) == null);
                Check(ReferenceEquals(action, DeviceButton(working)), "Retry only replaces the failed section");
            }
            handler.AppKeys = """{"state":"available","sign_in":true,"enroll":true,"app_codes":true}""";
            await OpenAccount();
            await Until(() => All<Button>(codeHost).Any(button => AutomationProperties.GetAutomationId(button) == "IssueSiloAppCode"));
            handler.AppKeys = null;
            await OpenAccount();

            // A section's rows that arrive after it is shown take the app's text size.
            var preferences = settings.Load(); preferences.UiTextScale = "x-large"; settings.Save(preferences);
            try
            {
                var held = handler.SessionsHold = new TaskCompletionSource();
                sessions.Children.Clear();
                Invoke(page, "ShowSettingsDetail", page.FindName("SessionsTab"));
                await Task.Delay(500);
                TextBlock[] Rows() => All<TextBlock>(sessions).Where(block => block.Text.Contains("Fixture late session")).ToArray();
                Check(Rows().Length == 0, "The sessions are still on their way");
                held.SetResult();
                handler.SessionsHold = null;
                await Until(() => Rows().Length > 0);
                for (var waited = 0; waited < 4000 && Rows().Any(block => block.ReadLocalValue(Typography) == DependencyProperty.UnsetValue); waited += 50) await Task.Delay(50);
                Check(Rows().All(block => block.ReadLocalValue(Typography) != DependencyProperty.UnsetValue && Math.Abs(block.FontSize - SizeAtDefault(block) * 1.25) < .01),
                    "Session rows drawn after the section was shown take the largest text");
                Program.Log("PASS: Settings rows that arrive late take the largest text (" + string.Join("/", Rows().Select(block => block.FontSize.ToString("0.##"))) + ").");
                await CheckSettingsReplacementsAsync(page);
            }
            finally
            {
                handler.SessionsHold?.TrySetResult();
                handler.SessionsHold = null;
                preferences = settings.Load(); preferences.UiTextScale = "default"; settings.Save(preferences);
            }
            await OpenAccount();
            option.IsChecked = true;
            parent.Children.Remove(page);
            await Task.Delay(100);
            Check(!vm.SignOutOtherSessions && option.IsChecked == false, "Unload clears actual checkbox and model");
            Program.Log("PASS: password sessions actual visibility/default/toggle/payload/pending/reset/layout/current-session checks.");
            Program.Log("PASS: Silo app code visibility, existing connected apps, and session key attribution.");
        }
        finally
        {
            handler.Pending?.TrySetResult(new(HttpStatusCode.NoContent));
            handler.IdentityPending?.TrySetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[],"can_unlink":false}""") });
            if (page is not null) parent.Children.Remove(page);
            // Allow native Unloaded handlers to release the fixture account
            // before restoring or disposing its service provider, including failures.
            await Task.Delay(100);
            servicesField.SetValue(null, previous);
        }
    }

    private static async Task CheckSettingsReplacementsAsync(SettingsPage page)
    {
        // Mount the real menu in the watched section with a local draft, without another server read.
        var draft = (List<SiloPlayer.Core.Models.Settings.PrimaryMenuItem>)typeof(SettingsPage)
            .GetField("_interfaceMenuDraft", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        draft.Clear();
        draft.AddRange(UICustomizationService.DefaultDesktopMenu());
        ((StackPanel)page.FindName("InterfacePanel")).Visibility = Visibility.Visible;
        var menu = (StackPanel)page.FindName("InterfacePrimaryMenuHost");
        Invoke(page, "BuildInterfacePrimaryMenu");
        TextBlock[] Labels() => menu.Children.Cast<Border>().Select(border => (TextBlock)((Grid)border.Child).Children[1]).ToArray();
        await Until(() => menu.ActualHeight > 0 && Labels().All(label => label.FontSize == 16.25));
        var height = menu.ActualHeight;
        var first = Labels()[0];
        var down = All<Button>(menu).Single(button => button.Tag is ValueTuple<int, int> action && action == (0, 1));
        Invoke(page, "InterfaceMenuAction_Click", down, new RoutedEventArgs());
        await Until(() => Labels()[1].Text == first.Text && Labels().All(label => label.FontSize == 16.25));
        Check(menu.ActualHeight == height && !ReferenceEquals(first, Labels()[1]), "Reordered menu labels stay enlarged without a resize");

        page.Width = 900;
        Invoke(page, "ShowSettingsOverview");
        var groups = (StackPanel)page.FindName("SettingsOverviewGroups");
        var profile = (Button)page.FindName("SettingsCurrentProfileButton");
        await Until(() => page.ActualWidth < 1024 && All<TextBlock>(profile).Any(text => text.FontSize == 17.5));
        var oldProfile = profile.Content;
        Invoke(page, "BuildSettingsOverview"); // the final rebuild after the settings reads
        var section = (StackPanel)groups.Children[0];
        var card = (Button)((Grid)section.Children[1]).Children[0];
        await Until(() => All<TextBlock>(card).Any(text => text.FontSize == 15) && All<TextBlock>(profile).Any(text => text.FontSize == 17.5));
        Invoke(page, "ReflowSettingsDirectory");
        Check(!ReferenceEquals(oldProfile, profile.Content) && ((TextBlock)section.Children[0]).FontSize == 15 &&
            All<TextBlock>(card).Any(text => text.FontSize == 17.5), "Rebuilt narrow overview keeps enlarged headings, titles, descriptions and profile text");
    }

    /// <summary>The size an element had before the app's text size, from the baseline the service keeps on it.</summary>
    private static double SizeAtDefault(TextBlock block)
    {
        var baseline = block.GetValue(Typography)!;
        return (double)baseline.GetType().GetProperty("FontSize")!.GetValue(baseline)!;
    }
    private static DependencyProperty Typography => (DependencyProperty)typeof(AccessibilityService)
        .GetField("BaselineProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private sealed class FixtureServices(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type type) => primary.GetService(type) ?? fallback.GetService(type);
    }
    private static void Invoke(SettingsPage page, string name, params object[] args)
        => typeof(SettingsPage).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args);
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T value) yield return value;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in All<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
        Check(done(), "Password session fixture did not settle");
    }
    private sealed class Wire : HttpMessageHandler
    {
        internal bool? Support;
        internal bool Allowed = true;
        internal string? AppKeys;
        internal string? FailedRead;
        internal TaskCompletionSource? SessionsHold;
        internal JsonElement Body;
        internal TaskCompletionSource<HttpResponseMessage>? Pending;
        internal TaskCompletionSource<HttpResponseMessage>? IdentityPending;
        internal CancellationToken PasswordCancellation;
        internal int CapabilityReads, DelayedIdentityReads;
        internal int PolicyMinimum = 8;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri?.Host == "password-sessions-fixture.invalid", "Unexpected fixture origin");
            var path = request.RequestUri!.AbsolutePath;
            if (path == FailedRead) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
            if (path == "/api/v2/auth/keys/capability")
                return AppKeys is { } keys ? new(HttpStatusCode.OK) { Content = new StringContent(keys) } : new(HttpStatusCode.NotFound);
            if (path == "/api/v2/auth/keys/session")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"list":true,"manage":true,"approve":true}""") };
            if (path == "/api/v2/auth/keys")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"devices":[{"id":"0c5f1a52-7e0c-4f0e-9f43-2f1f6f0c7d11","kind":"app","name":"Fixture connected app","status":"active"}]}""") };
            if (path == "/api/v2/auth/device/preapprovals")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[{"id":"5b1d7f0e-6a57-4d4e-8c59-0f3f3a0f4a10","device_name":"Fixture approved TV","expires_at":"2099-01-01T00:00:00Z"}]}""") };
            if (path == "/api/v2/auth/sessions/capabilities")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"available":true,"revoke_other_sessions":true}""") };
            if (path == "/api/v2/auth/sessions" && SessionsHold is { } hold)
            {
                await hold.Task.WaitAsync(ct);
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[{"id":"late-session","device_name":"Fixture late session"}],"page":{"has_more":false}}""") };
            }
            if (path == "/api/v2/auth/sessions")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[{"id":"app-session","device_name":"Fixture connected app","device_key_id":"0c5f1a52-7e0c-4f0e-9f43-2f1f6f0c7d11"}],"page":{"has_more":false}}""") };
            if (request.RequestUri!.AbsolutePath == "/api/v2/auth/password-policy")
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { minimum_length = PolicyMinimum, maximum_bytes = 72 })) };
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/v2/account/password/capability")
            {
                CapabilityReads++;
                var capability = new Dictionary<string, object>
                {
                    ["state"] = "available", ["allowed"] = Allowed, ["minimum_password_length"] = 8, ["maximum_password_bytes"] = 72
                };
                if (Support is { } support) capability["sign_out_other_sessions"] = support;
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(capability)) };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/v2/account/password")
            {
                PasswordCancellation = ct;
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Body = document.RootElement.Clone();
                return Pending is { } pending ? await pending.Task : new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/v2/account/identities")
            {
                if (IdentityPending is { } pending)
                {
                    DelayedIdentityReads++;
                    return await pending.Task; // Deliberately ignores cancellation to expose stale callbacks.
                }
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[],"can_unlink":false}""") };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath is "/api/v2/account/identities/link-network" or "/api/v2/account/identities/link-credentials")
                return new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"fixture-link","installation_id":"5","provider_name":"Fixture Provider"}""") };
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/v2/auth/providers")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[]}""") };
            throw new InvalidOperationException("Unexpected password-session fixture request");
        }
    }
}
