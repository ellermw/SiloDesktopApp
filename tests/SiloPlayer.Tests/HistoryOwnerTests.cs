using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #6668: when the shell's history belongs to somebody else and must be dropped.</summary>
public class HistoryOwnerTests
{
    private const string Server = "https://silo.invalid";
    private static UserInfo Account(string id, bool impersonated = false)
        => new() { Id = id, Username = "u" + id, Impersonation = impersonated ? new AccountImpersonation { Active = true } : null };

    private static HistoryOwner Shown(string? person)
    {
        var history = new HistoryOwner();
        Assert.False(history.Observe(signedIn: true, person));
        return history;
    }

    [Fact]
    public void ARefreshOfTheSamePersonDropsNothing()
    {
        var history = Shown(HistoryOwner.Person(Server, Account("1"), "a"));
        // The server address written another way, a re-read account and a new token are the same person.
        Assert.False(history.Observe(true, HistoryOwner.Person("HTTPS://Silo.Invalid:443/", new() { Id = "1", Username = "renamed" }, "a")));
    }

    [Theory]
    [InlineData("https://silo.invalid", "1", false, "b")] // another profile
    [InlineData("https://silo.invalid", "2", false, "a")] // another account
    [InlineData("https://other.invalid", "1", false, "a")] // another server
    [InlineData("https://silo.invalid", "1", true, "a")] // an administrator viewing as the account
    public void AnotherPersonDropsTheHistory(string server, string account, bool impersonated, string profile)
    {
        var history = Shown(HistoryOwner.Person(Server, Account("1"), "a"));
        Assert.True(history.Observe(true, HistoryOwner.Person(server, Account(account, impersonated), profile)));
    }

    [Fact]
    public void TheProfilePickerKeepsTheHistoryForWhoeverHadIt()
    {
        var history = Shown(HistoryOwner.Person(Server, Account("1"), "a"));
        Assert.Null(HistoryOwner.Person(Server, Account("1"), null));
        Assert.False(history.Observe(true, null));
        Assert.True(history.IsForeign(true, null)); // still theirs
        Assert.False(history.Observe(true, HistoryOwner.Person(Server, Account("1"), "a")));
        Assert.False(history.Observe(true, null));
        Assert.True(history.Observe(true, HistoryOwner.Person(Server, Account("1"), "b")));
    }

    [Fact]
    public void TheHistoryIsForeignToAnyoneButTheOneItWasShownTo()
    {
        var owner = HistoryOwner.Person(Server, Account("1"), "a");
        var history = new HistoryOwner();
        Assert.False(history.IsForeign(signedIn: false, null)); // nobody's yet
        history.Observe(true, owner);
        Assert.False(history.IsForeign(true, owner));
        Assert.True(history.IsForeign(true, HistoryOwner.Person(Server, Account("1"), "b")));
        Assert.True(history.IsForeign(true, null)); // no profile chosen
        Assert.True(history.IsForeign(false, null)); // signed out
        Assert.False(history.IsForeign(true, owner)); // asking changes nothing
    }

    [Fact]
    public void SigningOutDropsTheHistoryOnce()
    {
        var history = Shown(HistoryOwner.Person(Server, Account("1"), "a"));
        Assert.True(history.Observe(signedIn: false, null));
        Assert.False(history.IsForeign(false, null)); // nobody's now
        // The sign-in pages keep their own Back, and whoever signs in next starts clean.
        Assert.False(history.Observe(false, null));
        Assert.False(history.Observe(true, HistoryOwner.Person(Server, Account("2"), "c")));
    }
}
