using System.Text;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Models.Auth;

public sealed class AppKeyCapability
{
    public string State { get; set; } = "";
    public bool SignIn { get; set; }
    public bool Enroll { get; set; }
    public bool AppCodes { get; set; }
    public bool ProfileSet { get; set; }
    public bool ProfileSetV2 { get; set; }

    public bool SupportsManagement => State is "available" or "disabled" or "not_configured";
    public bool CanIssueAppCodes => State == "available" && AppCodes;
    public bool CanSignBackIn => State == "available" && SignIn;
}

public sealed class AppKeySessionAccess
{
    public bool List { get; set; }
    public bool Manage { get; set; }
    public bool Approve { get; set; }
    public bool SignInAgain { get; set; }
}

public sealed class AppKeyList
{
    public AppKeyDetails? PersonKey { get; set; }
    public List<AppDeviceKey> Devices { get; set; } = [];
}

public class AppKeyDetails
{
    public string? EnrolledAt { get; set; }
    public string? EnrolledIpAddress { get; set; }
    public bool ProviderBound { get; set; }
    public bool IdentityGone { get; set; }
    public string? IdentityId { get; set; }
}

public sealed class AppDeviceKey : AppKeyDetails
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Platform { get; set; }
    public string Status { get; set; } = "";
    public string? AllowedBy { get; set; }
    public string? LastUsedAt { get; set; }
    public string? WaitingUntil { get; set; }
}

public sealed class DevicePreapprovals
{
    public List<DevicePreapproval> Items { get; set; } = [];
}

public sealed class DevicePreapproval
{
    public string Id { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string? DevicePlatform { get; set; }
    public string? CreatedAt { get; set; }
    public string? ExpiresAt { get; set; }
}

public sealed class AppSetupCode
{
    public string Code { get; set; } = "";
    public string ServerAddress { get; set; } = "";
    public int ExpiresIn { get; set; }

    public void EnsureValid()
    {
        if (Code is not { Length: 43 } || Code.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')) ||
            ExpiresIn <= 0 || !Uri.TryCreate(ServerAddress, UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0 ||
            address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidDataException("The server returned an invalid Silo app code.");
    }

    public string? ScanText()
    {
        EnsureValid();
        var address = new Uri(ServerAddress);
        var bytes = Encoding.UTF8.GetBytes(ServerAddress);
        if (bytes.Length > 128 || !"AEIMQUYcgkosw048".Contains(Code[^1]) ||
            address.Port == 0 || address.Host.Length == 0 ||
            address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/') != ServerAddress ||
            ServerAddress.EndsWith('/') || address.Host.Contains('%') ||
            address.AbsolutePath != "/" && address.AbsolutePath[1..].Split('/').Any(segment =>
                !Regex.IsMatch(segment, "^(?:[A-Za-z0-9.\\-_~!$&'()*+,;=:@]|%[0-9A-F]{2})+$") ||
                Regex.IsMatch(segment, "^(?:\\.|%2E){1,2}$"))) return null;

        var codeBytes = Convert.FromBase64String(Code.Replace('-', '+').Replace('_', '/') + "=");
        return $"SILOSCANA {ScanLetters(codeBytes)} {ScanLetters(bytes)}";
    }

    private static string ScanLetters(byte[] bytes) => string.Create(bytes.Length * 2, bytes, (letters, value) =>
    {
        for (var i = 0; i < value.Length; i++)
        {
            letters[2 * i] = (char)('A' + (value[i] >> 4));
            letters[2 * i + 1] = (char)('A' + (value[i] & 15));
        }
    });
}

public static class AdminSignInLink
{
    public static bool IsValid(string url) => Uri.TryCreate(url, UriKind.Absolute, out var address) &&
        address.Scheme is "http" or "https" && address.UserInfo.Length == 0 && address.Query.Length == 0 &&
        address.AbsolutePath.EndsWith("/sign-in-link", StringComparison.Ordinal) && address.Fragment.Length is > 1 and <= 129 &&
        address.Fragment[1..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
