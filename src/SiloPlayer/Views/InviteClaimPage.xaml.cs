using SiloPlayer.Core.Localization;
using SiloPlayer.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Core.Models;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Views;

public sealed partial class InviteClaimPage : Page
{
    private InviteClaimNavigation? _navigation;
    private SiloPlayer.Core.Models.Auth.InvitationLookupResponse? _displayedInvitation;
    private CancellationTokenSource? _appCodeVisit;
    private bool? _joinWithApp;
    public InviteClaimViewModel ViewModel { get; }

    public InviteClaimPage()
    {
        ViewModel = App.Services.GetRequiredService<InviteClaimViewModel>();
        InitializeComponent();
        AppLocalization.Register(this, () => { AppLocalization.ApplyDirection(this); ViewModel.RefreshLocalizedText(); ViewModel.RefreshPasswordPolicyText(); UpdateState(); });
        ViewModel.InvitationAccepted += OnInvitationAccepted;
        ViewModel.PropertyChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateState);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not InviteClaimNavigation navigation)
        {
            ConnectionErrorText.Text = "This invitation link is incomplete.";
            LoadingState.Visibility = Visibility.Collapsed;
            ConnectionErrorState.Visibility = Visibility.Visible;
            return;
        }

        _navigation = navigation;
        _appCodeVisit = new CancellationTokenSource();
        _joinWithApp = null;
        ServerOriginText.Text = ServerOriginDisplay.Format(navigation.ServerUrl);
        await ViewModel.LoadAsync(navigation);
        UpdateState();
        if (ClaimFormFields.Visibility == Visibility.Visible) PasswordBox.Focus(FocusState.Programmatic);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Cancel();
        _appCodeVisit?.Cancel();
        _appCodeVisit?.Dispose();
        _appCodeVisit = null;
        base.OnNavigatedFrom(e);
    }

    private void UpdateState()
    {
        LoadingState.IsActive = ViewModel.IsLoading;
        LoadingState.Visibility = ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        ExpiredState.Visibility = !ViewModel.IsLoading && ViewModel.IsExpired ? Visibility.Visible : Visibility.Collapsed;
        ClaimState.Visibility = !ViewModel.IsLoading && ViewModel.Invitation != null ? Visibility.Visible : Visibility.Collapsed;
        ConnectionErrorState.Visibility = !ViewModel.IsLoading && !ViewModel.IsExpired &&
            ViewModel.Invitation == null ? Visibility.Visible : Visibility.Collapsed;
        if (ViewModel.Invitation is { } invitation)
        {
            // A link invitation is bound to no address: the invitee types theirs. Otherwise it is shown read-only.
            var emailRequired = invitation.EmailRequired;
            EmailBox.IsReadOnly = !emailRequired;
            EmailBox.IsEnabled = emailRequired && !ViewModel.AccountCreated && !ViewModel.IsSubmitting;
            // Initialize once per lookup; property changes must not overwrite an in-progress edit.
            if (!ReferenceEquals(_displayedInvitation, invitation))
            {
                _displayedInvitation = invitation;
                EmailBox.Text = emailRequired ? ViewModel.Email : invitation.Email;
            }
            EmailBox.PlaceholderText = emailRequired ? AppStrings.Get("web.auth.invite.emailPlaceholder", fallback: "you@example.com") : "";
            DescriptionText.Text = emailRequired
                ? AppStrings.Get("web.auth.invite.descriptionEmailRequired", fallback: "Enter your email address and choose a password. You’ll sign in with your email address.")
                : AppStrings.Get("web.auth.invite.description", fallback: "Choose a password and you’re in. You’ll sign in with your email address.");
            InvitationNoteText.Text = invitation.Note ?? "";
            InvitationNoteText.Visibility = string.IsNullOrWhiteSpace(invitation.Note) ? Visibility.Collapsed : Visibility.Visible;
            WelcomeTitle.Text = AppStrings.Get("web.auth.invite.title", new Dictionary<string, object?> { ["server"] = invitation.ServerName }, $"Welcome to {invitation.ServerName}");
            InviterText.Text = string.IsNullOrWhiteSpace(invitation.InviterName)
                ? ""
                : AppStrings.Get("web.auth.invite.invitedBy", new Dictionary<string, object?> { ["inviter"] = invitation.InviterName }, $"INVITED BY {invitation.InviterName}");
            InviterText.Visibility = string.IsNullOrWhiteSpace(invitation.InviterName)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        ConnectionErrorText.Text = ViewModel.ErrorMessage ?? "The invitation could not be loaded.";
        CreateAccountButton.Content = ViewModel.IsSubmitting ? AppStrings.Get("web.auth.passwordRules.creatingAccount") : AppStrings.Get("web.auth.createAccount");
        // Blocked outcomes stay blocked until the invitation is reloaded; an uncertain acceptance is never retried blindly.
        var offersPassword = ViewModel.Invitation?.OffersPassword == true && !ViewModel.LocalLoginDisabled;
        var offersApp = ViewModel.Invitation?.OffersAppCode == true && !ViewModel.AppEnrollmentRefused && !ViewModel.LocalLoginDisabled;
        var choose = offersApp && offersPassword;
        var appSelected = offersApp && (!offersPassword || _joinWithApp == true);
        var passwordSelected = offersPassword && (!offersApp || _joinWithApp == false);
        var active = !ViewModel.AccountCreated && !ViewModel.RequiresReload;
        if (offersApp && !passwordSelected)
            DescriptionText.Text = AppStrings.Get("web.auth.invite.descriptionWithApp", fallback: "Join with the Silo app to set up your account.");
        InviteJoinChoices.Visibility = active && choose ? Visibility.Visible : Visibility.Collapsed;
        JoinWithAppButton.IsEnabled = !ViewModel.IsSubmitting;
        JoinWithPasswordButton.IsEnabled = !ViewModel.IsSubmitting;
        InviteAppFields.Visibility = active && appSelected ? Visibility.Visible : Visibility.Collapsed;
        InviteAppUsername.Visibility = InviteAppEmail.Visibility = ViewModel.EmailRequired ? Visibility.Visible : Visibility.Collapsed;
        CreateInviteAppCodeButton.IsEnabled = !ViewModel.IsSubmitting;
        InviteJoinUnavailable.Visibility = active && !offersPassword && !offersApp && ViewModel.Invitation != null &&
            string.IsNullOrEmpty(ViewModel.ErrorMessage) ? Visibility.Visible : Visibility.Collapsed;
        InviteJoinUnavailable.Text = ViewModel.Invitation?.AcceptanceAvailable == false && ViewModel.Invitation.PasswordJoin != false
            ? AppStrings.Get("web.auth.invite.profileUnavailable", fallback: "This server cannot create the profile required by this invitation.")
            : AppStrings.Get("web.auth.invite.localLoginDisabledNoInviter", fallback: "Ask the person who invited you about the sign-in options on this server.");
        CreateAccountButton.IsEnabled = active && passwordSelected && !ViewModel.IsSubmitting;
        RetryInviteLookup.Visibility = ViewModel.RequiresReload && !passwordSelected ? Visibility.Visible : Visibility.Collapsed;
        ReloadInvitationButton.Visibility = ViewModel.RequiresReload ? Visibility.Visible : Visibility.Collapsed;
        ClaimFormFields.Visibility = !ViewModel.AccountCreated && (passwordSelected || ViewModel.RequiresReload && ViewModel.Invitation?.OffersPassword == true)
            ? Visibility.Visible : Visibility.Collapsed;
        if (ViewModel.AccountCreated)
        {
            PasswordBox.Password = "";
            ConfirmPasswordBox.Password = "";
        }
    }

    private void EmailBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ViewModel.EmailRequired && ViewModel.Email != EmailBox.Text) ViewModel.Email = EmailBox.Text;
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        ViewModel.Password = PasswordBox.Password;
        UpdateMismatch();
    }

    private void ConfirmPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        ViewModel.ConfirmPassword = ConfirmPasswordBox.Password;
        UpdateMismatch();
    }

    private void UpdateMismatch() => MismatchText.Visibility = ConfirmPasswordBox.Password.Length > 0 &&
        !string.Equals(PasswordBox.Password, ConfirmPasswordBox.Password, StringComparison.Ordinal)
        ? Visibility.Visible : Visibility.Collapsed;

    private void Input_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && ViewModel.AcceptCommand.CanExecute(null))
            ViewModel.AcceptCommand.Execute(null);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_navigation != null) await ViewModel.LoadAsync(_navigation);
        UpdateState();
    }

    private void JoinWithApp_Click(object sender, RoutedEventArgs e) { _joinWithApp = true; UpdateState(); }
    private void JoinWithPassword_Click(object sender, RoutedEventArgs e) { _joinWithApp = false; UpdateState(); }

    private async void CreateInviteAppCode_Click(object sender, RoutedEventArgs e)
    {
        var ct = _appCodeVisit?.Token ?? new CancellationToken(true);
        try
        {
            var code = await ViewModel.CreateAppCodeAsync(InviteAppUsername.Text, InviteAppEmail.Text, ct);
            if (ct.IsCancellationRequested) return;
            if (code != null) await AppSetupCodeDialog.ShowAsync(XamlRoot, code, ct);
            else if (ViewModel.AppCodeErrorField is { } field)
                (field == "email" ? InviteAppEmail : InviteAppUsername).Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_navigation == null)
        {
            App.Services.GetRequiredService<NavigationService>().Navigate<ServerSelectPage>();
            return;
        }
        App.Services.GetRequiredService<NavigationService>().Navigate<LoginPage>(new ServerEntry
        {
            Url = _navigation.ServerUrl,
            Name = ViewModel.Invitation?.ServerName ?? "Silo",
        });
    }

    private void OnInvitationAccepted()
        => DispatcherQueue.TryEnqueue(() =>
            App.Services.GetRequiredService<NavigationService>().Navigate<HouseholdSetupPage>());
}
