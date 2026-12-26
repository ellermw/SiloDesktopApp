using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.DirectConnections;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>
/// What the interface shows for direct connections: the Settings "Connection path" row and its status line, the stats-overlay
/// "Connection" row, and the "Switch to Automatic" action of a <c>direct_only</c> stop. Every text here is fixed wording or a
/// catalog string; none carries a URL, token or other value of the service.
/// </summary>
public static class DirectConnectionPresentation
{
    public const string LabelKey = "settingsManifest.playback.connection_path.label";
    public const string AutomaticKey = "settingsManifest.playback.connection_path.option.automatic";
    public const string DirectOnlyKey = "settingsManifest.playback.connection_path.option.direct_only";
    public const string DeviceLimitKey = "error.direct_device_limit";

    // Desktop-only wording: the catalog has no key for these. The catalog description of the setting
    // ("Direct only still uses the local network connection when one is available.") is not shown: the desktop has no
    // local-network route, so it would be false here.
    public const string Description =
        "Automatic uses a direct connection when one is available and the regular connection otherwise. Direct only never uses the regular connection.";
    public const string ReadyText = "Direct connection ready";
    public const string SettingUpText = "Setting up a direct connection…";
    public const string NotOnServerText = "Direct connections are not available on this server";
    public const string NeedsHttpsText = "Direct connections need an https server address";
    public const string AnotherWindowText = "Another Silo window is using the direct connection";
    public const string StoppedText = "The direct connection stopped working. Restart Silo to try again.";
    public const string NotAvailableText = "Direct connection not available";
    public const string OverlayLabel = "Connection";
    public const string SwitchToAutomaticText = "Switch to Automatic";
    /// <summary>The detail of a <c>direct_only</c> stop on a surface that has no action to offer (the shell's start error).</summary>
    public const string NoActionDetail =
        "Direct connection unavailable. Change Connection path to Automatic in Settings to use the regular connection.";

    /// <summary>The two options, in order: wire value, catalog key, English fallback.</summary>
    public static readonly IReadOnlyList<(string Value, string Key, string English)> Options =
    [
        (DirectConnectionValues.PathAutomatic, AutomaticKey, "Automatic"),
        (DirectConnectionValues.PathDirectOnly, DirectOnlyKey, "Direct only"),
    ];

    /// <summary>
    /// Show the setting after a capability document, or while a saved Direct only choice can block playback
    /// on the signed-in server before the first successful read.
    /// </summary>
    public static bool Applies(DirectConnectionStatus? status) => status is { ServerSupport: true } or
        { ServerSupport: null, ServerUrl: { Length: > 0 }, ConnectionPath: DirectConnectionValues.PathDirectOnly };

    public static bool Applies(DirectMediaRouting? routing) => Applies(routing?.Service?.Status);

    /// <summary>The status line under the Settings row, from the service's state and reason.</summary>
    public static string StatusText(DirectConnectionStatus status) => status.ServerSupport == null ? NotAvailableText : status.State switch
    {
        DirectConnectionState.Enrolled => ReadyText,
        DirectConnectionState.Starting or DirectConnectionState.Enrolling => SettingUpText,
        DirectConnectionState.DeviceLimit =>
            AppStrings.Get(DeviceLimitKey, fallback: "This account has reached its limit of devices for direct connections."),
        DirectConnectionState.Unstable => StoppedText,
        DirectConnectionState.Off => status.Reason switch
        {
            "disabled" or "not_configured" or "not_allowed" => NotOnServerText,
            "insecure_server" => NeedsHttpsText,
            "another_instance" => AnotherWindowText,
            _ => NotAvailableText,
        },
        _ => NotAvailableText,
    };

    /// <summary>The stats overlay's "Connection" value: the path label while direct connections apply, otherwise empty (no row).</summary>
    public static string OverlayValue(DirectMediaRouting? routing, string? pathLabel)
        => Applies(routing) && !string.IsNullOrEmpty(pathLabel) ? pathLabel : "";

    /// <summary>A retryable <c>direct_only</c> stop offers "Switch to Automatic" next to Retry.</summary>
    public static bool OffersSwitchToAutomatic(string? terminalReason, bool canRetry)
        => canRetry && terminalReason == DirectMediaRouting.DirectOnlyUnavailableReason;
}
