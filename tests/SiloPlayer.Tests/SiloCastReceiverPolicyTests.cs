using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.SiloCast;

namespace SiloPlayer.Tests;

public sealed class SiloCastReceiverPolicyTests
{
    private static readonly Guid Approved = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [Fact]
    public void TheConnectionThatCompletedTheHandoffReusesTheIdentity()
    {
        Assert.True(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Approved, null, null));
        Assert.True(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Approved, "issued-token", null));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(false, Approved, Approved, null, null));
    }

    [Fact]
    public void MatchingDeviceIdAloneCannotReuseTheActiveIdentity()
    {
        // Before: a new connection that copied the device, server and profile IDs reused the identity.
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, null, null));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, null, Other, null, null));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, "issued-token", null));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, null, "any-token"));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, "", ""));
    }

    [Fact]
    public void WrongResumeTokenCannotReuseTheActiveIdentity()
    {
        var token = SiloCastReceiverPolicy.NewResumeToken();
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, token, "guessed-token"));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, token, token[..^1]));
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, token, token.ToUpperInvariant()));
    }

    [Fact]
    public void IssuedResumeTokenLetsTheApprovedPhoneReuseFromANewConnection()
    {
        var token = SiloCastReceiverPolicy.NewResumeToken();
        Assert.True(SiloCastReceiverPolicy.MayReuseIdentity(true, Approved, Other, token, token));
        Assert.True(SiloCastReceiverPolicy.MayReuseIdentity(true, null, Other, token, token));
        // The token never stands in for a different server, profile or device.
        Assert.False(SiloCastReceiverPolicy.MayReuseIdentity(false, Approved, Other, token, token));
    }

    [Fact]
    public void ResumeTokensAreLongAndUnpredictable()
    {
        var first = SiloCastReceiverPolicy.NewResumeToken();
        Assert.Matches("^[0-9a-f]{64}$", first);
        Assert.NotEqual(first, SiloCastReceiverPolicy.NewResumeToken());
    }

    [Fact]
    public void ReceiverListsResumeTokenAndReadsThePhoneFeatureList()
    {
        Assert.Equal(new[] { "resume_token" }, SiloCastReceiverPolicy.ReceiverFeatures);
        Assert.True(SiloCastReceiverPolicy.ListsFeature(JsonNode.Parse("""{"features":["close_reason","resume_token"]}""")!.AsObject(), "resume_token"));
        Assert.False(SiloCastReceiverPolicy.ListsFeature(JsonNode.Parse("""{"features":["close_reason"]}""")!.AsObject(), "resume_token"));
        Assert.False(SiloCastReceiverPolicy.ListsFeature(JsonNode.Parse("""{"features":[1,{"x":"resume_token"}]}""")!.AsObject(), "resume_token"));
        Assert.False(SiloCastReceiverPolicy.ListsFeature(JsonNode.Parse("""{"role":"phone"}""")!.AsObject(), "resume_token"));
    }

    [Fact]
    public void ReceiverBindsIdentityReuseToTheHandoffConnectionOrItsToken()
    {
        var receiver = ReadReceiver();
        Assert.Contains("SiloCastReceiverPolicy.MayReuseIdentity(", receiver);
        Assert.Contains("active.ControllerConnectionId, c.Id, active.ResumeToken,", receiver);
        Assert.Contains("c.PreparedIdentity.ControllerConnectionId = c.Id;", receiver);
        Assert.Contains("if (c.SupportsResumeToken) c.PreparedIdentity.ResumeToken = SiloCastReceiverPolicy.NewResumeToken();", receiver);
        // A reuse keeps the token for a phone that takes tokens and clears it otherwise, as the official receiver does.
        Assert.Contains("active.ControllerConnectionId = c.Id;", receiver);
        Assert.Contains("active.ResumeToken = c.SupportsResumeToken ? active.ResumeToken ?? SiloCastReceiverPolicy.NewResumeToken() : null;", receiver);
        // The resume token goes only to the phone that listed the feature.
        Assert.Contains("if (c.SupportsResumeToken && identity.ResumeToken is { } resumeToken) ready[\"resumeToken\"] = resumeToken;", receiver);
        // State and control stay with the official same-server rule; only identity reuse changed.
        Assert.Contains("candidate.CanControl = SameServer(candidate, EffectiveServerId);", receiver);
        Assert.Contains("lock (_gate) return IsOwner(c) && c.CanControl && SameServer(c, EffectiveServerId) &&", receiver);
    }

    private static string ReadReceiver()
    {
        DirectoryInfo? source = new(AppContext.BaseDirectory);
        while (source != null && !File.Exists(Path.Combine(source.FullName, "SiloPlayer.sln"))) source = source.Parent;
        Assert.NotNull(source);
        return File.ReadAllText(Path.Combine(source.FullName, "src", "SiloPlayer", "Services", "SiloCast", "SiloCastReceiverService.cs"));
    }
}
