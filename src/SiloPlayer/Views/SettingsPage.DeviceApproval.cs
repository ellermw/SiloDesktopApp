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
    // One answer per server, shared by both sections while it is asked.
    private (string Server, Task<bool> Read)? _deviceApproval;
    private string? _deviceApprovalReturnSection;

    private Task<bool> DeviceApprovalAvailableAsync()
    {
        var server = App.Services.GetRequiredService<SiloApiClient>().BaseUrl;
        if (_deviceApproval is { } known && known.Server == server) return known.Read;
        var read = ReadAsync();
        _deviceApproval = (server, read);
        return read;

        // A server without pairing, or one that cannot be asked right now, offers no entry.
        async Task<bool> ReadAsync()
        {
            try { return DeviceActivation.CanApproveHere(await App.Services.GetRequiredService<AuthApi>().GetDeviceLoginCapabilityAsync(server)); }
            catch (Exception) { return false; }
        }
    }

    // A new visit asks again after a refusal or a failed read.
    private void ForgetUnavailableDeviceApproval()
    {
        if (_deviceApproval is { } known && known.Read.IsCompletedSuccessfully && !known.Read.Result) _deviceApproval = null;
    }

    private Button DeviceApprovalButton(string section)
    {
        var button = new Button { Content = L("native.auth.activate.entry", "Sign in a TV or app"), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(button, "SignInDevice");
        button.Click += (_, _) =>
        {
            _deviceApprovalReturnSection = section;
            App.Services.GetRequiredService<NavigationService>().Navigate<ActivateDevicePage>();
        };
        return button;
    }

    // Beside Refresh, so the answer arriving moves nothing on the page.
    private async Task ShowWhenDeviceApprovalIsAvailableAsync(Button button)
    {
        if (await DeviceApprovalAvailableAsync()) button.Visibility = Visibility.Visible;
    }
}
