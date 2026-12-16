using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>Problem identifiers and field locations from the invitation and session app-code routes.</summary>
public sealed record AppCodeRefusal(string Key, string Fallback, string? Field = null)
{
    public string Message(string? server = null) => AppStrings.Get(Key,
        new Dictionary<string, object?> { ["server"] = server ?? "Silo" }, Fallback);

    public static AppCodeRefusal For(ApiException error, bool invitation = false)
    {
        var type = error.ProblemType ?? error.ErrorCode;
        if (type is "provider_sign_in_required" or "local_login_disabled")
            return invitation
                ? new("web.auth.invite.appProviderOnly", "Sign in with this server's provider, then open Silo from your account settings.")
                : new("web.settings.openInSilo.providerRequired", "Sign in with this server's sign-in provider before creating an app code.");
        if (type == "main_profile_required")
            return new("web.settings.openInSilo.mainProfileOnly", "Switch to the main profile before creating an app code.");
        if (type == "permission_denied")
            return new("web.settings.signInAgain.manageDevices", "Sign in again with your password or provider to manage app devices.");
        if (error.StatusCode == 429)
            return new("web.auth.forgotPassword.rateLimited", "Too many requests. Wait a minute and try again.");
        if (invitation)
        {
            var first = error.FieldErrors.FirstOrDefault();
            var at = first?.Location ?? error.ErrorLocation;
            var code = first?.Code ?? error.ErrorCode;
            if (error.StatusCode == 409 && code == "duplicate")
                return at == "body.email"
                    ? new("web.auth.invite.emailTaken", "This email address is already in use.", "email")
                    : new("web.auth.invite.usernameTaken", "Choose a different username.", "username");
            if (error.StatusCode == 422 && at == "body.email")
                return new("web.auth.invalidEmail", "Enter a valid email address.", "email");
            if (error.StatusCode == 422 && at == "body.username")
                return code == "required"
                    ? new("web.auth.invite.usernameRequired", "Choose a username.", "username")
                    : new("web.auth.invite.usernameIsAddress", "A username with @ must match the email address.", "username");
            if (error.StatusCode == 501)
                return new("web.auth.invite.profileUnavailable", "This server cannot create the profile required by this invitation.");
        }
        return new("web.auth.appCode.failed", "Couldn't create an app code. Try again.");
    }
}
