using System.Text.Json;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Plugins;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Graphics.Imaging;
using Windows.Storage;

internal static class AccountParityNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        using var handler = new Wire(); using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://account-parity-fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-access", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Primary", IsPrimary = true });
        var api = new SettingsApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "account-parity-settings"));
        var theme = new ThemeService(settings, api);
        var catalog = new CatalogApi(client);
        var vm = new SettingsViewModel(api, catalog, new AuthApi(client), new HistoryImportApi(client), new WatchProvidersApi(client), auth, theme, settings, new AccessibilityService(settings, theme));
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(api).AddSingleton(settings)
            .AddSingleton(catalog).AddSingleton(new AuthApi(client)).AddSingleton(vm).AddSingleton(new NavigationService()).AddSingleton(new ToastService())
            .AddSingleton<LoginViewModel>().AddSingleton<SignupViewModel>()
            .AddSingleton(new CardOverlayService(api)).AddSingleton(new UICustomizationService(api)).BuildServiceProvider();
        field.SetValue(null, services);
        SettingsPage? page = null; FrameworkElement? authPage = null;
        try
        {
            if (Environment.GetEnvironmentVariable("SILO_ACCOUNT_PARITY_CASE") == "password-policy")
            {
                await RequiredPasswordPendingAsync(parent, handler, auth, client);
                await SignupPolicyAsync(parent, services, handler);
                return;
            }
            await AuthBackdropGeometryAsync(parent);
            await PasswordRevealAsync(parent);
            await LoginSignupAsync(parent, services);
            await RequiredPasswordPendingAsync(parent, handler, auth, client);
            await services.GetRequiredService<UICustomizationService>().EnsureLoadedAsync();
            page = new SettingsPage { Width = 1400, Height = 740 };
            parent.Children.Add(page); await LayoutAsync(page);
            Invoke(page, "SyncInterfaceControls");
            Invoke(page, "ShowSettingsDetail", page.FindName("InterfaceTab"));
            var choices = (WrapPanel)page.FindName("InterfacePosterSizeChoices");
            if (choices.Children.OfType<RadioButton>().Count() != 3 || choices.Children.OfType<RadioButton>().Count(radio => radio.IsChecked == true) != 1)
                throw new InvalidOperationException("Interface does not expose one selected poster size among three visible choices.");
            var navigation = (ScrollViewer)page.FindName("SettingsNavigationScroller");
            if (navigation.Visibility != Visibility.Visible || ((Grid)page.FindName("SettingsLayoutGrid")).ColumnDefinitions[0].Width.Value != 240)
                throw new InvalidOperationException("Wide settings rail has incorrect responsive geometry.");
            var ui = services.GetRequiredService<UICustomizationService>();
            if (!ui.IsSupported || ui.IsUnavailable || !((FrameworkElement)page.FindName("InterfaceControls")).IsHitTestVisible
                || ((FrameworkElement)page.FindName("InterfaceStatusCard")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Interface available fixture did not load authoritative defaults: supported=" + ui.IsSupported + ", unavailable=" + ui.IsUnavailable);
            await CaptureAsync(page, "account-interface-wide.png");
            page.Width = 460; await LayoutAsync(page);
            if (navigation.Visibility != Visibility.Collapsed || ((FrameworkElement)page.FindName("SettingsHeaderGrid")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Narrow settings detail did not hide the overview header and rail.");
            var sizes = choices.Children.OfType<RadioButton>().ToArray();
            if (sizes.Length != 3 || sizes.Count(button => button.IsChecked == true) != 1 ||
                sizes.Any(button => !button.IsEnabled || button.ActualWidth <= 0 || button.ActualHeight <= 0))
                throw new InvalidOperationException("Narrow Interface does not render all three poster sizes and the current selection.");
            if (((FrameworkElement)page.FindName("SettingsBackButton")).Visibility != Visibility.Collapsed
                || ((Grid)page.FindName("SettingsLayoutGrid")).BorderThickness.Left != 0)
                throw new InvalidOperationException("Narrow settings still paints desktop outer chrome.");
            var title = (TextBlock)page.FindName("InterfaceTitleText");
            var titlePoint = title.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point());
            Program.Log("TRACE Interface heading " + titlePoint.X + "," + titlePoint.Y + " " + title.ActualWidth + "x" + title.ActualHeight);
            if (titlePoint.X < 0 || titlePoint.X + title.ActualWidth > page.ActualWidth + 1 ||
                titlePoint.Y < 0 || title.ActualHeight <= 0)
                throw new InvalidOperationException("Narrow Interface heading falls outside the viewport.");
            await CaptureAsync(page, "account-interface-narrow.png");
            var language = (ComboBox)page.FindName("SpokenLanguageComboBox");
            handler.FailNextCapabilities = true;
            handler.LibraryResponse = """{"items":[{"library_id":"71","audio_language":""}]}""";
            await vm.LoadCommand.ExecuteAsync(null);
            var library = vm.LibraryCards.Single();
            var cards = (FrameworkElement)page.FindName("LibraryCardsContainer");
            if (library.AudioLanguageRevision != 0 || library.AudioLanguage != "none" ||
                Descendants<ComboBox>(cards).First().SelectedItem is not ComboBoxItem { Tag: "none" })
                throw new InvalidOperationException("Failed capability discovery lost the legacy library null selection.");
            handler.ManifestRevision = 35;
            await vm.RefreshPlaybackSettingsSectionAsync(false, CancellationToken.None);
            var spoken = Descendants<ComboBox>(cards).First();
            if (library.AudioLanguageRevision != 35 || library.AudioLanguage != PlaybackAudioLanguage.Original ||
                spoken.SelectedItem is not ComboBoxItem { Tag: PlaybackAudioLanguage.Original } ||
                spoken.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "none")) || handler.LibraryWrites != 0)
                throw new InvalidOperationException("Capability retry did not refresh the library picker without saving.");
            handler.ManifestRevision = 15;
            await vm.RefreshPlaybackSettingsSectionAsync(false, CancellationToken.None);
            Invoke(page, "SyncComboBoxes");
            if (library.AudioLanguage != "none" || handler.LibraryWrites != 0)
                throw new InvalidOperationException("Changing revisions lost the stored library null or issued a write.");
            if ((language.Items[0] as ComboBoxItem)?.Content as string != "No preference")
                throw new InvalidOperationException("An older server advertised the new unset audio behavior.");
            handler.ManifestRevision = 35;
            handler.Spoken = "original";
            handler.FailEffectivePlayback = true;
            await vm.RefreshPlaybackSettingsSectionAsync(false, CancellationToken.None);
            Invoke(page, "SyncComboBoxes");
            if (vm.AudioLanguageRevision != 35 || vm.AudioLanguage != "" ||
                language.SelectedItem is not ComboBoxItem { Content: "Original language" })
                throw new InvalidOperationException("A failed effective read lost the negotiated audio revision or fallback alias.");
            handler.FailEffectivePlayback = false;
            Invoke(page, "ShowSettingsDetail", page.FindName("SubtitlesTab"));
            await vm.RefreshPlaybackSettingsSectionAsync(false, CancellationToken.None);
            Invoke(page, "SyncComboBoxes");
            await LayoutAsync(page);
            if (language.SelectedIndex != 0 || (language.SelectedItem as ComboBoxItem)?.Content as string != "Original language" ||
                language.Items.OfType<ComboBoxItem>().Any(option => PlaybackAudioLanguage.IsOriginal(option.Tag as string)) ||
                handler.SpokenWrites.Count != 0)
                throw new InvalidOperationException("The original-language alias was duplicated, mislabelled or written during load.");
            if (!string.IsNullOrEmpty(vm.ErrorMessage))
                throw new InvalidOperationException("The profile audio setting must render without a page error.");
            await CaptureAsync(page, "account-original-language.png");
            language.SelectedIndex = 1;
            await UntilAsync(() => handler.SpokenWrites.Count == 1);
            language.SelectedIndex = 0;
            await UntilAsync(() => handler.SpokenWrites.Count == 2);
            using (var saved = JsonDocument.Parse(handler.SpokenWrites.Last()))
                if (saved.RootElement.GetProperty("value").ValueKind != JsonValueKind.Null)
                    throw new InvalidOperationException("Original language must store a null value at profile scope.");
            Program.Log("PASS: revision 35 Original language, legacy fallback, alias normalization and explicit null write.");
            await VerifyAudioOverridesAsync(parent, page, api, handler);
            Set(page, "_suppressEvents", true);
            typeof(SettingsPage).GetMethod("SelectComboBoxByTag", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [language, "sr-Latn"]);
            if (!language.IsEditable || (language.SelectedItem as ComboBoxItem)?.Tag as string != "sr-Latn")
                throw new InvalidOperationException("Saved language outside the preset list was lost by the native editor.");
            parent.Children.Remove(page);
            await UntilAsync(() => !page.IsLoaded);
            page = null;

            var draft = new Dictionary<string, object?>();
            var form = new ProviderSchemaForm(new PluginAdminForm { Fields = [new() { Key = "enabled", Label = "Enabled", Control = "TOGGLE", DefaultValue = true }] }, draft);
            parent.Children.Add(form); await LayoutAsync(form);
            if (draft.Count != 0 || !Descendants<ToggleSwitch>(form).Single().IsOn)
                throw new InvalidOperationException("Rendering a default activated an optional provider configuration.");
            Descendants<ToggleSwitch>(form).Single().IsOn = false;
            if (!draft.TryGetValue("enabled", out var enabled) || !Equals(enabled, false))
                throw new InvalidOperationException("Native provider form did not retain an explicitly disabled toggle.");
            parent.Children.Remove(form);

            authPage = new ChoosePasswordPage { Width = 900, Height = 740 }; parent.Children.Add(authPage); await LayoutAsync(authPage);
            var card = Descendants<Border>(authPage).Single(border => border.MaxWidth == 384);
            if (card.Padding.Left != 52 || card.CornerRadius.TopLeft != 12 || Descendants<TextBlock>(card).Any(text => text.Text == "Fixture Silo"))
                throw new InvalidOperationException("Required-password page did not use the current inset auth-card geometry.");
            await CaptureAsync(authPage, "account-required-password-wide.png");
            authPage.Width = 460; await LayoutAsync(authPage);
            if (Math.Abs(card.ActualWidth - 384) > 1) throw new InvalidOperationException("Narrow auth card does not fit the viewport.");
            if (card.ActualHeight > 560 || card.ActualHeight < 480
                || !Descendants<TextBlock>(card).Any(text => text.Text == "Choose a new password" && text.TextWrapping == TextWrapping.Wrap))
                throw new InvalidOperationException("Required-password card stretches or clips its wrapped title: height=" + card.ActualHeight);
            Program.Log("TRACE Required password card " + card.ActualWidth + "x" + card.ActualHeight);
            await CaptureAsync(authPage, "account-required-password-narrow.png");
            parent.Children.Remove(authPage); authPage = null;
            Program.Log("PASS account parity native settings wide/narrow, visible choices, saved regional language, optional provider default and required-password layout");
        }
        finally
        {
            if (page != null)
            {
                parent.Children.Remove(page);
                await UntilAsync(() => !page.IsLoaded);
            }
            if (authPage != null) parent.Children.Remove(authPage);
            field.SetValue(null, previous);
        }
    }
    private static async Task AuthBackdropGeometryAsync(StackPanel parent)
    {
        var page = new ChoosePasswordPage { Width = 460, Height = 740 };
        parent.Children.Add(page);
        try
        {
            await LayoutAsync(page);
            var glows = Descendants<Border>(page).Where(border => border.Background is RadialGradientBrush).ToArray();
            if (glows.Length != 2)
                throw new InvalidOperationException("Actual required-password auth shell lacks the two current WebUI radial glows.");
            var primary = (RadialGradientBrush)glows.Single(border => Math.Abs(((RadialGradientBrush)border.Background).GradientStops[1].Offset - .28) < .001).Background;
            var ambient = (RadialGradientBrush)glows.Single(border => Math.Abs(((RadialGradientBrush)border.Background).GradientStops[1].Offset - .26) < .001).Background;
            if (Math.Abs(primary.Center.X - 82.8) > .1 || Math.Abs(primary.Center.Y - 133.2) > .1
                || Math.Abs(ambient.Center.X - 377.2) > .1 || Math.Abs(ambient.Center.Y - 88.8) > .1
                || primary.GradientStops[1].Color.A != 0 || ambient.GradientStops[1].Color.A != 0)
                throw new InvalidOperationException("Auth glows have incorrect source centers or transparency.");
            var primaryBitmap = new RenderTargetBitmap(); await primaryBitmap.RenderAsync(glows.Single(border => ReferenceEquals(border.Background, primary)));
            var pixels = (await primaryBitmap.GetPixelsAsync()).ToArray();
            if (primaryBitmap.PixelWidth == 0 || pixels.Length != primaryBitmap.PixelWidth * primaryBitmap.PixelHeight * 4)
                throw new InvalidOperationException("Actual auth glow could not be rendered.");
            var pixelX = (int)Math.Round(primaryBitmap.PixelWidth * .18);
            var pixelY = (int)Math.Round(primaryBitmap.PixelHeight * .18);
            var centerOffset = (pixelY * primaryBitmap.PixelWidth + pixelX) * 4;
            var bottomOffset = (primaryBitmap.PixelHeight - 1) * primaryBitmap.PixelWidth * 4;
            var alpha = pixels[centerOffset + 3];
            var primaryLayer = glows.Single(border => ReferenceEquals(border.Background, primary));
            Program.Log($"TRACE auth primary bitmap={primaryBitmap.PixelWidth}x{primaryBitmap.PixelHeight}, layer={primaryLayer.ActualWidth}x{primaryLayer.ActualHeight}, opacity={primaryLayer.Opacity}, center={primary.Center}, radius={primary.RadiusX},{primary.RadiusY}, stops={primary.GradientStops[0].Color}/{primary.GradientStops[1].Color}, centerBGRA={pixels[centerOffset]},{pixels[centerOffset+1]},{pixels[centerOffset+2]},{alpha}, bottomBGRA={pixels[bottomOffset]},{pixels[bottomOffset+1]},{pixels[bottomOffset+2]},{pixels[bottomOffset+3]}");
            await CaptureAsync(primaryLayer, "account-auth-primary-diagnostic.png");
            var shell = (Grid)page.Content;
            var formScroller = shell.Children.OfType<ScrollViewer>().Single();
            var formVisibility = formScroller.Visibility;
            try
            {
                formScroller.Visibility = Visibility.Collapsed; await LayoutAsync(page);
                var composite = new RenderTargetBitmap(); await composite.RenderAsync(shell);
                var compositePixels = (await composite.GetPixelsAsync()).ToArray();
                if (composite.PixelWidth == 0 || compositePixels.Length != composite.PixelWidth * composite.PixelHeight * 4)
                    throw new InvalidOperationException("Auth composite shell could not be captured.");
                var sample = ((int)Math.Round(composite.PixelHeight * .18) * composite.PixelWidth + (int)Math.Round(composite.PixelWidth * .18)) * 4;
                var edge = (composite.PixelHeight - 1) * composite.PixelWidth * 4;
                Program.Log($"TRACE auth composite={composite.PixelWidth}x{composite.PixelHeight}, shellBackground={((SolidColorBrush)shell.Background).Color}, primaryCenterBGRA={compositePixels[sample]},{compositePixels[sample+1]},{compositePixels[sample+2]},{compositePixels[sample+3]}, bottomBGRA={compositePixels[edge]},{compositePixels[edge+1]},{compositePixels[edge+2]},{compositePixels[edge+3]}");
                await CaptureAsync(shell, "account-auth-composite-diagnostic.png");
                var resources = Application.Current.Resources;
                var background = ((SolidColorBrush)resources["AppBackgroundBrush"]).Color;
                var accent = ((SolidColorBrush)resources["AccentBrush"]).Color;
                var ambientColor = resources.ContainsKey("AmbientBrush") && resources["AmbientBrush"] is SolidColorBrush ambientBrush
                    ? ambientBrush.Color : accent;
                void CompositePixel(int x, int y, Windows.UI.Color color, double opacity)
                {
                    var offset = (y * composite.PixelWidth + x) * 4;
                    double Blend(byte baseChannel, byte glow) => baseChannel * (1 - opacity) + glow * opacity;
                    if (Math.Abs(compositePixels[offset] - Blend(background.B, color.B)) > 2 ||
                        Math.Abs(compositePixels[offset + 1] - Blend(background.G, color.G)) > 2 ||
                        Math.Abs(compositePixels[offset + 2] - Blend(background.R, color.R)) > 2 || compositePixels[offset + 3] != 255)
                        throw new InvalidOperationException($"Actual auth composite glow pixel at {x},{y} differs from the source CSS blend for the active palette.");
                }
                CompositePixel((int)Math.Round(composite.PixelWidth * .18), (int)Math.Round(composite.PixelHeight * .18), accent, .18);
                CompositePixel((int)Math.Round(composite.PixelWidth * .82), (int)Math.Round(composite.PixelHeight * .12), ambientColor, .15);
                CompositePixel(0, composite.PixelHeight - 1, background, 0);
            }
            finally { formScroller.Visibility = formVisibility; await LayoutAsync(page); }
            if (Math.Abs(alpha - 46) > 2 || pixels[(primaryBitmap.PixelHeight - 1) * primaryBitmap.PixelWidth * 4 + 3] != 0)
                throw new InvalidOperationException("Auth primary glow rendered opacity differs from18%/transparent CSS stops.");
            await CaptureAsync(page, "account-auth-glows-narrow.png");
            page.Width = 600; page.Height = 800; await LayoutAsync(page);
            if (Math.Abs(primary.Center.X - 108) > .1 || Math.Abs(primary.Center.Y - 144) > .1)
                throw new InvalidOperationException("Actual auth shell glows did not follow viewport resize.");
            Program.Log("PASS actual auth shell two radial glows, source centers/transparency, rendered opacity and resize.");
        }
        finally { parent.Children.Remove(page); }
    }
    private static async Task PasswordRevealAsync(StackPanel parent)
    {
        var page = new ChoosePasswordPage { Width = 460, Height = 740 };
        parent.Children.Add(page);
        try
        {
            await LayoutAsync(page);
            var inputs = new[] { "_temporary", "_password", "_confirmation" }.Select(name => (PasswordBox)typeof(ChoosePasswordPage).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!).ToArray();
            if (inputs[0].FocusState == FocusState.Unfocused)
                throw new InvalidOperationException("Required-password temporary field did not receive the source initial focus.");
            var reveals = Descendants<Button>(page).Where(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Show password").ToArray();
            if (reveals.Length != 3 || reveals.Any(button => button.Visibility != Visibility.Visible || button.ActualWidth != 40 || button.ActualHeight != 36))
                throw new InvalidOperationException("Required-password empty idle fields lack three explicit40px password reveal actions.");
            var iconBitmap = new RenderTargetBitmap(); await iconBitmap.RenderAsync((FrameworkElement)reveals[0].Content);
            var iconPixels = (await iconBitmap.GetPixelsAsync()).ToArray();
            var expected = ((SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"]).Color;
            var colored = false;
            for (var offset = 0; offset + 3 < iconPixels.Length; offset += 4)
            {
                var alpha = iconPixels[offset + 3];
                if (alpha < 100) continue;
                if (Math.Abs(iconPixels[offset] * 255d / alpha - expected.B) < 4 && Math.Abs(iconPixels[offset + 1] * 255d / alpha - expected.G) < 4 && Math.Abs(iconPixels[offset + 2] * 255d / alpha - expected.R) < 4) colored = true;
            }
            if (!colored) throw new InvalidOperationException("Actual password eye glyph does not render its muted theme foreground.");
            inputs[0].Password = "fixture-secret";
            var invoke = (Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(reveals[0]).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!;
            invoke.Invoke(); await LayoutAsync(page);
            if (inputs[0].PasswordRevealMode != PasswordRevealMode.Visible || inputs[0].Password != "fixture-secret" || Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(reveals[0]) != "Hide password")
                throw new InvalidOperationException("Explicit password reveal did not preserve the value/change its accessible state.");
            invoke.Invoke(); await LayoutAsync(page);
            if (inputs[0].PasswordRevealMode != PasswordRevealMode.Hidden || inputs[0].Password != "fixture-secret")
                throw new InvalidOperationException("Explicit password masking did not preserve the value.");
            inputs[0].IsEnabled = false; await LayoutAsync(page);
            if (!reveals[0].IsEnabled) throw new InvalidOperationException("Password reveal lost the source independent reveal action while input is disabled.");
            await CaptureAsync(page, "account-required-password-explicit-reveal.png");
            Program.Log("PASS password idle reveal actions, explicit toggled masking/accessibility and value retention.");
        }
        finally { parent.Children.Remove(page); }
    }
    private static async Task LoginSignupAsync(StackPanel parent, IServiceProvider services)
    {
        var loginVm = services.GetRequiredService<LoginViewModel>();
        var signupVm = services.GetRequiredService<SignupViewModel>();
        await loginVm.LoadAuthInfoCommand.ExecuteAsync(null);
        await signupVm.CheckSignupStatusCommand.ExecuteAsync(null);
        foreach (var signup in new[] { false, true })
        {
            var frame = new Frame { Width = 900, Height = 740 };
            parent.Children.Add(frame);
            try
            {
                var type = signup ? typeof(SignupPage) : typeof(LoginPage);
                frame.Navigate(type);
                var page = (Page)frame.Content;
                await LayoutAsync(page);
                var inputs = Descendants<PasswordBox>(page).ToArray();
                var reveals = Descendants<Button>(page).Where(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Show password").ToArray();
                if (inputs.Length != (signup ? 2 : 1) || reveals.Length != inputs.Length || reveals.Any(button => button.Visibility != Visibility.Visible || button.ActualWidth != 40))
                    throw new InvalidOperationException("Actual " + (signup ? "signup" : "login") + " does not expose all idle reveal controls.");
                inputs[0].Password = "fixture-wrapper-password";
                Program.Log($"TRACE auth binding page={page.GetType().Name}, namedInput={ReferenceEquals(inputs[0], page.FindName("PasswordBox"))}, vmIdentity={ReferenceEquals(signup ? ((SignupPage)page).ViewModel : ((LoginPage)page).ViewModel, signup ? signupVm : loginVm)}, immediateFieldLength={inputs[0].Password.Length}, immediateVmLength={(signup ? signupVm.Password : loginVm.Password).Length}");
                await UntilAsync(() => (signup ? signupVm.Password : loginVm.Password) == inputs[0].Password);
                Program.Log($"TRACE auth binding settled page={page.GetType().Name}, fieldLength={inputs[0].Password.Length}, vmLength={(signup ? signupVm.Password : loginVm.Password).Length}");
                foreach (var button in reveals)
                {
                    var invoke = (Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!;
                    invoke.Invoke(); await LayoutAsync(page);
                    if (Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) != "Hide password") throw new InvalidOperationException("Auth reveal action does not expose its toggled state.");
                    invoke.Invoke(); await LayoutAsync(page);
                }
                if (inputs.Any(input => input.PasswordRevealMode != PasswordRevealMode.Hidden)) throw new InvalidOperationException("Auth field did not mask after toggle.");
                inputs[0].Password = "";
                await UntilAsync(() => (signup ? signupVm.Password : loginVm.Password) == "");
                var card = (Border)page.FindName(signup ? "SignupCard" : "LoginCard");
                void CardGeometry(bool narrow)
                {
                    var expectedWidth = signup ? 384 : narrow ? 412 : 448;
                    var form = (FrameworkElement)card.Child;
                    var contentHeight = form.DesiredSize.Height + card.Padding.Top + card.Padding.Bottom;
                    Program.Log($"TRACE auth geometry {page.GetType().Name} {page.ActualWidth}x{page.ActualHeight} card={card.ActualWidth}x{card.ActualHeight}, field={inputs[0].ActualWidth}x{inputs[0].ActualHeight}, radius={card.CornerRadius.TopLeft}");
                    if (Math.Abs(card.ActualWidth - expectedWidth) > 1 || Math.Abs(card.ActualHeight - contentHeight) > 2 || card.CornerRadius.TopLeft != 12
                        || card.Padding.Left != 52 || card.Padding.Top != 24 || card.BorderThickness.Left != 0 || Math.Abs(inputs[0].ActualWidth - (expectedWidth - 104)) > 1)
                        throw new InvalidOperationException("Actual auth card/field geometry differs from corrected-CSS reference: " + page.GetType().Name);
                    if (!signup)
                    {
                        var origin = (TextBlock)page.FindName("ServerOriginText");
                        var originBottom = origin.TransformToVisual(card).TransformPoint(new(0, origin.ActualHeight)).Y;
                        var fieldTop = inputs[0].TransformToVisual(card).TransformPoint(new()).Y;
                        if (origin.Visibility != Visibility.Visible || origin.ActualHeight <= 0 ||
                            origin.Text != ServerOriginDisplay.Format(services.GetRequiredService<AuthService>().ConfiguredServerUrl) ||
                            originBottom >= fieldTop)
                            throw new InvalidOperationException("The sign-in server origin must fit above the password field.");
                    }
                }
                CardGeometry(false);
                await CaptureAsync(page, signup ? "account-signup-wide.png" : "account-login-wide.png");
                frame.Width = 460; await LayoutAsync(page);
                CardGeometry(true);
                foreach (var input in inputs)
                {
                    var point = input.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point());
                    if (point.X < 0 || point.X + input.ActualWidth > 460 || input.ActualWidth <= 0)
                        throw new InvalidOperationException("Narrow auth password field overflows or is hidden.");
                }
                await CaptureAsync(page, signup ? "account-signup-narrow.png" : "account-login-narrow.png");
                if (signup) signupVm.ErrorMessage = "Fixture signup rejection"; else loginVm.ErrorMessage = "Fixture sign-in rejection";
                await LayoutAsync(page);
                await CaptureAsync(page, signup ? "account-signup-rejected-narrow.png" : "account-login-rejected-narrow.png");
                if (signup) signupVm.ErrorMessage = null; else loginVm.ErrorMessage = null;
            }
            finally { parent.Children.Remove(frame); }
        }
        Program.Log("PASS actual Login/Signup idle reveal, toggled accessibility, password binding, masking and responsive rejection captures.");
    }
    private static async Task SignupPolicyAsync(StackPanel parent, IServiceProvider services, Wire handler)
    {
        var vm = services.GetRequiredService<SignupViewModel>();
        handler.PolicyMinimum = 12;
        var page = new SignupPage { Width = 1440, Height = 740 };
        parent.Children.Add(page);
        try
        {
            await vm.CheckSignupStatusCommand.ExecuteAsync(null);
            vm.Username = "synthetic-viewer";
            vm.Email = "viewer@example.invalid";
            vm.Password = vm.ConfirmPassword = "short";
            await vm.SignupCommand.ExecuteAsync(null);
            await UntilAsync(() => Descendants<TextBlock>(page).Any(text => text.Text == "Use at least 12 characters." && text.Visibility == Visibility.Visible));
            foreach (var width in new[] { 1440, 460 })
            {
                page.Width = width;
                await LayoutAsync(page);
                await CaptureAsync(page, $"pw-signup-{width}.png");
            }
            Program.Log("PASS: native signup displays current policy and its local field error.");
        }
        finally { parent.Children.Remove(page); handler.PolicyMinimum = 8; }
    }

    private static async Task RequiredPasswordPendingAsync(StackPanel parent, Wire handler, AuthService auth, SiloApiClient client)
    {
        var original = auth.CurrentUser!;
        auth.SetCurrentUser(new() { Id = original.Id, Username = original.Username, Role = original.Role, PasswordChangeRequired = true });
        var page = new ChoosePasswordPage { Width = 460, Height = 740 };
        parent.Children.Add(page); await LayoutAsync(page);
        var inputs = new[] { "_temporary", "_password", "_confirmation" }.Select(name => (PasswordBox)typeof(ChoosePasswordPage).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!).ToArray();
        inputs[0].Password = "fixture-temporary"; inputs[1].Password = inputs[2].Password = "Fixture-new-password!";
        Set(page, "_flow", new RequiredPasswordTransition(auth, client));
        handler.PolicyMinimum = 12;
        await (Task)typeof(ChoosePasswordPage).GetMethod("RefreshPasswordPolicyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
        var save = (Button)typeof(ChoosePasswordPage).GetField("_save", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!;
        var signOut = Descendants<HyperlinkButton>(page).Single(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Sign out");
        handler.PasswordGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var disabled = false;
        try
        {
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(save).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            await UntilAsync(() => handler.PasswordWrites == 1);
            disabled = inputs.All(input => !input.IsEnabled) && signOut.IsEnabled && !save.IsEnabled && Equals(save.Content, "Saving...");
            await CaptureAsync(page, "account-required-password-pending.png");
        }
        finally
        {
            handler.PolicyMinimum = 14;
            handler.PasswordGate.TrySetResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("""{"type":"https://fixture.invalid/validation_failed","errors":[{"location":"body.new_password","code":"password_too_short"}]}""") });
            await UntilAsync(() => save.IsEnabled);
            handler.PasswordGate = null;
            try
            {
                if (!Descendants<TextBlock>(page).Any(text => text.Text == "This password is too short.") ||
                    !Descendants<TextBlock>(page).Any(text => text.Text.StartsWith("At least 14 characters.")))
                    throw new InvalidOperationException("Required-password policy error or refreshed hint is missing.");
                foreach (var width in new[] { 1440, 460 })
                {
                    page.Width = width;
                    await LayoutAsync(page);
                    await CaptureAsync(page, $"pw-required-{width}.png");
                }
            }
            finally { parent.Children.Remove(page); auth.SetCurrentUser(original); handler.PolicyMinimum = 8; }
        }
        if (!disabled) throw new InvalidOperationException("Required-password pending Save does not disable fields/show Saving or removes the source sign-out handoff.");
        if (inputs.Any(input => !input.IsEnabled) || !signOut.IsEnabled || inputs[0].Password != "fixture-temporary" || inputs[1].Password != "Fixture-new-password!")
            throw new InvalidOperationException("Required-password rejection did not restore its input draft and actions.");
        Program.Log("PASS required-password native pending fields/source sign-out handoff and rejected draft retry state");
    }
    private static async Task UntilAsync(Func<bool> ready)
    {
        for (var attempt = 0; attempt < 80; attempt++) { if (ready()) return; await Task.Delay(25); }
        throw new InvalidOperationException("Account native pending state did not complete.");
    }

    private static void Invoke(object target, string name, params object[] args) => target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
    private static async Task LayoutAsync(FrameworkElement element) { element.UpdateLayout(); await Task.Delay(120); element.UpdateLayout(); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var item in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return item;
    }
    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) throw new InvalidOperationException("Account parity fixture was not laid out for capture.");
        var pixels = await bitmap.GetPixelsAsync();
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
    }
    private static async Task VerifyAudioOverridesAsync(StackPanel parent, SettingsPage page, SettingsApi api, Wire wire)
    {
        var definition = DeviceSettingDisplay.ForRevision(35).Single(x => x.Key == PlaybackAudioLanguage.Key);
        var group = new Border { Child = new StackPanel(), Width = 900 };
        var device = new UserDevice { DeviceId = "living-room", ProfileId = "fixture" };
        var entry = new ContractEffectiveSettingEntry { Key = definition.Key, Value = JsonSerializer.SerializeToElement("en"),
            Scope = "profile", Source = "profile" };
        var values = new Dictionary<string, ContractEffectiveSettingEntry> { [entry.Key] = entry };
        var busy = 0;
        void Render()
        {
            ((StackPanel)group.Child).Children.Clear();
            Invoke(page, "AddDefinedDeviceControl", group, api, device, values, definition,
                new Dictionary<string, JsonElement>(), (Func<Task>)(() => Task.CompletedTask), (Action<int>)(delta => busy += delta));
        }
        parent.Children.Insert(0, group);
        try
        {
            Render();
            await LayoutAsync(group);
            var picker = Descendants<ComboBox>(group).Single();
            if (picker.SelectedItem is not ComboBoxItem { Tag: "en" }) throw new InvalidOperationException("Lost inherited English.");
            picker.SelectedIndex = 0;
            await UntilAsync(() => busy == 0 && wire.DeviceAudio.Count == 1);
            if (wire.DeviceAudio.Single() != (HttpMethod.Put, """{"value":null}"""))
                throw new InvalidOperationException("Device Original language must PUT an explicit null.");
            entry.Scope = entry.Source = "profile_device";
            entry.Value = JsonSerializer.SerializeToElement<object?>(null);
            Render();
            await LayoutAsync(group);
            if (Descendants<ComboBox>(group).Single().SelectedItem is not ComboBoxItem { Content: "Original language" })
                throw new InvalidOperationException("A null override did not reload as Original language.");
            await CaptureAsync(group, "device-original-language.png");
            var restore = Descendants<Button>(group).Single(button => Equals(button.Content, "Use your setting"));
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(restore)
                .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            await UntilAsync(() => busy == 0 && wire.DeviceAudio.Count == 2);
            if (wire.DeviceAudio.Last().Method != HttpMethod.Delete)
                throw new InvalidOperationException("Reset failed to restore device inheritance.");

            definition = DeviceSettingDisplay.ForRevision(35).Single(x => x.Key == "playback.max_bitrate_kbps");
            entry = new() { Key = definition.Key, Value = JsonSerializer.SerializeToElement(6100), Scope = "profile", Source = "profile" };
            values = new() { [entry.Key] = entry };
            Render();
            await LayoutAsync(group);
            picker = Descendants<ComboBox>(group).Single();
            if (picker.SelectedItem is not ComboBoxItem { Tag: "6100" } ||
                !picker.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "6000")) ||
                picker.Items[0] is not ComboBoxItem { Tag: "", Content: "No limit" })
                throw new InvalidOperationException("Missing bitrate ladder, inherited off-list cap or No limit.");
            picker.SelectedIndex = 0;
            await UntilAsync(() => busy == 0 && wire.DeviceBitrate.Count == 1);
            if (wire.DeviceBitrate.Single() != (HttpMethod.Put, """{"value":null}"""))
                throw new InvalidOperationException("Device No limit must PUT null.");
            entry.Scope = entry.Source = "profile_device";
            entry.Value = JsonSerializer.SerializeToElement<object?>(null);
            Render();
            await LayoutAsync(group);
            restore = Descendants<Button>(group).Single(button => Equals(button.Content, "Use your setting"));
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(restore)
                .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            await UntilAsync(() => busy == 0 && wire.DeviceBitrate.Count == 2);
            if (wire.DeviceBitrate.Last().Method != HttpMethod.Delete)
                throw new InvalidOperationException("Device bitrate reset must DELETE the override.");
        }
        finally { parent.Children.Remove(group); }

        var errors = 0;
        var saves = 0;
        var explicitNulls = new LibraryCardViewModel(new() { Id = 71 }, new() { AudioLanguage = "", SubtitleLanguage = "" },
            api, true, (_, _) => { }, _ => saves++, _ => errors++, 35);
        if (!explicitNulls.HasCustomOverrides || explicitNulls.AudioLanguage != PlaybackAudioLanguage.Original ||
            explicitNulls.SubtitleLanguage != "none" || !explicitNulls.SummaryText.Contains("None"))
            throw new InvalidOperationException("Explicit null language rows were presented as inherited.");
        var card = new LibraryCardViewModel(new() { Id = 71, Name = "Drama" },
            new() { LibraryId = 71, AudioLanguage = "original", SubtitleMode = "always" },
            api, true, (_, _) => { }, _ => saves++, _ => errors++);
        if (card.AudioLanguage != PlaybackAudioLanguage.Original || !card.SummaryText.Contains("Original language"))
            throw new InvalidOperationException("Library alias did not select its separate Original language row.");
        wire.FailLibraryWrite = true;
        card.AudioLanguage = "es";
        await UntilAsync(() => errors == 1);
        if (card.AudioLanguage != PlaybackAudioLanguage.Original) throw new InvalidOperationException("Refused library edit stayed visible.");
        var gate = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        card.ResetToDefaultsCommand.Execute(null);
        await UntilAsync(() => wire.LibraryWrites == 2);
        card.AudioLanguage = "fr";
        wire.LibraryGate = null;
        gate.TrySetResult(new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
        await UntilAsync(() => errors == 2 && saves == 1);
        if (card.AudioLanguage != "fr" || card.SubtitleMode != "always" || wire.LibraryWrites != 3)
            throw new InvalidOperationException("Failed reset overwrote a newer choice or failed to roll back the unedited field.");

        gate = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        card.ResetToDefaultsCommand.Execute(null);
        await UntilAsync(() => wire.LibraryWrites == 4);
        var replacement = new LibraryCardViewModel(new() { Id = 71 }, new() { AudioLanguage = "fr", SubtitleMode = "always" },
            api, true, (_, _) => { }, _ => saves++, _ => errors++);
        replacement.AudioLanguage = "fr";
        if (wire.LibraryWrites != 4 || replacement.SubtitleMode != "")
            throw new InvalidOperationException("Replacement card lost the pending reset or dispatched ahead of it.");
        wire.LibraryGate = null;
        gate.SetResult(new(HttpStatusCode.NoContent));
        await UntilAsync(() => saves == 3 && wire.LibraryWrites == 5);
        if (replacement.AudioLanguage != "fr" || replacement.SubtitleMode != "")
            throw new InvalidOperationException("Reset crossed the replacement card's edit.");

        // The DELETE committed, but its response was lost. An edit made during
        // readback must survive the stale response and trigger a fresh read.
        gate = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = wire.LibraryReads;
        replacement.ResetToDefaultsCommand.Execute(null);
        await UntilAsync(() => wire.LibraryWrites == 6);
        wire.LibraryGate = null;
        gate.SetException(new HttpRequestException("Lost response"));
        await UntilAsync(() => wire.LibraryReads == reads + 1);
        replacement.SubtitleMode = "off";
        wire.LibraryReadGate = null;
        wire.LibraryResponse = """{"items":[{"library_id":"71","subtitle_mode":"off"}]}""";
        read.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[]}""") });
        await UntilAsync(() => wire.LibraryReads == reads + 2 && saves == 4 && replacement.HasCustomOverrides);
        if (replacement.AudioLanguage != "" || replacement.SubtitleMode != "off")
            throw new InvalidOperationException("Readback restored an obsolete language or erased a newer edit.");

        gate = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.LibraryResponse = "{}"; // Missing items must not count as a confirmed empty list.
        replacement.AudioLanguage = "es";
        wire.LibraryGate = null;
        gate.SetResult(new(HttpStatusCode.GatewayTimeout) { Content = new StringContent("{}") });
        await UntilAsync(() => replacement.SummaryText.Contains("Could not verify"));
        wire.LibraryResponse = """{"items":[{"library_id":"71","audio_language":"es","subtitle_language":"","subtitle_mode":"always"}]}""";
        replacement.SubtitleMode = "always";
        await UntilAsync(() => replacement.HasCustomOverrides && replacement.SubtitleLanguage == "none");
        if (replacement.AudioLanguage != "es" || replacement.SubtitleMode != "always")
            throw new InvalidOperationException("A failed library readback was not retried after the next save.");

        // Another client changed only subtitles. A reload during an audio PATCH
        // must adopt that change both on screen and as the next rollback baseline.
        var beforeSave = saves;
        var writes = wire.LibraryWrites;
        gate = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        replacement.AudioLanguage = "fr";
        await UntilAsync(() => wire.LibraryWrites == writes + 1);
        var reloaded = new LibraryCardViewModel(new() { Id = 71 }, new() { AudioLanguage = "es", SubtitleMode = "auto" },
            api, true, (_, _) => { }, _ => saves++, _ => errors++);
        if (reloaded.AudioLanguage != "fr" || reloaded.SubtitleMode != "auto")
            throw new InvalidOperationException("Reload lost a pending audio edit or ignored fresh subtitle preferences.");
        wire.LibraryGate = null;
        gate.SetResult(new(HttpStatusCode.NoContent));
        await UntilAsync(() => saves == beforeSave + 1);

        var beforeErrors = errors;
        wire.LibraryResponse = "{}";
        gate = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        reloaded.AudioLanguage = "de";
        await UntilAsync(() => wire.LibraryWrites == writes + 2);
        wire.LibraryGate = null;
        gate.SetException(new HttpRequestException("Lost audio response"));
        await UntilAsync(() => errors == beforeErrors + 2); // write and failed readback
        wire.FailLibraryWrite = true;
        reloaded.SubtitleMode = "off";
        await UntilAsync(() => errors == beforeErrors + 4);
        if (reloaded.SubtitleMode != "auto" || reloaded.AudioLanguage != "de" || !reloaded.SummaryText.Contains("Could not verify"))
            throw new InvalidOperationException("Uncertain audio suppressed rollback of a definitively rejected subtitle edit.");
        Program.Log("PASS: device original override versus reset, library alias and rollback with a newer queued edit.");
        await VerifyLibraryReloadOrderingAsync(page.ViewModel, api, wire);
    }

    private static async Task VerifyLibraryReloadOrderingAsync(SettingsViewModel vm, SettingsApi api, Wire wire)
    {
        var saves = 0;
        var errors = 0;
        var writes = wire.LibraryWrites;
        var card = new LibraryCardViewModel(new() { Id = 71 }, new() { AudioLanguage = "en", SubtitleMode = "always" },
            api, true, (_, _) => { }, _ => saves++, _ => errors++);
        var audio = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        card.AudioLanguage = "fr";
        await UntilAsync(() => wire.LibraryWrites == writes + 1);
        card.SubtitleMode = "off";
        var replacement = new LibraryCardViewModel(new() { Id = 71 }, new() { AudioLanguage = "en", SubtitleMode = "auto" },
            api, true, (_, _) => { }, _ => saves++, _ => errors++);
        if (wire.LibraryWrites != writes + 1 || replacement.AudioLanguage != "fr" || replacement.SubtitleMode != "off")
            throw new InvalidOperationException("Reload lost the optimistic edits or dispatched the queued subtitle change early.");
        wire.LibraryGate = null;
        wire.FailLibraryWrite = true;
        audio.SetResult(new(HttpStatusCode.NoContent));
        await UntilAsync(() => saves == 1 && errors == 1);
        if (replacement.AudioLanguage != "fr" || replacement.SubtitleMode != "auto")
            throw new InvalidOperationException("Rejected queued change did not roll back to the reloaded subtitle mode.");

        // Hold the lost PATCH's readback while a newer list GET publishes first.
        var reads = wire.LibraryReads;
        audio = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var readback = wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        replacement.AudioLanguage = "de";
        await UntilAsync(() => wire.LibraryWrites == writes + 3);
        wire.LibraryGate = null;
        audio.SetException(new HttpRequestException("Lost audio response"));
        await UntilAsync(() => wire.LibraryReads == reads + 1);
        var reload = wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = api.GetLibraryPlaybackPrefsAsync(api.CaptureIdentityContext());
        await UntilAsync(() => wire.LibraryReads == reads + 2);
        wire.LibraryReadGate = null;
        reload.SetResult(new(HttpStatusCode.OK) { Content = new StringContent(
            """{"items":[{"library_id":"71","audio_language":"fr","subtitle_mode":"always"}]}""") });
        var latest = new LibraryCardViewModel(new() { Id = 71 }, (await list).Preferences.Single(),
            api, true, (_, _) => { }, _ => saves++, _ => errors++);
        if (latest.SubtitleMode != "always") throw new InvalidOperationException("Reload ignored the newer subtitle mode.");
        readback.SetResult(new(HttpStatusCode.OK) { Content = new StringContent(
            """{"items":[{"library_id":"71","audio_language":"de","subtitle_mode":"auto"}]}""") });
        // Wait for the queue to drain before editing again: an early edit would itself invalidate the readback.
        var active = (System.Collections.IDictionary)typeof(LibraryCardViewModel)
            .GetField("ActiveEdits", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await UntilAsync(() => active.Count == 0);
        if (latest.AudioLanguage != "fr" || latest.SubtitleMode != "always" || !latest.HasCustomOverrides)
            throw new InvalidOperationException("Older readback overwrote the replacement card's preferences.");
        wire.FailLibraryWrite = true;
        latest.SubtitleMode = "off";
        await UntilAsync(() => errors == 3);
        if (latest.SubtitleMode != "always")
            throw new InvalidOperationException("Older readback overwrote the replacement card's rollback baseline.");
        Program.Log("PASS: library reload preserves queued edits and supersedes a delayed readback.");

        // Inverse ordering: the reload fails and waits for playback while the
        // lost PATCH's readback confirms the edit and retires the active queue.
        foreach (var (language, failRetry) in new[] { ("fr", false), ("de", true) })
        {
            reads = wire.LibraryReads;
            audio = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            readback = wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var original = vm.LibraryCards.Single();
            writes = wire.LibraryWrites;
            original.AudioLanguage = language;
            await UntilAsync(() => wire.LibraryWrites == writes + 1);
            wire.LibraryGate = null;
            audio.SetException(new HttpRequestException("Lost audio response"));
            await UntilAsync(() => wire.LibraryReads == reads + 1);

            var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reload = wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            reload.SetResult(new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
            var load = (Task)typeof(SettingsViewModel).GetMethod("LoadLibraryCardsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [CancellationToken.None, playback.Task])!;
            await UntilAsync(() => wire.LibraryReads == reads + 2);
            wire.LibraryReadGate = null;
            wire.LibraryResponse = $$"""{"items":[{"library_id":"71","audio_language":"{{language}}"}]}""";
            readback.SetResult(new(HttpStatusCode.OK) { Content = new StringContent(wire.LibraryResponse) });
            await UntilAsync(() => active.Count == 0);
            if (failRetry)
            {
                wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.LibraryReadGate.SetResult(new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
            }
            playback.SetResult();
            await load;
            wire.LibraryReadGate = null;
            var confirmed = vm.LibraryCards.Single();
            if (wire.LibraryReads != reads + 3 || ReferenceEquals(confirmed, original) ||
                confirmed.AudioLanguage != language || !confirmed.HasCustomOverrides)
                throw new InvalidOperationException("Failed reload discarded a confirmed library audio override.");

            wire.FailLibraryWrite = true;
            confirmed.AudioLanguage = "es";
            await UntilAsync(() => wire.LibraryWrites == writes + 2 && active.Count == 0);
            if (confirmed.AudioLanguage != language || !confirmed.HasCustomOverrides || wire.LibraryReads != reads + 3)
                throw new InvalidOperationException("Rejected audio edit lost the reconciled rollback baseline.");
        }
        Program.Log("PASS: confirmed library overrides survive both successful and failed reload retries.");

        // Navigate back with the previous page's lost PATCH still awaiting readback.
        var prior = vm.LibraryCards.Single();
        writes = wire.LibraryWrites;
        reads = wire.LibraryReads;
        audio = wire.LibraryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readback = wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        prior.AudioLanguage = "fr";
        await UntilAsync(() => wire.LibraryWrites == writes + 1);
        wire.LibraryGate = null;
        audio.SetException(new HttpRequestException("Lost audio response"));
        await UntilAsync(() => wire.LibraryReads == reads + 1);
        vm.LibraryCards.Clear();
        var profiles = wire.ProfileGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var settingsLoad = vm.LoadCommand.ExecuteAsync(null);
        await UntilAsync(() => wire.ProfileGate == null);
        readback.SetResult(new(HttpStatusCode.OK) { Content = new StringContent(
            """{"items":[{"library_id":"71","audio_language":"fr"}]}""") });
        await UntilAsync(() => active.Count == 0);
        wire.LibraryReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.LibraryReadGate.SetResult(new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
        profiles.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[{"id":"fixture"}]}""") });
        await settingsLoad;
        wire.LibraryReadGate = null;
        var restored = vm.LibraryCards.Single();
        if (wire.LibraryReads != reads + 2 || restored.AudioLanguage != "fr" || !restored.HasCustomOverrides)
            throw new InvalidOperationException("Reload lost the override confirmed during the profile request.");
        wire.FailLibraryWrite = true;
        restored.AudioLanguage = "es";
        await UntilAsync(() => wire.LibraryWrites == writes + 2 && active.Count == 0);
        if (restored.AudioLanguage != "fr" || !restored.HasCustomOverrides || wire.LibraryReads != reads + 2)
            throw new InvalidOperationException("Rejected edit lost the rollback baseline confirmed during the profile request.");
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal TaskCompletionSource<HttpResponseMessage>? PasswordGate;
        internal int PasswordWrites;
        internal int PolicyMinimum = 8;
        internal int ManifestRevision = 15;
        internal bool FailNextCapabilities;
        internal bool FailEffectivePlayback;
        internal readonly List<(HttpMethod Method, string Body)> DeviceBitrate = [];
        internal string? Spoken;
        internal readonly List<string> SpokenWrites = [];
        internal readonly List<(HttpMethod Method, string Body)> DeviceAudio = [];
        internal TaskCompletionSource<HttpResponseMessage>? ProfileGate;
        internal TaskCompletionSource<HttpResponseMessage>? LibraryGate;
        internal TaskCompletionSource<HttpResponseMessage>? LibraryReadGate;
        internal int LibraryReads;
        internal string LibraryResponse = """{"items":[]}""";
        internal bool FailLibraryWrite;
        internal int LibraryWrites;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; object body = new { items = Array.Empty<object>() };
            if (path == "/api/v2/settings/values/playback.max_bitrate_kbps" && request.RequestUri.Query.Contains("scope=profile_device") && request.RequestUri.Query.Contains("device_id=living-room"))
                DeviceBitrate.Add((request.Method, request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult() ?? ""));
            if (path == "/api/v2/settings/values/playback.audio_language")
            {
                var bodyText = request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult() ?? "";
                if (request.RequestUri.Query.Contains("scope=profile_device") && request.RequestUri.Query.Contains("device_id=living-room"))
                    DeviceAudio.Add((request.Method, bodyText));
                else if (request.Method == HttpMethod.Put) SpokenWrites.Add(bodyText);
            }
            if (path == "/api/v2/profiles" && ProfileGate is { } profiles)
            {
                ProfileGate = null;
                return profiles.Task.WaitAsync(ct);
            }
            if (path == "/api/v2/library-playback-prefs")
            {
                LibraryReads++;
                return LibraryReadGate?.Task.WaitAsync(ct) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(LibraryResponse) });
            }
            if (path == "/api/v2/library-playback-prefs/71")
            {
                LibraryWrites++;
                if (LibraryGate != null) return LibraryGate.Task.WaitAsync(ct);
                var status = FailLibraryWrite ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent;
                FailLibraryWrite = false;
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
            }
            if (path == "/api/v2/account/password" && PasswordGate is not null)
            { PasswordWrites++; return PasswordGate.Task.WaitAsync(ct); }

            if (path == "/api/v2/theme/branding") body = new { server_name = "Fixture Silo", login_subtitle = "Sign in with an existing account." };
            else if (path == "/api/v2/auth/password-policy")
                body = new { minimum_length = PolicyMinimum, maximum_bytes = 72, require_uppercase = PolicyMinimum > 8, require_special = PolicyMinimum > 8 };
            else if (path == "/api/v2/auth/signup") body = new { enabled = true };
            else if (path == "/api/v2/auth/providers") body = new { items = new[] { new { id = "local", display_name = "Password", mode = "credentials" } } };
            else if (path == "/api/v2/capabilities/password-reset") body = new { state = "available" };
            else if (path == "/api/v2/user/libraries") body = new { items = new[] { new { id = "71", name = "Drama", type = "movies" } } };
            else if (path == "/api/v2/settings/contract/capabilities" && FailNextCapabilities)
            {
                FailNextCapabilities = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
            }
            else if (path == "/api/v2/settings/contract/capabilities") body = new { api_version = 1, manifest_revision = ManifestRevision, supports_batched_effective = true, supports_idempotent_writes = true, supports_atomic_shortcuts = true, client_families = new[] { "desktop", "web" } };
            else if (path == "/api/v2/profiles" && FailEffectivePlayback)
                body = new { items = new[] { new { id = "fixture", language = "original" } } };
            else if (path == "/api/v2/settings/values/effective")
            {
                if (FailEffectivePlayback && request.RequestUri.Query.Contains(PlaybackAudioLanguage.Key))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
                using var stream = typeof(DeviceSettingDisplay).Assembly.GetManifestResourceStream("SiloPlayer.Core.Models.Settings.device-settings.json")!;
                using var document = JsonDocument.Parse(stream);
                var defaults = document.RootElement.EnumerateArray().ToDictionary(value => value.GetProperty("key").GetString()!, value => value.GetProperty("default_value").Clone());
                defaults[PlaybackAudioLanguage.Key] = JsonSerializer.SerializeToElement(Spoken);
                var keys = request.RequestUri.Query.TrimStart('?').Split('&').Where(value => value.StartsWith("keys=")).Select(value => Uri.UnescapeDataString(value[5..]));
                body = new { items = keys.Select(key => new { key, value = defaults.TryGetValue(key, out var value) ? value : JsonSerializer.SerializeToElement<object?>(null), source = "default" }).ToArray(), revision = ManifestRevision };
            }
            Program.Log("TRACE account fixture " + request.Method + " " + path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
        }
    }
}
