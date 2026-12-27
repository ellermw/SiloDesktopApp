using SiloPlayer.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Views;

public sealed partial class PasswordRecoveryPage : Page
{
    public sealed record RecoveryNavigation(string Link, long SessionGeneration);
    internal sealed record SignInLinkEntry;
    internal sealed record InvitationLinkEntry;
    private readonly AuthService _auth = App.Services.GetRequiredService<AuthService>();
    private readonly PasswordRecovery _flow;
    private readonly NewPasswordField _passwordField;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBox _login = new();
    // Link state also receives the selected-server activation parameter.
    private readonly TextBox _link = new();
    private readonly PasswordBox _password = new();
    private readonly PasswordBox _confirmation = new();
    private readonly TextBlock _status = Copy("");
    private readonly TextBlock _description = Copy("");
    private readonly TextBlock _eyebrow = Copy("");
    private readonly TextBlock _title = new() { Text = "Reset password", FontSize = 30, FontWeight = FontWeights.ExtraBold,
        CharacterSpacing = -40, TextWrapping = TextWrapping.Wrap, LineHeight = 36, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
    private readonly Button _request = Action("Send reset link", "web.auth.forgotPassword.send");
    private readonly Button _lookup = Action("Reload link", "web.auth.passwordReset.reloadLink");
    private readonly Button _save = Action("Save password", "web.auth.passwordRules.savePassword");
    private readonly Button _retryAvailability = Action("Try again", "common.tryAgain");
    private readonly Button _signOut = Action("Sign out", "common.signOut");
    private readonly Button _signIn = Action("Back to sign in", "web.auth.forgotPassword.backToSignIn");
    private readonly StackPanel _requestForm = new() { Spacing = 16 };
    private readonly StackPanel _resetForm = new() { Spacing = 16 };
    private readonly StackPanel _content = new() { Spacing = 16 };
    private readonly StackPanel _hint = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ProgressRing _loading = new() { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private bool _busy;
    private bool _requestAvailable;
    private string _state = "loading";
    private bool _signInLink;
    private bool _allowRecoveryDeparture;
    private ContentDialog? _departureDialog;
    private readonly Button _redeem = Action("Continue", "web.ui.continue");
    private readonly Button _showCode = Action("Show the code for the Silo app", "web.settings.openInSilo.action");
    private readonly TextBox _signInLinkInput = new() { Header = "Sign-in link", PlaceholderText = "Paste the link from your administrator" };
    private readonly Button _openSignInLink = Action("Open sign-in link", "web.auth.signInLink.title");
    private readonly StackPanel _signInLinkEntry = new() { Spacing = 8 };
    // A person invited by link has no address bar to open it in, so it is pasted here.
    private readonly TextBox _invitationInput = new();
    private readonly Button _openInvitation = new() { Height = 36, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(12, 4, 12, 4), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
    private readonly StackPanel _invitationEntry = new() { Spacing = 8 };
    private SiloPlayer.Core.Models.Auth.AppSetupCode? _appCode;
    private DateTimeOffset _codeExpiresAt;

    public PasswordRecoveryPage()
    {
        InitializeComponent();
        FontFamily = (FontFamily)Application.Current.Resources["ThemeFontFamily"];
        _flow = new(_auth, App.Services.GetRequiredService<SiloApiClient>());
        var form = new StackPanel { Spacing = 24 };
        var header = new StackPanel { Spacing = 8 };
        _eyebrow.FontFamily = new FontFamily("Cascadia Mono"); _eyebrow.FontSize = 11;
        _eyebrow.FontWeight = FontWeights.SemiBold; _eyebrow.CharacterSpacing = 100; _eyebrow.LineHeight = 16.5;
        _eyebrow.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        _eyebrow.Visibility = Visibility.Collapsed;
        _description.LineHeight = 24; _description.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        _description.Margin = new Thickness(0, 8, 0, 0);
        header.Children.Add(_eyebrow); header.Children.Add(_title); header.Children.Add(_description);
        form.Children.Add(header);
        _login.Style = (Style)Application.Current.Resources["DarkTextBoxStyle"];
        _login.Height = _login.MinHeight = 36; _login.CornerRadius = new CornerRadius(8);
        _requestForm.Children.Add(Field("Username or email", "web.auth.forgotPassword.loginLabel", _login)); _requestForm.Children.Add(_request);
        foreach (var input in new[] { _password, _confirmation })
        { input.Style = (Style)Application.Current.Resources["DarkPasswordBoxStyle"]; input.Height = input.MinHeight = 36; input.CornerRadius = new CornerRadius(8); }
        var passwordGroup = Field("New password", "web.auth.passwordRules.newPassword", PasswordReveal.Wrap(_password));
        _passwordField = new(passwordGroup, _password);
        _passwordField.ShowPolicy(_flow.Policy);
        _confirmation.PasswordChanged += (_, _) => _passwordField.ShowError(null);
        _resetForm.Children.Add(passwordGroup);
        _resetForm.Children.Add(Field("Confirm new password", "web.auth.passwordRules.confirmNewPassword", PasswordReveal.Wrap(_confirmation))); _resetForm.Children.Add(_save);
        var hintLink = new HyperlinkButton { Content = new TextBlock { Text = "Sign in", FontSize = 14,
            TextDecorations = Windows.UI.Text.TextDecorations.Underline, Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"] },
            Padding = new Thickness(0), MinHeight = 20, MinWidth = 0 };
        Localized.SetText((TextBlock)hintLink.Content, "web.auth.card.rememberedIt");
        hintLink.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<LoginPage>(); _hint.Children.Add(hintLink);
        _content.Children.Add(_status); _content.Children.Add(_lookup); _content.Children.Add(_requestForm); _content.Children.Add(_resetForm);
        _content.Children.Add(_retryAvailability); _content.Children.Add(_signOut); _content.Children.Add(_signIn); _content.Children.Add(_hint);
        _content.Children.Insert(1, _redeem);
        _content.Children.Insert(2, _showCode);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_redeem, "RedeemSignInLink");
        _redeem.Click += async (_, _) => await RedeemSignInLinkAsync();
        _showCode.Click += async (_, _) => await ShowRecoveryAppCodeAsync();
        _signInLinkEntry.Children.Add(_signInLinkInput);
        _signInLinkEntry.Children.Add(_openSignInLink);
        _content.Children.Add(_signInLinkEntry);
        _openSignInLink.Click += (_, _) =>
        {
            if (!PasswordRecovery.TryParseSignInLink(_signInLinkInput.Text, App.Services.GetRequiredService<SiloApiClient>().BaseUrl, out _))
            {
                Error(() => "Paste a sign-in link from the selected server.");
                return;
            }
            _link.Text = _signInLinkInput.Text.Trim();
            _signInLinkInput.Text = "";
            _signInLink = true;
            RenderSignInLinkPrompt();
        };
        _invitationInput.Header = AppStrings.Get("native.auth.invite.linkLabel", fallback: "Invitation link");
        _invitationInput.PlaceholderText = AppStrings.Get("native.auth.invite.linkPlaceholder", fallback: "Paste your invitation link");
        _invitationInput.Style = (Style)Application.Current.Resources["DarkTextBoxStyle"];
        _invitationInput.CornerRadius = new CornerRadius(8);
        _openInvitation.Content = InvitationEntryTitle();
        _invitationEntry.Children.Add(_invitationInput);
        _invitationEntry.Children.Add(_openInvitation);
        // The box and its action come first; the way back stays under them.
        _content.Children.Insert(_content.Children.IndexOf(_signIn), _invitationEntry);
        _openInvitation.Click += (_, _) => OpenInvitationLink();
        form.Children.Add(_content);
        _request.Click += async (_, _) => await RequestAsync();
        _lookup.Click += async (_, _) => await LookupAsync();
        _save.Click += async (_, _) => await SaveAsync();
        _retryAvailability.Click += async (_, _) => await AvailabilityAsync();
        _signIn.Click += (_, _) => BackToSignIn();
        _signOut.Click += async (_, _) =>
        {
            if (_busy) return;
            var link = _link.Text;
            await _auth.LogoutAsync();
            App.Services.GetRequiredService<NavigationService>().Navigate<PasswordRecoveryPage>(new RecoveryNavigation(link, _auth.SessionGeneration));
        };
        _password.Loaded += (_, _) => { if (_state == "reset") _password.Focus(FocusState.Programmatic); };
        _login.Loaded += (_, _) => { if (_state == "request") _login.Focus(FocusState.Programmatic); };
        Content = AuthFormLayout.Create(form, showBrand: false, maxWidth: 384, contentInset: 24, radius: 12, verticalPadding: 24, borderThickness: 0);
        ((Grid)Content).Children.Add(_loading);
        AppLocalization.Register(this, RefreshRecoveryLanguage);
        Render("loading", () => AppStrings.Get("web.auth.passwordRules.resetPasswordTitle", fallback: "Reset password"), () => "");
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is InvitationLinkEntry)
        {
            if (_auth.IsLoggedIn) ShowSignedInInvitation();
            else
            {
                Render("invitation-link-entry", InvitationEntryTitle, () => ServerOriginDisplay.Format(_auth.ConfiguredServerUrl));
                _invitationInput.Focus(FocusState.Programmatic);
            }
            return;
        }
        var link = e.Parameter switch { string value => value, RecoveryNavigation value => value.Link, _ => null };
        if (!string.IsNullOrWhiteSpace(link)) _link.Text = link;
        _signInLink = AccountLinkToken.LooksLikeLink(link, AccountLinkToken.SignInPage);
        if (_auth.IsLoggedIn)
        {
            Render("signed-in", () => AppStrings.Get("web.auth.passwordRules.resetPasswordTitle", fallback: "Reset password"), () => "");
            var username = _auth.CurrentUser?.Username ?? "";
            SetRecoveryStatus(() => AppStrings.Get("web.auth.passwordReset.signedIn", new Dictionary<string, object?> { ["username"] = username }, $"You're signed in as {username}. Sign out to use this reset link."));
            _status.Visibility = Visibility.Visible;
            return;
        }
        if (e.Parameter is SignInLinkEntry)
        {
            Render("sign-in-link-entry", () => AppStrings.Get("web.auth.signInLink.title", fallback: "Sign-in link"),
                () => ServerOriginDisplay.Format(_auth.ConfiguredServerUrl));
            _signInLinkInput.Focus(FocusState.Programmatic);
        }
        else if (_signInLink) RenderSignInLinkPrompt();
        else if (!string.IsNullOrWhiteSpace(_link.Text)) await LookupAsync();
        else await AvailabilityAsync();
    }

    private void Render(string state, Func<string> title, Func<string> description, string? server = null)
    {
        _state = state;
        if (_resetForm.Children.FirstOrDefault() is Controls.AppDeviceReturnNotice)
            _resetForm.Children.RemoveAt(0);
        if (Content is Grid shell) shell.Children.OfType<ScrollViewer>().Single().Visibility = state == "loading" ? Visibility.Collapsed : Visibility.Visible;
        _loading.IsActive = state == "loading"; _loading.Visibility = state == "loading" ? Visibility.Visible : Visibility.Collapsed;
        _localizedTitle = title; _localizedDescription = description; _localizedStatus = null;
        _title.Text = title(); _description.Text = description();
        _description.Visibility = _description.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _eyebrow.Text = server?.ToUpperInvariant() ?? ""; _eyebrow.Visibility = string.IsNullOrEmpty(server) ? Visibility.Collapsed : Visibility.Visible;
        _status.Text = ""; _status.Visibility = Visibility.Collapsed; _status.Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"];
        _requestForm.Visibility = state == "request" ? Visibility.Visible : Visibility.Collapsed;
        _resetForm.Visibility = _save.Visibility = _password.Visibility = _confirmation.Visibility = state == "reset" ? Visibility.Visible : Visibility.Collapsed;
        _login.Visibility = _request.Visibility = state == "request" ? Visibility.Visible : Visibility.Collapsed;
        _redeem.Visibility = state == "sign-in-link" ? Visibility.Visible : Visibility.Collapsed;
        _showCode.Visibility = _appCode != null && (state is "reset" or "app-code") ? Visibility.Visible : Visibility.Collapsed;
        _signInLinkEntry.Visibility = state is "sign-in-link-entry" or "request" or "unavailable" or "availability-failed" ? Visibility.Visible : Visibility.Collapsed;
        _invitationEntry.Visibility = state == "invitation-link-entry" ? Visibility.Visible : Visibility.Collapsed;
        _lookup.Visibility = state == "lookup-failed" || state == "reset" && _flow.NeedsReload ? Visibility.Visible : Visibility.Collapsed;
        _retryAvailability.Visibility = state == "availability-failed" ? Visibility.Visible : Visibility.Collapsed;
        _signOut.Visibility = state == "signed-in" ? Visibility.Visible : Visibility.Collapsed;
        _signIn.Visibility = (state is "sign-in-link-entry" or "invitation-link-entry" or "sent" or "completed") || state == "link-unavailable" && _requestAvailable ? Visibility.Visible : Visibility.Collapsed;
        Localized.SetContent(_signIn, state == "completed" ? "web.auth.signIn" : state == "link-unavailable" ? "web.auth.passwordReset.requestNewLink" : "web.auth.forgotPassword.backToSignIn");
        _hint.Visibility = state is "request" or "reset" or "availability-failed" or "unavailable" or "lookup-failed" or "link-unavailable" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task AvailabilityAsync()
    {
        if (_busy) return;
        _busy = true; Render("loading", () => AppStrings.Get("web.auth.passwordRules.resetPasswordTitle", fallback: "Reset password"), () => "");
        try
        {
            _requestAvailable = await _flow.CanRequestAsync(_lifetime.Token);
            var branding = await App.Services.GetRequiredService<SettingsApi>().GetServerBrandingAsync(_lifetime.Token);
            Render(_requestAvailable ? "request" : "unavailable", () => AppStrings.Get("web.auth.passwordRules.resetPasswordTitle", fallback: "Reset password"), () => _requestAvailable
                ? AppStrings.Get("web.auth.forgotPassword.description", fallback: "Enter your username or email. If it matches an account, we'll email that account a link to choose a new password.")
                : AppStrings.Get("web.auth.forgotPassword.unavailable", fallback: "This server doesn't offer password resets from the sign-in page. Ask your admin to reset your password."), branding.ServerName);
            if (_requestAvailable) _login.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) { }
        catch { if (!_lifetime.IsCancellationRequested) Render("availability-failed", () => AppStrings.Get("web.auth.passwordRules.resetPasswordTitle", fallback: "Reset password"), () => AppStrings.Get("web.auth.forgotPassword.unreachable", fallback: "The server could not be reached. Try again.")); }
        finally { _busy = false; }
    }

    private async Task RequestAsync()
    {
        if (_busy || !_requestAvailable || string.IsNullOrWhiteSpace(_login.Text)) return;
        _busy = true; _request.IsEnabled = _login.IsEnabled = false; Localized.SetContent(_request, "web.auth.forgotPassword.sending"); ClearError();
        try
        {
            var login = _login.Text.Trim(); await _flow.RequestAsync(login, _lifetime.Token);
            var server = _eyebrow.Text; Render("sent", () => AppStrings.Get("web.auth.forgotPassword.checkEmailTitle", fallback: "Check your email"), () => "", server);
            SetRecoveryStatus(() => AppStrings.Get("web.auth.forgotPassword.sent", new Dictionary<string, object?> { ["login"] = login }, $"If {login} matches an account with an email address, we sent that address a link to choose a new password.") + "\n\n" + AppStrings.Get("web.auth.forgotPassword.spamHint"));
            _status.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (ApiException ex) when (ex.StatusCode == 409)
        { _requestAvailable = false; Render("unavailable", () => AppStrings.Get("web.auth.passwordRules.resetPasswordTitle", fallback: "Reset password"), () => AppStrings.Get("web.auth.forgotPassword.unavailable", fallback: "This server doesn't offer password resets from the sign-in page. Ask your admin to reset your password."), _eyebrow.Text); }
        catch (ApiException ex) when (ex.StatusCode == 429) { Error(() => AppStrings.Get("web.auth.forgotPassword.rateLimited", fallback: "Too many requests from this network. Wait a minute, then try again.")); }
        catch { Error(() => AppStrings.Get("web.auth.forgotPassword.sendFailed", fallback: "Could not send the request. Try again.")); }
        finally { _busy = false; _request.IsEnabled = _login.IsEnabled = true; Localized.SetContent(_request, "web.auth.forgotPassword.send"); }
    }

    private async Task LookupAsync()
    {
        if (_busy) return;
        _busy = true; _lookup.IsEnabled = false;
        try
        {
            var result = await _flow.LookupAsync(_link.Text, _lifetime.Token);
            await RefreshPasswordPolicyAsync();
            var expires = DateTimeOffset.Parse(result.ExpiresAt).ToLocalTime();
            var client = App.Services.GetRequiredService<SiloApiClient>();
            var owner = client.CaptureContext();
            Render("reset", () => AppStrings.Get("web.auth.passwordRules.chooseNewPassword", fallback: "Choose a new password"), () => AppStrings.Get("web.auth.passwordReset.description", new Dictionary<string, object?> { ["username"] = result.Username, ["expires"] = DateTimeDisplay.FormatDateTime(expires, seconds: true) }, $"For {result.Username}. The link expires {DateTimeDisplay.FormatDateTime(expires, seconds: true)}. Saving signs this account out on every device."), result.ServerName);
            // A signed-out recovery session cannot open account management.
            _resetForm.Children.Insert(0, new Controls.AppDeviceReturnNotice(
                ct => AppDeviceReturn.AvailableAsync(client, owner.BaseUrl, ct),
                () => !_lifetime.IsCancellationRequested && !_auth.IsLoggedIn && client.IsCurrentContext(owner), null));
            _password.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) { }
        catch (ApiException ex) when (ex.StatusCode == 404) { await LinkUnavailableAsync(); }
        catch { if (!_lifetime.IsCancellationRequested) Render("lookup-failed", () => AppStrings.Get("web.auth.passwordReset.loadFailedTitle", fallback: "Could not load link"), () => AppStrings.Get("web.auth.passwordReset.loadFailed", fallback: "The server could not confirm this link. Try loading it again.")); }
        finally { _busy = false; _lookup.IsEnabled = true; _save.IsEnabled = !_flow.NeedsReload; }
    }

    private async Task RefreshPasswordPolicyAsync()
    {
        await _flow.RefreshPolicyAsync(_lifetime.Token);
        _passwordField.ShowPolicy(_flow.Policy);
    }

    private async Task SaveAsync()
    {
        if (_busy || _flow.NeedsReload) return;
        _passwordField.ShowError(null);
        ClearError();
        if (NewPassword.Problem(_password.Password, _confirmation.Password, _flow.Policy) is { } validation)
        {
            _passwordField.ShowError(validation);
            _password.Focus(FocusState.Programmatic);
            return;
        }
        _busy = true; _save.IsEnabled = _password.IsEnabled = _confirmation.IsEnabled = false; Localized.SetContent(_save, "web.ui.saving");
        try
        {
            if (_signInLink)
            {
                await _flow.SetSignInLinkPasswordAsync(_password.Password, _confirmation.Password, _lifetime.Token);
                _appCode = null;
                _password.Password = _confirmation.Password = "";
                Render("completed", () => AppStrings.Get("web.auth.passwordRules.passwordChanged", fallback: "Password changed"),
                    () => AppStrings.Get("web.auth.signInLink.passwordSet") + "\n\n" +
                        AppStrings.Get("web.auth.signInLink.passwordSetLostDevices"));
                return;
            }
            var result = await _flow.CompleteAsync(_link.Text, _password.Password, _confirmation.Password, _lifetime.Token);
            _password.Password = _confirmation.Password = "";
            if (result.LoginStatus == "signed_in")
            {
                var nav = App.Services.GetRequiredService<NavigationService>();
                if (_auth.PasswordChangeRequired) nav.Navigate<ChoosePasswordPage>(); else nav.Navigate<ProfileSelectPage>();
            }
            else { Render("completed", () => AppStrings.Get("web.auth.passwordRules.passwordChanged", fallback: "Password changed"), () => ""); SetRecoveryStatus(() => AppStrings.Get("web.auth.passwordReset.signInAs", new Dictionary<string, object?> { ["username"] = result.Username }, $"Sign in as {result.Username} with your new password.")); _status.Visibility = Visibility.Visible; }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || !_signInLink) { }
        catch (ApiException ex) when (_signInLink && ex.StatusCode == 404) { SignInLinkUnavailable(); }
        catch (ApiException ex) when (ex.StatusCode == 404) { await LinkUnavailableAsync(); }
        catch (ApiException ex) when (_signInLink && NewPassword.FieldProblem(ex, "body.new_password") is { } issue)
        {
            _passwordField.ShowError(issue);
            try { await RefreshPasswordPolicyAsync(); }
            catch (OperationCanceledException) { }
        }
        catch (ApiException ex) when (NewPassword.FieldProblem(ex, "body.password") is not null)
        {
            if (_lifetime.IsCancellationRequested) return;
            _passwordField.ShowError(NewPassword.FieldProblem(ex, "body.password"));
            try { await RefreshPasswordPolicyAsync(); }
            catch (OperationCanceledException) { }
        }
        catch (Exception ex)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                if (_signInLink)
                {
                    Error(() => ex is ApiException refusal ? SignInRefusal(refusal)
                        : "Couldn't confirm the change. Try signing in with the password you chose before trying again.");
                    return;
                }
                Error(() => _flow.NeedsReload ? AppStrings.Get("web.auth.passwordReset.recovery", fallback: "We could not confirm the result. Your password may have changed. Try signing in with the new password, or reload this link before trying again.") : ex is ApiException problem ? ApiProblemText.Display(problem) : ex.Message);
                _lookup.Visibility = _flow.NeedsReload ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        finally
        {
            _busy = false; _save.IsEnabled = !_flow.NeedsReload; _password.IsEnabled = _confirmation.IsEnabled = true;
            Localized.SetContent(_save, "web.auth.passwordRules.savePassword");
        }
    }

    private static string SignInRefusal(ApiException problem) => problem.ProblemType switch
    {
        "provider_sign_in_required" or "local_login_disabled" => AppStrings.Get("web.auth.signInLink.providerRequired"),
        _ when problem.StatusCode == 429 => AppStrings.Get("web.auth.forgotPassword.rateLimited"),
        _ => AppStrings.Get("web.auth.signInLink.failed"),
    };

    private void SignInLinkUnavailable()
    {
        _link.Text = _password.Password = _confirmation.Password = "";
        _appCode = null;
        _flow.ForgetSignInLink();
        Render("completed", () => AppStrings.Get("web.auth.passwordReset.unavailableTitle"),
            () => AppStrings.Get("web.auth.signInLink.unavailable"));
    }

    private static string InvitationEntryTitle() => AppStrings.Get("native.auth.invite.openLink", fallback: "Open invitation link");

    private void ShowSignedInInvitation()
    {
        _invitationInput.Text = "";
        Render("invitation-signed-in", InvitationEntryTitle, () => AppStrings.Get("native.auth.invite.signedIn",
            fallback: "You’re already signed in. Sign out before opening an invitation."));
        Localized.SetContent(_signIn, "web.ui.continue");
        _signIn.Visibility = Visibility.Visible;
    }

    private void OpenInvitationLink()
    {
        if (_auth.IsLoggedIn) { ShowSignedInInvitation(); return; }
        if (!InviteDeepLink.TryParseWeb(_invitationInput.Text, _auth.ConfiguredServerUrl, out var invitation))
        {
            Error(() => AppStrings.Get("native.auth.invite.serverMismatch",
                fallback: "This invitation could not be opened for the selected server. Select the server that issued it and open the link again."));
            return;
        }
        App.Services.GetRequiredService<NavigationService>().Navigate<InviteClaimPage>(invitation);
    }

    private void RenderSignInLinkPrompt() => Render("sign-in-link",
        () => AppStrings.Get("web.auth.signInLink.title", fallback: "Sign-in link"),
        () => AppStrings.Get("web.auth.signInLink.intro"));

    private async Task RedeemSignInLinkAsync()
    {
        if (_busy || _state != "sign-in-link") return;
        _busy = true;
        _redeem.IsEnabled = false;
        ClearError();
        try
        {
            var result = await _flow.RedeemSignInLinkAsync(_link.Text, _lifetime.Token);
            _link.Text = "";
            _appCode = result.AppCode;
            if (_appCode != null) _codeExpiresAt = DateTimeOffset.UtcNow.AddSeconds(_appCode.ExpiresIn);
            if (result.CanSetPassword)
            {
                await RefreshPasswordPolicyAsync();
                Render("reset", () => AppStrings.Get("web.auth.signInLink.passwordTitle"),
                    () => AppStrings.Get("web.auth.signInLink.passwordDescription") + "\n\n" + AppStrings.Get("web.auth.signInLink.keepOpen"));
                _password.Focus(FocusState.Programmatic);
            }
            else Render("app-code", () => AppStrings.Get("web.auth.signInLink.title"),
                () => AppStrings.Get("web.auth.signInLink.keepOpen"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (ApiException ex) when (ex.StatusCode == 404) { SignInLinkUnavailable(); }
        catch (InvalidDataException) { SignInLinkUnavailable(); }
        catch (Exception ex)
        {
            if (!_lifetime.IsCancellationRequested)
                Error(() => ex is ApiException refusal ? SignInRefusal(refusal) : AppStrings.Get("web.auth.signInLink.failed"));
        }
        finally { _busy = false; _redeem.IsEnabled = true; }
    }

    private async Task ShowRecoveryAppCodeAsync()
    {
        if (_appCode is not { } code || _busy) return;
        var seconds = (int)(_codeExpiresAt - DateTimeOffset.UtcNow).TotalSeconds;
        if (seconds <= 0)
        {
            _appCode = null;
            _showCode.Visibility = Visibility.Collapsed;
            Error(() => AppStrings.Get("web.auth.appCode.expired", fallback: "This code has expired."));
            return;
        }
        _busy = true;
        try { await AppSetupCodeDialog.ShowAsync(XamlRoot, new() { Code = code.Code, ServerAddress = code.ServerAddress, ExpiresIn = seconds }, _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { _busy = false; }
    }
    private async Task LinkUnavailableAsync()
    {
        try { _requestAvailable = await _flow.CanRequestAsync(_lifetime.Token); } catch { _requestAvailable = false; }
        Render("link-unavailable", () => AppStrings.Get("web.auth.passwordReset.unavailableTitle", fallback: "Link unavailable"), () => AppStrings.Get(_requestAvailable ? "web.auth.passwordReset.unavailableRequestNew" : "web.auth.passwordReset.unavailableAskAdmin"));
    }
    private void BackToSignIn()
    {
        var navigation = App.Services.GetRequiredService<NavigationService>();
        if (_state is "invitation-link-entry" or "invitation-signed-in")
        {
            if (_auth.IsLoggedIn) { navigation.NavigateReplacingCurrentEntry<ProfileSelectPage>(); return; }
            if (navigation.CanGoBack && Frame.BackStack.LastOrDefault()?.SourcePageType == typeof(LoginPage))
            { navigation.GoBack(); return; }
        }
        if (_state == "link-unavailable") navigation.Navigate<PasswordRecoveryPage>(); else navigation.Navigate<LoginPage>();
    }
    private void ClearError() { _localizedStatus = null; _status.Text = ""; _status.Visibility = Visibility.Collapsed; }
    private void Error(Func<string> text) { if (_lifetime.IsCancellationRequested) return; _localizedStatus = text; _status.Text = text(); _status.Visibility = Visibility.Visible; _status.Foreground = (Brush)Application.Current.Resources["ErrorBrush"]; }
    private static TextBlock Copy(string text, bool muted = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14,
        LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Foreground = (Brush)Application.Current.Resources[muted ? "SecondaryTextBrush" : "PrimaryTextBrush"] };
    private static Button Action(string title, string key)
    {
        var button = new Button { Content = title, Height = 36, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 4, 12, 4), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        Localized.SetContent(button, key);
        return button;
    }
    private static StackPanel Field(string label, string key, FrameworkElement input)
    {
        var group = new StackPanel { Spacing = 8 };
        group.Children.Add(new TextBlock { Text = label, FontSize = 14, LineHeight = 14,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.Medium });
        Localized.SetText(group.Children[0], key);
        group.Children.Add(input); return group;
    }
    private bool GuardRecoveryDeparture => _signInLink && !_auth.IsLoggedIn && !_lifetime.IsCancellationRequested &&
        (_busy || _flow.HasSignInPasswordChoice || (_appCode != null && DateTimeOffset.UtcNow < _codeExpiresAt));

    internal async Task<bool> CanLeaveAsync()
    {
        if (_departureDialog != null) return false;
        if (!GuardRecoveryDeparture) return true;
        if (_busy || XamlRoot == null) return false;
        try
        {
            _departureDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = AppStrings.Get("web.auth.signInLink.leaveTitle"),
                Content = Copy(AppStrings.Get("web.auth.signInLink.keepOpen")),
                PrimaryButtonText = AppStrings.Get("web.auth.signInLink.leaveAction"),
                CloseButtonText = AppStrings.Get("common.cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            return await _departureDialog.ShowAsync() == ContentDialogResult.Primary && !_busy && ReferenceEquals(Frame?.Content, this);
        }
        finally { _departureDialog = null; }
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        if (_allowRecoveryDeparture || !GuardRecoveryDeparture) return;
        e.Cancel = true;
        if (_busy || _departureDialog != null || Frame is not { } frame) return;
        var mode = e.NavigationMode;
        var target = e.SourcePageType;
        var parameter = e.Parameter;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (!ReferenceEquals(frame.Content, this) || !await CanLeaveAsync()) return;
            _allowRecoveryDeparture = true;
            try
            {
                if (mode == NavigationMode.Back && frame.CanGoBack) frame.GoBack(PageTransitionHelper.ForPageChange());
                else if (mode == NavigationMode.Forward && frame.CanGoForward) frame.GoForward();
                else if (mode == NavigationMode.New) frame.Navigate(target, parameter, PageTransitionHelper.ForPageChange());
            }
            finally { _allowRecoveryDeparture = false; }
        });
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _lifetime.Cancel();
        _flow.ForgetSignInLink();
        _appCode = null;
        _signInLinkInput.Text = _invitationInput.Text = _link.Text = _password.Password = _confirmation.Password = "";
        base.OnNavigatedFrom(e);
    }
}




