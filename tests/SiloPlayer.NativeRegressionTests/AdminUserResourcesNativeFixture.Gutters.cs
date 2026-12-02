using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin;

/// <summary>
/// Scrollbar gutters, second round: the Devices page's device list and profile tab strip, and the access group member dialogs (Add users,
/// Move confirmation). Each is made to overflow with synthetic data a real server can hold (a large fleet, many profiles on one device, many
/// accounts, a short window), then checked at default and Extra Large text: nothing meets its bar at either end, nothing is cut, a dialog
/// scrolls in one place only and keeps its buttons outside that place.
/// </summary>
internal static partial class AdminUserResourcesNativeFixture
{
    private static async Task GuttersAsync(Context c)
    {
        var s = c.Server;
        await ScenarioAsync(c, "gutters: the device list scrolls clear of its bar", async () =>
        {
            s.Reset();
            var template = s.Devices.OfType<JsonObject>().First(device => device["device_id"]!.GetValue<string>() == "desktop");
            for (var i = 0; i < 30; i++)
            {
                var extra = (JsonObject)template.DeepClone(); extra["device_id"] = $"extra{i:00}"; extra["device_name"] = $"Synthetic Laptop {i:00}"; s.Devices.Add(extra);
            }
            c.Window.AppWindow.ResizeClient(new(1440, 900));
            await c.OpenAsync(new AdminRouteRequest(AdminRoute.Devices), "Devices (large fleet)");
            await Until(() => All(c.Frame).OfType<AdminDevicesPage>().Any() && Has(c.Devices, "DeviceGroup_u:7"), "the large fleet is listed");
            Click(Find<Button>(c.Devices, "DeviceGroup_u:7")); await Until(() => Has(c.Devices, "Device_7_extra29"), "the large group is open");
            ScrollViewer List() => (ScrollViewer)typeof(AdminDevicesPage).GetField("_listScroll", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(c.Devices)!;
            await ScrollbarGutterSurfaces.OverflowAsync(List, List(), "Admin device list, 1440x900", c.Frame, "gutter-admin-device-list");
        });

        await ScenarioAsync(c, "gutters: the profile tab strip scrolls clear of its bar", async () =>
        {
            s.Reset();
            var device = s.Devices.OfType<JsonObject>().First(item => item["device_id"]!.GetValue<string>() == "desktop");
            var profiles = new JsonArray();
            for (var i = 0; i < 10; i++)
                profiles.Add(new JsonObject { ["profile_id"] = i == 0 ? "p7" : $"px{i}", ["profile_name"] = i == 0 ? "Alex" : $"Synthetic Profile {i}", ["last_updated"] = device["last_updated"]!.DeepClone() });
            device["profiles"] = profiles; device["profile_count"] = 10;
            c.Window.AppWindow.ResizeClient(new(1440, 900));
            await c.OpenAsync(AdminRouteRequest.Device("7", "desktop"), "Device detail (ten profiles)");
            await Until(() => All(c.Frame).OfType<AdminDevicesPage>().Any() && Has(c.Devices, "DeviceProfileTab_px9"), "all ten profile tabs are shown");
            ScrollViewer Strip() => ScrollbarGutterSurfaces.Ancestor<ScrollViewer>(Find<ToggleButton>(c.Devices, "DeviceProfileTab_p7"))!;
            try
            {
                foreach (var size in ScrollbarGutterSurfaces.Sizes)
                {
                    ScrollbarGutterProbe.TextSize(c.Devices, size);
                    var strip = Strip(); strip.UpdateLayout(); await Task.Delay(200);
                    strip.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .1 }); await Task.Delay(300);
                    strip.ChangeView(0, null, null, true); await Task.Delay(150);
                    var at = $"Admin device profile tabs, 1440x900, {size}";
                    await ScrollbarGutterProbe.OverflowAsync(strip, false, at);
                    strip.ChangeView(strip.ScrollableWidth / 2, null, null, true); await Task.Delay(200); ScrollbarGutterProbe.ShowBars(strip);
                    await CaptureAsync(c.Frame, $"gutter-admin-device-tabs-{size}.png");
                }
            }
            finally { ScrollbarGutterProbe.TextSize(c.Devices, "default"); }
        });

        await ScenarioAsync(c, "gutters: the Add users dialog scrolls once, clear of its bar", async () =>
        {
            s.Reset();
            for (var i = 0; i < 24; i++)
                s.Users.Add(new JsonObject { ["id"] = $"{100 + i}", ["username"] = $"synthetic-account-{i:00}", ["email"] = "", ["role"] = "user", ["access_group_id"] = "2", ["requests_allowed"] = null });
            c.Window.AppWindow.ResizeClient(new(1440, 900));
            await c.OpenAsync(AdminRouteRequest.AccessGroup("3"), "Group editor (many accounts)");
            await Until(() => All(c.Frame).OfType<AdminAccessGroupsPage>().Any() && Has(c.Groups, "GroupMember_9"), "members listed");
            await OpenDialogAsync(c, () => Find<Button>(c.Groups, "GroupAddMembers"), "add users dialog opened");
            var dialog = Dialog(c.Frame)!; await Until(() => Has(dialog, "GroupAddUser_123"), "every eligible account is listed");
            await DialogOverflowAsync(dialog, "Group Add users, 1440x900", "gutter-admin-group-add-users");
            await CloseDialogAsync(c.Frame, "add users dialog closed");
        });

        await ScenarioAsync(c, "gutters: the Move confirmation scrolls once, clear of its bar", async () =>
        {
            s.Reset();
            c.Window.AppWindow.ResizeClient(new(1440, 900));
            await c.OpenAsync(AdminRouteRequest.AccessGroup("3"), "Group editor (move)");
            await Until(() => All(c.Frame).OfType<AdminAccessGroupsPage>().Any() && Has(c.Groups, "GroupMember_9"), "members listed");
            Find<CheckBox>(c.Groups, "GroupMember_9").IsChecked = true; Find<CheckBox>(c.Groups, "GroupMember_10").IsChecked = true;
            SelectTag(Find<ComboBox>(c.Groups, "GroupMoveTarget"), "2");
            // A short window: the confirmation's list of changes is taller than the room the dialog has.
            c.Window.AppWindow.ResizeClient(new(1440, 400)); await Task.Delay(400);
            try
            {
                await OpenDialogAsync(c, () => Find<Button>(c.Groups, "GroupMoveMembers"), "move confirmation opened");
                await DialogOverflowAsync(Dialog(c.Frame)!, "Group Move confirmation, 1440x400", "gutter-admin-group-move");
                await CloseDialogAsync(c.Frame, "move confirmation closed");
            }
            finally { c.Window.AppWindow.ResizeClient(new(1440, 900)); await Task.Delay(300); }
        });

        await ScenarioAsync(c, "gutters: a save dialog (History Import Add source) scrolls once, clear of its bar", async () =>
        {
            s.Reset();
            c.Window.AppWindow.ResizeClient(new(1440, 900));
            await c.OpenAsync(new AdminRouteRequest(AdminRoute.HistoryImport).WithQuery("source", "3"), "History Import (save dialog)");
            await Until(() => All(c.Frame).OfType<AdminHistoryImportPage>().Any() && Has(c.History, "ImportAddSource"), "page ready");
            // A short window: the Plex form (its limits and sign-in fields) is taller than the room the dialog has.
            c.Window.AppWindow.ResizeClient(new(1440, 480)); await Task.Delay(400);
            try
            {
                await OpenDialogAsync(c, () => Find<Button>(c.History, "ImportAddSource"), "add dialog opened");
                var dialog = Dialog(c.Frame)!;
                var sourceType = Find<ComboBox>(dialog, "ImportSourceType");
                var body = (ScrollViewer)dialog.Content;
                ScrollbarGutterSurfaces.Fits(body, 0, "History Import Add source, Jellyfin, 1440x480");
                SelectTag(sourceType, "plex");
                await Until(() => Has(dialog, "ImportPlexUser"), "the Plex sign-in fields are shown");
                await DialogOverflowAsync(dialog, "History Import Add source, 1440x480", "gutter-admin-save-dialog");
                SelectTag(sourceType, "jellyfin");
                await Until(() => body.ScrollableHeight <= .5 && body.Padding.Right == 0
                    && Math.Abs(body.ViewportWidth - body.ActualWidth) < .5, "the gutter clears when the form fits again");
                ScrollbarGutterSurfaces.Fits(body, 0, "History Import Add source, back to Jellyfin, 1440x480");
                await CloseDialogAsync(c.Frame, "add dialog closed");
            }
            finally { c.Window.AppWindow.ResizeClient(new(1440, 900)); await Task.Delay(300); }
        });
    }

    /// <summary>The dialog's body overflows, scrolls in one place only, nothing meets its bar or is cut, and its buttons stay reachable.</summary>
    private static async Task DialogOverflowAsync(ContentDialog dialog, string label, string name)
    {
        var commands = ScrollbarGutterSurfaces.Commands(dialog);
        await ScrollbarGutterSurfaces.OverflowAsync(() => (ScrollViewer)dialog.Content, dialog, label, dialog, name, (viewer, at) =>
        {
            ScrollbarGutterSurfaces.Reachable(commands, viewer, at);
            var scrolling = ScrollbarGutterProbe.Descendants(dialog).OfType<ScrollViewer>()
                .Where(item => item.Name != "ContentElement" && item.ScrollableHeight > .5 && item.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled).ToList();
            Program.Log($"TRACE {at}: scrolling places {string.Join(", ", scrolling.Select(item => $"{(item.Name.Length > 0 ? item.Name : "body")} {item.ScrollableHeight:0.#}px"))}.");
            ScrollbarGutterProbe.Require(scrolling.Count == 1 && ReferenceEquals(scrolling[0], viewer), $"{at}: the dialog scrolls once, in its body ({scrolling.Count} places scroll)");
        });
    }
}
