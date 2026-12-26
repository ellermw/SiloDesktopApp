using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// The sign-in card's way into an emailed invitation: the pasted link is checked against the selected server and opens
/// the invitation page. The official WebUI reaches that page by its own address (/invite#token).
/// </summary>
internal static class InviteLinkEntryNativeFixture
{
    private const string Server = "https://invite-link-fixture.invalid";
    private static readonly int[] Widths = [1440, 460];

    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Server);
        var api = new AuthApi(client); using var auth = new AuthService(client, api);
        var settingsApi = new SettingsApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "invite-link-settings"));
        var navigation = new NavigationService { CurrentPerson = () => (auth.IsLoggedIn, auth.SelectedProfileId) };
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(api).AddSingleton(settingsApi)
            .AddSingleton(new LoginViewModel(auth, api, settingsApi, client)).AddTransient<InviteClaimViewModel>()
            .AddSingleton(new CatalogApi(client)).AddTransient<ProfileSelectViewModel>()
            .AddSingleton(settings).AddSingleton(navigation).AddSingleton(new ThemeService(settings, settingsApi)).BuildServiceProvider();
        field.SetValue(null, services);
        var frame = new Frame { Width = Widths[0], Height = 900, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        parent.Children.Add(frame);
        try
        {
            navigation.Frame = frame;
            navigation.Navigate<LoginPage>();
            await Until(() => frame.Content is LoginPage { IsLoaded: true } page && All<HyperlinkButton>(page).Any(link => Equals(link.Content, "Open invitation link") && link.ActualWidth > 0 && link.IsEnabled));
            var login = (LoginPage)frame.Content;
            var signInLink = All<HyperlinkButton>(login).Single(link => Equals(link.Content, "Open sign-in link"));
            var invitationLink = All<HyperlinkButton>(login).Single(link => Equals(link.Content, "Open invitation link"));
            foreach (var width in Widths)
            {
                frame.Width = width; await Task.Delay(200); frame.UpdateLayout();
                var card = (FrameworkElement)login.FindName("LoginCard");
                var first = signInLink.TransformToVisual(card).TransformPoint(new(0, 0));
                var second = invitationLink.TransformToVisual(card).TransformPoint(new(0, 0));
                Check(Math.Abs(first.Y - second.Y) < 1 && second.X >= first.X + signInLink.ActualWidth + 8 && first.X >= 0 &&
                    second.X + invitationLink.ActualWidth <= card.ActualWidth + 1, $"The two link entries are not side by side inside the card at {width}.");
                await CaptureAsync(frame, $"invite-link-login-{width}.png");
            }
            Program.Log("PASS: the sign-in card offers the invitation link beside the sign-in link.");

            frame.Width = 320;
            foreach (var scale in new[] { 1.0, 1.25 })
            {
                signInLink.FontSize *= scale;
                invitationLink.FontSize *= scale;
                await Task.Delay(200); frame.UpdateLayout();
                var card = (Border)login.FindName("LoginCard");
                var first = signInLink.TransformToVisual(card).TransformPoint(new(0, 0));
                var second = invitationLink.TransformToVisual(card).TransformPoint(new(0, 0));
                Check(second.Y >= first.Y + signInLink.ActualHeight + 4, $"The links did not wrap at 320px, scale {scale}.");
                foreach (var link in new[] { signInLink, invitationLink })
                {
                    var left = link.TransformToVisual(card).TransformPoint(new(0, 0)).X;
                    Check(left >= card.Padding.Left - 1 && left + link.ActualWidth <= card.ActualWidth - card.Padding.Right + 1 &&
                        All<TextBlock>(link).Any(text => Equals(text.Text, link.Content) && text.ActualWidth > 0 && !text.IsTextTrimmed),
                        $"A link caption is clipped at 320px, scale {scale}.");
                }
            }
            frame.Width = Widths[^1];
            Click(invitationLink);
            await Until(() => frame.Content is PasswordRecoveryPage { IsLoaded: true });
            var entry = (PasswordRecoveryPage)frame.Content;
            T Field<T>(string name) => (T)typeof(PasswordRecoveryPage).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry)!;
            var input = Field<TextBox>("_invitationInput");
            var open = Field<Button>("_openInvitation");
            await Until(() => input.ActualWidth > 0);
            Check(Field<Button>("_openSignInLink").ActualWidth == 0 && Field<Button>("_request").ActualWidth == 0 &&
                Field<Button>("_signIn").ActualWidth > 0, "The invitation entry shows another form's controls or no way back.");
            Check(open.TransformToVisual(entry).TransformPoint(new(0, 0)).Y > input.TransformToVisual(entry).TransformPoint(new(0, 0)).Y &&
                Field<Button>("_signIn").TransformToVisual(entry).TransformPoint(new(0, 0)).Y > open.TransformToVisual(entry).TransformPoint(new(0, 0)).Y,
                "The way back is not below the link box and its button.");

            var status = Field<TextBlock>("_status");
            foreach (var foreign in new[] { "https://another-server.invalid/invite#fixture-token",
                                            "silo://invite?server=https%3A%2F%2Fanother-server.invalid&token=fixture-token" })
            {
                input.Text = foreign;
                Click(open);
                await Task.Delay(150);
                Check(status.Visibility == Visibility.Visible && status.Text.StartsWith("This invitation could not be opened for the selected server.", StringComparison.Ordinal) &&
                    ReferenceEquals(frame.Content, entry) && client.BaseUrl == Server && wire.Lookups == 0, "A link of another server was not refused in place.");
            }
            foreach (var width in Widths)
            {
                frame.Width = width; await Task.Delay(200); frame.UpdateLayout();
                await CaptureAsync(frame, $"invite-link-refused-{width}.png");
            }
            Program.Log("PASS: a link of another server is refused without a request.");

            input.Text = "  " + Server + "/invite#fixture-token  ";
            Click(open);
            await Until(() => frame.Content is InviteClaimPage { IsLoaded: true } claim && wire.Lookups == 1 && !claim.ViewModel.IsLoading && claim.ViewModel.Invitation != null);
            Check(input.Text.Length == 0, "The pasted token stayed in the box after leaving.");
            Program.Log("PASS: the selected server's link opens the invitation page with its token.");

            wire.OAuthOnly = true;
            var retries = 0;
            var request = new LoginNavigationRequest(new() { Url = Server, Name = "Fixture Silo" }, SessionRestoreUnavailable: true,
                RetryRestoreAsync: _ => { ++retries; return Task.FromResult(false); });
            navigation.Navigate<LoginPage>(request);
            await Until(() => frame.Content is LoginPage { IsLoaded: true, ViewModel.ProvidersReady: true });
            Click((HyperlinkButton)((LoginPage)frame.Content).FindName("InvitationLink"));
            await Until(() => frame.Content is PasswordRecoveryPage { IsLoaded: true });
            entry = (PasswordRecoveryPage)frame.Content;
            Click(Field<Button>("_signIn"));
            await Until(() => frame.Content is LoginPage { IsLoaded: true, ViewModel.ProvidersReady: true });
            login = (LoginPage)frame.Content;
            Check(ReferenceEquals(login.ViewModel.NavigationRequest, request) && login.ViewModel.SessionRestoreUnavailable &&
                login.ViewModel.OAuthProviders.Count == 1 && !login.ViewModel.ShowPasswordForm && !login.ViewModel.ShouldAutoRedirect && wire.OAuthStarts == 0,
                "Cancelling invitation entry lost the saved-session request or started OAuth.");
            var retry = (Button)login.FindName("RetryRestoreButton");
            Check(retry.ActualWidth > 0 && retry.IsEnabled, "The saved-session retry button is not available.");
            Click(retry);
            await Until(() => retries == 1);
            Program.Log("PASS: invitation cancellation preserves saved-session retry on an OAuth-only server.");

            wire.OAuthOnly = false;
            auth.SetCurrentUser(new() { Id = "fixture-user", Username = "fixture" });
            // Forward can still reach the cancelled entry if a session starts while login is visible.
            navigation.GoForwardImmediately();
            await Until(() => frame.Content is PasswordRecoveryPage { IsLoaded: true });
            entry = (PasswordRecoveryPage)frame.Content;
            Check(Field<Button>("_signOut").Visibility == Visibility.Collapsed && Field<StackPanel>("_invitationEntry").Visibility == Visibility.Collapsed &&
                Field<Button>("_signIn").ActualWidth > 0, "A signed-in invitation exposed password reset or another invitation form.");
            Click(Field<Button>("_signIn"));
            await Until(() => frame.Content is ProfileSelectPage { IsLoaded: true });
            navigation.GoBack();
            await Until(() => frame.Content is LoginPage { IsLoaded: true });
            Check(((HyperlinkButton)((LoginPage)frame.Content).FindName("InvitationLink")).Visibility == Visibility.Collapsed &&
                auth.CurrentUser?.Id == "fixture-user" && auth.SelectedProfileId == null, "Back from the picker exposed invitation entry while signed in.");
            Program.Log("PASS: revisiting login before choosing a profile hides invitation entry.");
        }
        finally
        {
            navigation.Frame = null;
            parent.Children.Remove(frame);
            field.SetValue(null, previous);
        }
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, "The fixture was not laid out for capture.");
        var pixels = await bitmap.GetPixelsAsync();
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Click(HyperlinkButton link) => ((IInvokeProvider)new HyperlinkButtonAutomationPeer(link).GetPattern(PatternInterface.Invoke)).Invoke();
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> condition)
    {
        var limit = DateTime.UtcNow.AddSeconds(8);
        while (!condition()) { if (DateTime.UtcNow > limit) throw new TimeoutException("The invitation link entry did not reach the expected state."); await Task.Delay(20); }
    }
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T own) yield return own;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            foreach (var child in All<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal int Lookups;
        internal bool OAuthOnly;
        internal int OAuthStarts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/system/identity") ++OAuthStarts;
            if (path == "/api/v2/auth/providers" && OAuthOnly)
                return Reply(new { items = new[] { new { id = "fixture", display_name = "Fixture", mode = "oauth", installation_id = 1 } }, password_login = false });
            if (path == "/api/v2/auth/providers") return Reply(new { items = Array.Empty<object>(), password_login = true });
            if (path == "/api/v2/theme/branding") return Reply(new { server_name = "Fixture Silo" });
            if (path == "/api/v2/auth/signup") return Reply(new { enabled = false });
            if (path == "/api/v2/auth/password-policy") return Reply(new { minimum_length = 8, maximum_bytes = 72 });
            if (path == "/api/v2/invitations/capabilities") return Reply(new { state = "available", token_in_body = true });
            if (path == "/api/v2/invitations/lookup")
            {
                ++Lookups;
                return Reply(new { server_name = "Fixture Silo", inviter_name = "Laura", email = "invited@example.invalid", password_join = true, acceptance_available = true });
            }
            return Reply(new { items = Array.Empty<object>() });
        }

        private static Task<HttpResponseMessage> Reply(object value)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") });
    }
}
