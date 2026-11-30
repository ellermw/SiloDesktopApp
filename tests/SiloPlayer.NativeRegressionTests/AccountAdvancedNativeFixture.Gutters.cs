using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Views;

// Scrollbar gutters on the Settings page (run from home-layout-baseline): the device list and the webhook event dialog.
internal static partial class AccountAdvancedNativeFixture
{
    private static async Task GuttersAsync(Frame frame, SettingsPage page, State wire)
    {
        // Device list (MaxHeight 520): one device fits with no gutter; fifteen scroll with their rows clear of the bar.
        wire.ExtraDevices = 12;
        frame.Width = 1400; await Layout(frame);
        Show(page, "Devices"); await Until(() => Buttons(page).Count(button => button.Tag is UserDevice) >= 14);
        var list = (StackPanel)page.FindName("DevicesContentHost");
        ScrollViewer Devices() => All<ScrollViewer>(list).First(scroller => scroller.MaxHeight == 520);
        var search = All<TextBox>(list).Single(box => box.PlaceholderText.StartsWith("Search "));
        search.Text = "Current workstation"; await Until(() => Buttons(list).Count(button => button.Tag is UserDevice) == 1); await Layout(frame);
        ScrollbarGutterSurfaces.Fits(Devices(), 0, "Settings device list, one device");
        search.Text = ""; await Until(() => Buttons(list).Count(button => button.Tag is UserDevice) >= 14); await Layout(frame);
        await ScrollbarGutterSurfaces.OverflowAsync(Devices, Devices(), $"Settings device list, {Buttons(list).Count(button => button.Tag is UserDevice)} devices", ScrollbarGutterSurfaces.Ancestor<Grid>(Devices())!, "gutter-settings-devices");
        // The device detail beside the list sits in the page's own vertical stack, which gives it unbounded height: it never scrolls itself.
        Click(Buttons(list).First(button => button.Tag is UserDevice { DeviceId: "current" }));
        await Until(() => All<TextBlock>(list).Any(text => text.Text == "Theme music")); await Layout(frame);
        var detail = All<ScrollViewer>(list).First(scroller => scroller.MaxHeight != 520 && All<Button>(scroller).Any(button => Equals(button.Content, "Back to devices")));
        Program.Log($"TRACE Settings device detail scroller: {detail.ActualWidth:0.#}x{detail.ActualHeight:0.#}, scrollable {detail.ScrollableHeight:0.#}, viewport {detail.ViewportHeight:0.#}.");
        Check(detail.ScrollableHeight <= .5, "The device detail scroller unexpectedly scrolls on its own");
        wire.ExtraDevices = 0;

        // Webhook event detail (MaxHeight 560): a short event fits at its 500px width with no gutter; a long one scrolls with its text
        // clear of the bar, its 500px column not cut and Close outside the scroll area.
        WebhookSyncEventLog Event(int attributes, string? body) => new()
        {
            Id = 1, ReceivedAt = DateTimeOffset.Parse("2026-11-20T12:00:00Z"), HttpStatus = 200, Outcome = attributes == 0 ? "ignored" : "applied",
            Summary = "Fixture webhook event", RequestId = "fixture-request", BodyExcerpt = body,
            ErrorMessage = attributes == 0 ? null : "The event matched more than one title, so the newest was used.",
            Attrs = attributes == 0 ? null : Enumerable.Range(1, attributes).ToDictionary(n => $"fixture_attribute_{n}", n => JsonSerializer.SerializeToElement($"Fixture attribute value {n} that runs long enough to wrap")),
        };
        async Task<ContentDialog> OpenEvent(WebhookSyncEventLog item)
        {
            _ = (Task)Invoke(page, "ShowWebhookEventDetailAsync", item)!;
            await Until(() => Read(page, "_webhookEventDialog") is ContentDialog { IsLoaded: true });
            var opened = (ContentDialog)Read(page, "_webhookEventDialog")!;
            await Until(() => ScrollbarGutterSurfaces.Commands(opened).Count > 0); await Task.Delay(200);
            return opened;
        }
        async Task CloseEvent(ContentDialog dialog) { dialog.Hide(); await Until(() => Read(page, "_webhookEventDialog") is null); }
        var dialog = await OpenEvent(Event(0, null));
        ScrollbarGutterSurfaces.Fits((ScrollViewer)dialog.Content, 0, "Webhook event detail, short event");
        await Capture(dialog, "gutter-webhook-event-fits.png");
        await CloseEvent(dialog);
        var body = string.Join("\n", Enumerable.Range(1, 30).Select(n => $"{{\"event\":\"media.scrobble\",\"line\":{n}}}"));
        dialog = await OpenEvent(Event(16, body));
        var open = dialog;
        await ScrollbarGutterSurfaces.OverflowAsync(() => (ScrollViewer)open.Content, (DependencyObject)((ScrollViewer)open.Content).Content, "Webhook event detail, long event", open,
            "gutter-webhook-event", (viewer, at) => ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(open), viewer, at));
        ((Window)frame.Tag).AppWindow.ResizeClient(new(1400, 420)); frame.UpdateLayout(); await Task.Delay(300); frame.UpdateLayout();
        ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(open), (ScrollViewer)open.Content, "Webhook event detail, 1400x420 window");
        await Capture(open, "gutter-webhook-event-420.png");
        await Layout(frame);
        await CloseEvent(open);
        Program.Log("PASS: Settings device list and webhook event detail keep clear of their scrollbars.");
    }
}
