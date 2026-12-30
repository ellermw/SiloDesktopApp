using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

// Official #7220 (playbackSettings.utils.ts, readGraphicsCard).
public sealed class AdminGraphicsCardTests
{
    private static AdminPlaybackHostGpu Card(string vendor, string access, string? address = null) => new() { Vendor = vendor, Access = access, PciAddress = address };
    private static AdminPlaybackBackend Probe(string backend, bool verified = false, bool skipped = false, string? device = null) => new() { Backend = backend, Verified = verified, Skipped = skipped, Device = device };
    private static AdminPlaybackHardware Local(AdminPlaybackHostGpu[]? cards, params AdminPlaybackBackend[] probes) => new() { Resolved = "none", Source = "local", HostGpus = cards, DetectedBackends = probes };

    [Fact]
    public void ACardTheMachineHasAndSiloCannotReachIsNamed()
    {
        Assert.Equal("Intel", AdminGraphicsCard.OutOfReach(Local([Card("intel", "not_shared")])));
        Assert.Equal("AMD", AdminGraphicsCard.OutOfReach(Local([Card("amd", "no_driver")], Probe("vaapi", skipped: true))));
        // An access a newer server adds still means it cannot be used.
        Assert.Equal("NVIDIA", AdminGraphicsCard.OutOfReach(Local([Card("nvidia", "quarantined")])));
        // The quickest fix first, then the card Silo would pick.
        Assert.Equal("AMD", AdminGraphicsCard.OutOfReach(Local([Card("nvidia", "no_driver"), Card("amd", "not_shared")])));
        Assert.Equal("NVIDIA", AdminGraphicsCard.OutOfReach(Local([Card("amd", "no_permission"), Card("intel", "no_permission"), Card("nvidia", "no_permission")])));
    }

    [Fact]
    public void NothingIsSaidWhereTheCardIsNotTheReason()
    {
        Assert.Null(AdminGraphicsCard.OutOfReach(Local(null)));
        Assert.Null(AdminGraphicsCard.OutOfReach(Local([])));
        Assert.Null(AdminGraphicsCard.OutOfReach(Local([Card("intel", "available")])));
        Assert.Null(AdminGraphicsCard.OutOfReach(Local([Card("matrox", "not_shared")])));
        Assert.Null(AdminGraphicsCard.OutOfReach(Local([Card("intel", "not_shared")], Probe("vaapi", verified: true))));
        var node = Local([Card("intel", "not_shared")]); node.Source = "transcode_node";
        Assert.Null(AdminGraphicsCard.OutOfReach(node));
        var resolved = Local([Card("intel", "not_shared")]); resolved.Resolved = "qsv";
        Assert.Null(AdminGraphicsCard.OutOfReach(resolved));
    }

    [Fact]
    public void AFailedCheckCountsUnlessThatVendorsCardWasOnlyHalfHandedOver()
    {
        // NVIDIA's check failed because its card is not shared: say that.
        Assert.Equal("NVIDIA", AdminGraphicsCard.OutOfReach(Local([Card("nvidia", "not_shared")], Probe("nvenc"))));
        // It has another card within reach, or the failed check is another vendor's: the check failed.
        Assert.Null(AdminGraphicsCard.OutOfReach(Local([Card("nvidia", "not_shared"), Card("nvidia", "available")], Probe("nvenc"))));
        Assert.Null(AdminGraphicsCard.OutOfReach(Local([Card("nvidia", "not_shared")], Probe("qsv"))));
        // A VA-API check belongs to the card at its device's address, when that is known.
        var known = Local([Card("amd", "no_permission", "0000:03:00.0")], Probe("vaapi", device: "/dev/dri/renderD128"));
        known.RenderDeviceDetails = [new() { Path = "/dev/dri/renderD128", PciAddress = "0000:03:00.0" }];
        Assert.Equal("AMD", AdminGraphicsCard.OutOfReach(known));
        known.RenderDeviceDetails = null;
        Assert.Null(AdminGraphicsCard.OutOfReach(known));
    }
}
