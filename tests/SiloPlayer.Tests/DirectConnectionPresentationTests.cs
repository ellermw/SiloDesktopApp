using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>
/// The Settings "Connection path" row (visibility, status line, options), the stats overlay's "Connection" value and the
/// "Switch to Automatic" offer, from the real service states.
/// </summary>
public sealed class DirectConnectionPresentationTests
{
    private static DirectConnectionStatus Status(DirectConnectionState state, string? reason = null, bool? support = true)
        => DirectConnectionStatus.Initial with { State = state, Reason = reason, ServerSupport = support, ServerUrl = ServerUrl };

    [Fact]
    public void DirectConnectionRowIsHiddenWithoutAServiceOrAServerDocument()
    {
        Assert.False(DirectConnectionPresentation.Applies((DirectConnectionStatus?)null));
        Assert.False(DirectConnectionPresentation.Applies((DirectMediaRouting?)null));
        using var routing = new DirectMediaRouting();
        Assert.False(DirectConnectionPresentation.Applies(routing));
        // Before the first capability answer, and for a server without the document.
        Assert.False(DirectConnectionPresentation.Applies(DirectConnectionStatus.Initial));
        Assert.False(DirectConnectionPresentation.Applies(Status(DirectConnectionState.Off, "unsupported", support: false)));
        Assert.True(DirectConnectionPresentation.Applies(Status(DirectConnectionState.Off, "disabled")));
        Assert.True(DirectConnectionPresentation.Applies(Status(DirectConnectionState.Enrolled)));
    }

    [Fact]
    public async Task SavedDirectOnlyCanBeChangedWhileCapabilityIsUnknown()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.DependencyUnavailable);
        await rig.SignInAsync();
        Assert.True(rig.Routing.RequiresDirect(ServerUrl));
        Assert.True(DirectConnectionPresentation.Applies(rig.Service.Status));
        Assert.Equal(DirectConnectionPresentation.NotAvailableText, DirectConnectionPresentation.StatusText(rig.Service.Status));
        Assert.False(DirectConnectionPresentation.Applies(rig.Service.Status with { ServerSupport = false }));
        rig.Routing.SetConnectionPath(DirectConnectionValues.PathAutomatic);
        await rig.Service.SettleAsync();
        Assert.False(DirectConnectionPresentation.Applies(rig.Service.Status));
    }

    [Fact]
    public async Task DirectConnectionRowFollowsTheServerAndRaisesChanged()
    {
        await using var rig = new DirectConnectionRoutingRig();
        var changes = 0;
        rig.Routing.Changed += () => Interlocked.Increment(ref changes);
        Assert.False(DirectConnectionPresentation.Applies(rig.Routing));

        await rig.SignInAsync();
        Assert.True(DirectConnectionPresentation.Applies(rig.Routing));
        Assert.Equal(DirectConnectionPresentation.SettingUpText, DirectConnectionPresentation.StatusText(rig.Service.Status));
        Assert.True(changes > 0);

        await rig.StartHelperAsync();
        Assert.Equal(DirectConnectionPresentation.ReadyText, DirectConnectionPresentation.StatusText(rig.Service.Status));

        // The server stops offering the document: the row goes away.
        var before = changes;
        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Unsupported);
        rig.Service.Refetch();
        await rig.Service.SettleAsync();
        Assert.False(DirectConnectionPresentation.Applies(rig.Routing));
        Assert.True(changes > before);
    }

    [Fact]
    public async Task DirectConnectionRowShowsADisabledServer()
    {
        await using var rig = new DirectConnectionRoutingRig();
        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(state: "disabled"), "\"etag-1\"");
        await rig.SignInAsync();
        Assert.True(DirectConnectionPresentation.Applies(rig.Routing));
        Assert.Equal(DirectConnectionPresentation.NotOnServerText, DirectConnectionPresentation.StatusText(rig.Service.Status));
    }

    [Fact]
    public async Task DirectConnectionRowShowsTheDeviceLimit()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        rig.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.DeviceLimit, Status: 409, Code: "direct_device_limit"));
        await rig.SignInAsync();
        await rig.StartHelperAsync();
        Assert.Equal(DirectConnectionState.DeviceLimit, rig.Service.Status.State);
        Assert.Equal("This account has reached its limit of devices for direct connections.",
            DirectConnectionPresentation.StatusText(rig.Service.Status));
    }

    [Theory]
    [InlineData(DirectConnectionState.Enrolled, null, DirectConnectionPresentation.ReadyText)]
    [InlineData(DirectConnectionState.Enrolled, "ticket_expired", DirectConnectionPresentation.ReadyText)]
    [InlineData(DirectConnectionState.Starting, null, DirectConnectionPresentation.SettingUpText)]
    [InlineData(DirectConnectionState.Starting, "engine_restarting", DirectConnectionPresentation.SettingUpText)]
    [InlineData(DirectConnectionState.Enrolling, null, DirectConnectionPresentation.SettingUpText)]
    [InlineData(DirectConnectionState.Enrolling, "coordination_rejected", DirectConnectionPresentation.SettingUpText)]
    [InlineData(DirectConnectionState.Off, "disabled", DirectConnectionPresentation.NotOnServerText)]
    [InlineData(DirectConnectionState.Off, "not_configured", DirectConnectionPresentation.NotOnServerText)]
    [InlineData(DirectConnectionState.Off, "not_allowed", DirectConnectionPresentation.NotOnServerText)]
    [InlineData(DirectConnectionState.Off, "insecure_server", DirectConnectionPresentation.NeedsHttpsText)]
    [InlineData(DirectConnectionState.Off, "another_instance", DirectConnectionPresentation.AnotherWindowText)]
    [InlineData(DirectConnectionState.Unstable, "engine_unstable", DirectConnectionPresentation.StoppedText)]
    [InlineData(DirectConnectionState.Off, null, DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "unavailable", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "host_unavailable", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "host_draining", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "protocol_revision", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "coordination_url", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "invalid_document", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "server_identity", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "session_changed", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Off, "signed_out", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Waiting, "dependency_unavailable", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Waiting, "enroll_failed", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.SessionExpired, "session_expired", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Failed, "key_store", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Failed, "node_key_conflict", DirectConnectionPresentation.NotAvailableText)]
    [InlineData(DirectConnectionState.Failed, "engine_launch_failed", DirectConnectionPresentation.NotAvailableText)]
    public void DirectConnectionStatusLineMapsEveryState(DirectConnectionState state, string? reason, string expected)
        => Assert.Equal(expected, DirectConnectionPresentation.StatusText(Status(state, reason)));

    [Fact]
    public void DirectConnectionStatusLineShowsTheCatalogDeviceLimit()
        => Assert.Equal("This account has reached its limit of devices for direct connections.",
            DirectConnectionPresentation.StatusText(Status(DirectConnectionState.DeviceLimit, "direct_device_limit")));

    [Fact]
    public void DirectConnectionStatusLineNeverShowsTheCatalogLocalNetworkSentence()
    {
        Assert.DoesNotContain("local network", DirectConnectionPresentation.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "Automatic uses a direct connection when one is available and the regular connection otherwise. Direct only never uses the regular connection.",
            DirectConnectionPresentation.Description);
    }

    [Fact]
    public async Task DirectConnectionPathOptionsAreTheTwoSettingValuesAndSelectionPersists()
    {
        Assert.Equal([DirectConnectionValues.PathAutomatic, DirectConnectionValues.PathDirectOnly],
            DirectConnectionPresentation.Options.Select(option => option.Value).ToArray());
        Assert.Equal(["Automatic", "Direct only"], DirectConnectionPresentation.Options.Select(option => option.English).ToArray());

        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        // What the Settings selector calls (through PlayerService.SetConnectionPath) for each option.
        rig.Routing.SetConnectionPath(DirectConnectionPresentation.Options[1].Value);
        await rig.Service.SettleAsync();
        Assert.Equal(DirectConnectionValues.PathDirectOnly, rig.Routing.ConnectionPath);
        Assert.Equal(DirectConnectionValues.PathDirectOnly, rig.Service.ConnectionPath);
        rig.Routing.SetConnectionPath(DirectConnectionPresentation.Options[0].Value);
        await rig.Service.SettleAsync();
        Assert.Equal(DirectConnectionValues.PathAutomatic, rig.Routing.ConnectionPath);
        Assert.Equal([DirectConnectionValues.PathDirectOnly, DirectConnectionValues.PathAutomatic], rig.Persisted);
    }

    [Fact]
    public async Task DirectConnectionOverlayValueIsTheLabelOnlyWhereDirectConnectionsApply()
    {
        Assert.Equal("", DirectConnectionPresentation.OverlayValue(null, DirectConnectionPathLabel.Direct));
        using (var bare = new DirectMediaRouting())
            Assert.Equal("", DirectConnectionPresentation.OverlayValue(bare, DirectConnectionPathLabel.Direct));

        await using var rig = new DirectConnectionRoutingRig();
        Assert.Equal("", DirectConnectionPresentation.OverlayValue(rig.Routing, DirectConnectionPathLabel.Regular));
        await rig.SignInAsync();
        Assert.Equal("Direct", DirectConnectionPresentation.OverlayValue(rig.Routing, DirectConnectionPathLabel.Direct));
        Assert.Equal("Direct (mapped port)", DirectConnectionPresentation.OverlayValue(rig.Routing, DirectConnectionPathLabel.DirectMapped));
        // A session that moved off the direct path shows the new label.
        Assert.Equal("Regular", DirectConnectionPresentation.OverlayValue(rig.Routing, DirectConnectionPathLabel.Regular));

        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Unsupported);
        rig.Service.Refetch();
        await rig.Service.SettleAsync();
        Assert.Equal("", DirectConnectionPresentation.OverlayValue(rig.Routing, DirectConnectionPathLabel.Direct));
    }

    [Fact]
    public void DirectConnectionSwitchToAutomaticIsOfferedOnlyForARetryableDirectOnlyStop()
    {
        using var routing = new DirectMediaRouting(DirectConnectionValues.PathDirectOnly);
        var terminal = routing.DirectOnlyTerminal("regular_plan");
        Assert.True(DirectConnectionPresentation.OffersSwitchToAutomatic(terminal.Reason, terminal.Retryable));
        Assert.False(DirectConnectionPresentation.OffersSwitchToAutomatic(terminal.Reason, canRetry: false));
        Assert.False(DirectConnectionPresentation.OffersSwitchToAutomatic("capacity_unavailable", canRetry: true));
        Assert.False(DirectConnectionPresentation.OffersSwitchToAutomatic(null, canRetry: true));
        Assert.Equal(
            "Direct connection unavailable. Change Connection path to Automatic in Settings to use the regular connection.",
            DirectConnectionPresentation.NoActionDetail);
    }
}
