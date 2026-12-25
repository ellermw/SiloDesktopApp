using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminAppVersionTests
{
    [Theory]
    [InlineData("1.3.0", "31", "1.3.0 (31)")]
    [InlineData("1.3.0", null, "1.3.0")]
    [InlineData("1.3.0", "1.3.0", "1.3.0")]
    [InlineData("1.3.0", "  ", "1.3.0")]
    [InlineData(null, "31", "(31)")]
    [InlineData(" 2.0 ", " 7 ", "2.0 (7)")]
    [InlineData(null, null, "")]
    public void TheBuildFollowsTheVersionAsTheOfficialClientWritesIt(string? version, string? build, string shown) =>
        Assert.Equal(shown, AdminAppVersion.Format(version, build));
}
