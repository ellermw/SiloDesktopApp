using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

/// <summary>
/// The way into the device approval page. A browser user types the official /activate address
/// (web/src/pages/ActivateDevice.tsx); the desktop has no address bar, so Connect Apps and Signed-in sessions offer it.
/// </summary>
public sealed partial class SettingsPage
{
    // Session cards rebuild several times per load. Share the read, but never cache a transport failure.
    private sealed record ApprovalCapability(string Server, long Started, Task<bool?> Read);
    private ApprovalCapability? _deviceApproval;
    private sealed record DeviceApprovalOrigin(string Section);

    private ApprovalCapability DeviceApprovalCapability(string server)
    {
        var now = Environment.TickCount64;
        if (_deviceApproval is { } known && known.Server == server &&
            (!known.Read.IsCompleted || (known.Read.Result.HasValue && now - known.Started < 30_000))) return known;
        return _deviceApproval = new ApprovalCapability(server, now, ReadAsync());

        async Task<bool?> ReadAsync()
        {
            try { return DeviceActivation.CanApproveHere(await App.Services.GetRequiredService<AuthApi>().GetDeviceLoginCapabilityAsync(server)); }
            catch (Exception) { return null; }
        }
    }

    // On Back the activation entry is now on Forward, including after any number of Forward/Back trips.
    private static string? DeviceApprovalReturnSection(Frame frame) =>
        (frame.ForwardStack.LastOrDefault()?.Parameter as DeviceApprovalOrigin)?.Section;

    private Button DeviceApprovalButton(string section)
    {
        var button = new Button { Content = L("native.auth.activate.entry", "Sign in a TV or app"), HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(button, "SignInDevice");
        button.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<ActivateDevicePage>(new DeviceApprovalOrigin(section));
        return button;
    }

    private async Task ShowWhenDeviceApprovalIsAvailableAsync(Button button, Func<bool> current)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var owner = client.CaptureContext();
        var capability = DeviceApprovalCapability(owner.BaseUrl);
        if (await capability.Read == true && ReferenceEquals(_deviceApproval, capability) && client.IsCurrentContext(owner) && current())
            button.Visibility = Visibility.Visible;
    }
}
