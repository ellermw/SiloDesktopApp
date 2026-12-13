namespace SiloPlayer.Core.Services.Admin.Users;

public static class AdminUserAvatars
{
    public static void ValidateEditorPin(string pin)
    {
        if (pin.Length != 4 || pin.Any(character => character is < '0' or > '9')) throw new ArgumentException("A profile PIN must contain exactly four digits.");
    }
}
