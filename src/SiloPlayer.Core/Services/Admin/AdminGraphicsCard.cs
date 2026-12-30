using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the hardware check says about a graphics card of this machine that Silo cannot use (official <c>readGraphicsCard</c>).</summary>
public static class AdminGraphicsCard
{
    // Silo's own order when it picks a card, then the quickest fix first.
    private static readonly string[] VendorOrder = ["nvidia", "intel", "amd"];
    private static readonly string[] AccessOrder = ["not_shared", "no_permission", "no_driver"];

    /// <summary>
    /// The vendor of a card the machine has and Silo cannot reach, or null where that is not the reason nothing was found: another machine or a
    /// setting decides it, a card within reach failed its check, or the server tells of no card.
    /// </summary>
    public static string? OutOfReach(AdminPlaybackHardware hardware)
    {
        var backends = hardware.DetectedBackends ?? [];
        if (hardware.Resolved != "none" || hardware.Source != "local" || backends.Any(backend => backend.Verified)) return null;
        var cards = hardware.HostGpus?.Where(card => !string.IsNullOrWhiteSpace(card?.Access)).ToArray() ?? [];
        var blocked = cards.Where(card => card.Access != "available").ToArray();
        // A card can fail its check because it was only half handed over: NVIDIA's needs more than its /dev/dri device. What is missing says more
        // then, unless the vendor has another card here that could have been the one.
        bool HalfShared(string? vendor) => vendor != null && blocked.Any(card => card.Vendor == vendor) && !cards.Any(card => card.Vendor == vendor && card.Access == "available");
        if (backends.Any(backend => !backend.Skipped && !HalfShared(VendorOf(hardware.RenderDeviceDetails, cards, backend)))) return null;
        return blocked.Where(card => VendorOrder.Contains(card.Vendor))
            // An access this build does not know still means Silo cannot use the card.
            .OrderBy(card => Math.Max(0, Array.IndexOf(AccessOrder, card.Access))).ThenBy(card => Array.IndexOf(VendorOrder, card.Vendor))
            .Select(card => card.Vendor switch { "nvidia" => "NVIDIA", "intel" => "Intel", _ => "AMD" }).FirstOrDefault();
    }

    /// <summary>Whose card a backend runs on, when that is certain.</summary>
    private static string? VendorOf(AdminPlaybackDevice[]? devices, AdminPlaybackHostGpu[] cards, AdminPlaybackBackend backend)
    {
        if (backend.Backend == "nvenc") return "nvidia";
        if (backend.Backend == "qsv") return "intel";
        if (backend.Backend != "vaapi") return null;
        var path = string.IsNullOrEmpty(backend.Device) ? backend.Devices?.FirstOrDefault() : backend.Device;
        var address = devices?.FirstOrDefault(device => device.Path == path)?.PciAddress;
        return string.IsNullOrEmpty(address) ? null : cards.FirstOrDefault(card => card.PciAddress == address)?.Vendor;
    }
}
