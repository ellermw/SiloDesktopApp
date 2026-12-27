using SiloPlayer.Core.Localization;
using SiloPlayer.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Automation;
using System.Runtime.CompilerServices;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class LoginPage : Page
{
    public LoginViewModel ViewModel { get; }
    private ServerEntry? _server;
    private CancellationTokenSource? _appearanceCancellation;
    private readonly ConditionalWeakTable<Button, IDisposable> _oauthProviderText = new();

    public LoginPage()
    {
        ViewModel = App.Services.GetRequiredService<LoginViewModel>();
        this.InitializeComponent();
        // Official #4287: Enter confirming an IME candidate must not submit the sign-in.
        ImeCompositionGuard.Attach(UsernameBox);
        AppLocalization.Register(this, () => { AppLocalization.ApplyDirection(this); ViewModel.RefreshLocalizedText(); RefreshDeviceAddress(); });
        ViewModel.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ViewModel.DeviceSession)) RefreshDeviceAddress(); };
        PasswordReveal.WrapInParent(PasswordBox, LoginPasswordGroup);
        SizeChanged += (_, e) =>
        {
            LoginLayout.Width = Math.Min(448, Math.Max(1, e.NewSize.Width - 48));
            LoginShell.MinHeight = e.NewSize.Height;
        };

        ViewModel.LoginSucceeded += OnLoginSucceeded;
    }

    private void RefreshDeviceAddress() => DeviceAddressText.Text = AppStrings.Get("web.auth.login.device.goToAndEnter",
        new Dictionary<string, object?> { ["url"] = ViewModel.DeviceSession?.VerificationUri ?? "" });

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var request = e.Parameter as LoginNavigationRequest;
        ViewModel.SetNavigationRequest(request);
        if ((request?.Server ?? e.Parameter as ServerEntry) is { } server)
        {
            _server = server;
            ViewModel.ServerUrl = server.Url;
            ViewModel.ServerName = server.Name;
        }
        // Password submission uses AuthService's configured API destination,
        // including returns from recovery/device pages without server metadata.
        var auth = App.Services.GetRequiredService<AuthService>();
        InvitationLink.Visibility = auth.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;
        ViewModel.ServerUrl = auth.ConfiguredServerUrl;
        ServerOriginText.Text = ServerOriginDisplay.Format(ViewModel.ServerUrl);
        ServerOriginText.Visibility = ServerOriginText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Surface the selected server's display name in the card header (web parity:
        // web uses the server branding name as the auth card title).
        if (!string.IsNullOrWhiteSpace(ViewModel.ServerName))
        {
            ServerNameTitle.Text = ViewModel.ServerName;
        }

        _appearanceCancellation?.Cancel();
        _appearanceCancellation?.Dispose();
        _appearanceCancellation = new CancellationTokenSource();
        var visit = _appearanceCancellation.Token;
        _ = RefreshSharedAppearanceAsync(visit);

        // Discovery can finish after the user has opened a sign-in link.
        await ViewModel.LoadAuthInfoCommand.ExecuteAsync(null);
        if (IsCurrentVisit(visit) && ViewModel.ShouldAutoRedirect)
            await StartOAuthAsync(ViewModel.OAuthProviders[0], visit);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _appearanceCancellation?.Cancel();
        _appearanceCancellation?.Dispose();
        _appearanceCancellation = null;
        ViewModel.CancelAuthFlows();
        base.OnNavigatedFrom(e);
    }

    private static async Task RefreshSharedAppearanceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await App.Services.GetRequiredService<SiloPlayer.Services.ThemeService>()
                .RefreshSharedAppearanceIfStaleAsync(cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch { /* Appearance must not prevent signing in. Cinema Dark remains available. */ }
    }

    private void OnLoginSucceeded()
    {
        var nav = App.Services.GetRequiredService<NavigationService>();
        if (App.Services.GetRequiredService<AuthService>().PasswordChangeRequired)
            nav.Navigate<ChoosePasswordPage>();
        else nav.Navigate<ProfileSelectPage>();
    }

    private void ForgotPassword_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().Navigate<PasswordRecoveryPage>();

    private void OpenSignInLink_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().Navigate<PasswordRecoveryPage>(new PasswordRecoveryPage.SignInLinkEntry());

    private void OpenInvitationLink_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.GetRequiredService<AuthService>().IsLoggedIn) return;
        App.Services.GetRequiredService<NavigationService>().Navigate<PasswordRecoveryPage>(new PasswordRecoveryPage.InvitationLinkEntry());
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        var nav = App.Services.GetRequiredService<NavigationService>();
        nav.Navigate<ServerSelectPage>();
    }

    private void CreateAccountButton_Click(object sender, RoutedEventArgs e)
    {
        var nav = App.Services.GetRequiredService<NavigationService>();
        nav.Navigate<SignupPage>(_server ?? new ServerEntry
        {
            Url = ViewModel.ServerUrl,
            Name = ViewModel.ServerName,
        });
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        ViewModel.Password = PasswordBox.Password;
    }

    private void InputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The password box has no composition events; only the username TextBox can compose.
        if (sender is TextBox box && ImeCompositionGuard.Attach(box).ShouldIgnore(e)) return;
        if (e.Key == Windows.System.VirtualKey.Enter && ViewModel.LoginCommand.CanExecute(null))
        {
            // Sync password from PasswordBox since PasswordBox two-way binding needs explicit sync
            ViewModel.Password = PasswordBox.Password;
            ViewModel.LoginCommand.Execute(null);
        }
    }

    private void AuthProviderButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (!_oauthProviderText.TryGetValue(button, out _))
            _oauthProviderText.Add(button, AppLocalization.Register(button, () => RefreshAuthProviderText(button)));
        else
            RefreshAuthProviderText(button);
    }

    private static void RefreshAuthProviderText(Button button)
    {
        if (button.Tag is not AuthProvider provider || button.Content is not Grid content) return;
        var label = content.Children.OfType<TextBlock>().Single();
        var text = AppStrings.Get("signIn.withProvider", new Dictionary<string, object?> { ["provider"] = provider.DisplayName },
            fallback: "Sign in with " + provider.DisplayName);
        label.Text = text;
        AutomationProperties.SetName(button, text);
    }

    private async void AuthProviderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AuthProvider provider || provider.InstallationId <= 0)
            return;

        if (!ViewModel.CanStartAuthentication || _appearanceCancellation is not { } visit) return;
        await StartOAuthAsync(provider, visit.Token);
    }

    private async void NetworkProviderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AuthProvider provider })
            await ViewModel.BeginNetworkSignInAsync(provider, _appearanceCancellation?.Token ?? CancellationToken.None);
    }

    private bool IsCurrentVisit(CancellationToken visit) => !visit.IsCancellationRequested &&
        _appearanceCancellation?.Token == visit && ReferenceEquals(Frame?.Content, this);

    private async Task StartOAuthAsync(AuthProvider provider, CancellationToken visit)
    {
        try
        {
            var authorizeUri = await ViewModel.BeginOAuthAsync(provider, visit);
            if (!IsCurrentVisit(visit)) return;
            if (!await Windows.System.Launcher.LaunchUriAsync(authorizeUri))
                throw new InvalidOperationException("The sign-in browser could not be opened.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsCurrentVisit(visit)) return;
            ViewModel.CancelOAuth();
            ViewModel.ErrorMessage = $"Couldn't start OAuth sign-in: {ex.Message}";
        }
    }

    private void CancelOAuth_Click(object sender, RoutedEventArgs e) => ViewModel.CancelOAuth();

    private async void RetryRestore_Click(object sender, RoutedEventArgs e)
    {
        var request = ViewModel.NavigationRequest;
        if (ViewModel.IsLoading || request?.RetryRestoreAsync is not { } retry) return;
        var cancellation = _appearanceCancellation?.Token ?? CancellationToken.None;
        bool Current() => !cancellation.IsCancellationRequested && ReferenceEquals(request, ViewModel.NavigationRequest);
        ViewModel.IsLoading = true;
        try { await retry(cancellation); }
        catch (OperationCanceledException) { }
        catch (SiloPlayer.Core.Api.ApiException ex) when (ex.StatusCode == 401)
        {
            if (!Current()) return;
            ViewModel.SetNavigationRequest(request with { SessionRestoreUnavailable = false, SessionEnded = true });
            ViewModel.ErrorMessage = "Your sign-in has expired. Sign in again.";
        }
        catch (SiloPlayer.Core.Api.ApiException ex)
        { if (Current()) ViewModel.SetNavigationRequest(request with { SessionRestoreErrorCode = ex.ErrorCode }); }
        catch (HttpRequestException) { /* The existing unavailable banner remains retryable. */ }
        finally { if (!cancellation.IsCancellationRequested) ViewModel.IsLoading = false; }
    }

    private async void StartDeviceLoginButton_Click(object sender, RoutedEventArgs e)
        => await ViewModel.StartDeviceLoginAsync();

    private void RestartDeviceLoginButton_Click(object sender, RoutedEventArgs e)
        => ViewModel.CancelDeviceLogin(clearSession: true);


}
