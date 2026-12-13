using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Tests;

public sealed class AdminUserAvatarTests
{
    [Theory]
    [InlineData("")]
    [InlineData("123")]
    [InlineData("12345")]
    [InlineData("12a4")]
    [InlineData("１２３４")]
    public void EditorRequiresFourAsciiDigitsWithoutChangingServerPinContract(string pin)
    {
        Assert.Throws<ArgumentException>(() => AdminUserAvatars.ValidateEditorPin(pin));
        AdminUserAvatars.ValidateEditorPin("0123");
    }
}
