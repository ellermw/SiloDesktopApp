using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin;

internal static partial class AdminUserResourcesNativeFixture
{
    /// <summary>Live stream limits on the access group editor: left out and never sent against an older server, set under the total on a newer one.</summary>
    private static async Task LiveStreamGroupsAsync(Context c)
    {
        var s = c.Server;
        await ScenarioAsync(c, "groups: live stream limits", async () =>
        {
            s.Reset();
            await c.OpenAsync(AdminRouteRequest.AccessGroup("3"), "Group editor");
            await Until(() => All(c.Frame).OfType<AdminAccessGroupsPage>().Any() && Has(c.Groups, "GroupStreams"), "editor rendered");
            Check(HasText(c.Groups, "Total streams") && HasText(c.Groups, "Video transcoding streams"), "the streams section uses the official names on every server");
            Check(!Has(c.Groups, "GroupLiveStreams") && !HasText(c.Groups, "Live stream sources"), "a group without live stream limits shows none");

            s.Reset();
            s.Group("3")["max_streams"] = 3; s.Group("3")["max_transcodes"] = 5; s.Group("3")["conditional_live_streams"] = 2;
            await c.OpenAsync(AdminRouteRequest.AccessGroup("3"), "Group editor with live stream limits");
            await Until(() => All(c.Frame).OfType<AdminAccessGroupsPage>().Any() && Has(c.Groups, "GroupLiveStreams"), "editor rendered with live stream limits");
            var mode = Find<ComboBox>(c.Groups, "GroupLiveStreams"); var count = Find<TextBox>(c.Groups, "GroupLiveStreamsCount");
            Check((mode.SelectedItem as ComboBoxItem)?.Content as string == "Up to" && count.Text == "2", "the stored standard live streams are shown");
            Check(HasText(c.Groups, "Live stream sources") && HasText(c.Groups, "How many each member can play at once"), "the live row sits under its own heading");
            Check(HasText(c.Groups, "Total streams is 3, so no more than that can play."), "a video limit above the total says so");
            Check(!Find<Button>(c.Groups, "GroupSave").IsEnabled, "an untouched editor with live stream limits cannot save");

            FrameworkElement Section()
            {
                DependencyObject? element = Find<TextBox>(c.Groups, "GroupStreams");
                while (element != null && element is not Border { CornerRadius.TopLeft: 16 }) element = VisualTreeHelper.GetParent(element);
                return (FrameworkElement)element!;
            }
            bool Shown(FrameworkElement element)
            {
                for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
                    if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
                return true;
            }
            void Inside(string width)
            {
                var section = Section(); section.UpdateLayout();
                foreach (var control in All(section).OfType<Control>().Where(item => item is TextBox or ComboBox or ToggleSwitch && item.ActualWidth > 0 && Shown(item)))
                {
                    var left = control.TransformToVisual(section).TransformPoint(new(0, 0)).X;
                    Check(left >= -0.5 && left + control.ActualWidth <= section.ActualWidth + 0.5, width + ": every stream limit control stays inside its section");
                }
            }
            Section().StartBringIntoView(); await Task.Delay(250);
            Inside("1440");
            await CaptureAsync(Section(), "admin-group-stream-limits.png");
            c.Window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(560, 900)); await Task.Delay(300);
            Inside("560");
            await CaptureAsync(Section(), "admin-group-stream-limits-560.png");
            c.Window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900)); await Task.Delay(300);

            var videoSwitch = Find<ToggleSwitch>(c.Groups, "GroupVideoTranscode");
            videoSwitch.IsOn = false;
            await Until(() => !Shown(Find<TextBox>(c.Groups, "GroupTranscodes")), "the video count is shown only while video transcoding is allowed");
            videoSwitch.IsOn = true;
            await Until(() => Shown(Find<TextBox>(c.Groups, "GroupTranscodes")), "and returns with it");
            mode.SelectedIndex = 0;
            await Until(() => count.Visibility == Visibility.Collapsed && Find<Button>(c.Groups, "GroupSave").IsEnabled, "Not allowed needs no number and is an edit");
            Click(Find<Button>(c.Groups, "GroupSave"));
            await Until(() => Has(c.Groups, "GroupCard_3"), "saved");
            var body = JsonNode.Parse(s.Last("PUT", GroupsPath + "/3")!.Body)!.AsObject();
            Check(body.Count == AdminAccessGroupBody.Keys.Count + 1 && body["conditional_live_streams"]!.GetValue<long>() == 0 && body["max_transcodes"]!.GetValue<int>() == 5,
                "the save carries the standard live streams beside the official fields");
        });

        foreach (var partialSave in new[] { false, true })
        {
            await ScenarioAsync(c, "groups: member move after " + (partialSave ? "partial save" : "conflict reload"), async () =>
            {
                s.Reset();
                const string key = AdminAccessGroupBody.LiveStreams;
                s.Group("2")[key] = -1; s.Group("3")[key] = -1;
                await c.OpenAsync(AdminRouteRequest.AccessGroup("3"), "Group editor with unlimited live streams");
                await Until(() => Has(c.Groups, "GroupMember_9") && Has(c.Groups, "GroupLiveStreams"), "members and live policy ready");
                if (partialSave)
                {
                    Find<ComboBox>(c.Groups, "GroupLiveStreams").SelectedIndex = 0;
                    SelectTag(Find<ComboBox>(c.Groups, "GroupApproval"), "auto");
                    s.Fail("PUT", "/api/v2/admin/request-groups/3/limit", 422, ProblemBody("Limit rejected."));
                    Click(Find<Button>(c.Groups, "GroupSave"));
                    await Until(() => HasText(c.Groups, "Limit rejected."), "group saved but request limit failed");
                }
                else
                {
                    await SetTextAsync(Find<TextBox>(c.Groups, "GroupName"), "Renamed");
                    s.Group("3")[key] = 0; s.TouchGroup("3");
                    Click(Find<Button>(c.Groups, "GroupSave"));
                    await Until(() => c.Groups.Session.NeedsReview, "rename conflicted");
                    Click(Find<Button>(c.Groups, "GroupReloadKeepDraft"));
                    await Until(() => Find<ComboBox>(c.Groups, "GroupLiveStreams").SelectedIndex == 0 && Find<Button>(c.Groups, "GroupAddMembers").IsEnabled, "reload adopts the restriction");
                    Check(Find<TextBox>(c.Groups, "GroupName").Text == "Renamed", "reload preserves the pending rename");
                }
                await OpenDialogAsync(c, () => Find<Button>(c.Groups, "GroupAddMembers"), "pick a member from Family");
                Find<CheckBox>(Dialog(c.Frame)!, "GroupAddUser_7").IsChecked = true; Click(Primary(Dialog(c.Frame)!));
                await Until(() => NativeDialogs.IsRealized(Dialog(c.Frame)) && HasText(Dialog(c.Frame)!, "Standard live streams"), "confirmation uses the persisted group policy");
                Check(HasText(Dialog(c.Frame)!, "Not allowed"), "the move names the new restriction");
                s.Group("2")[key] = 1; s.TouchGroup("2");
                Click(Primary(Dialog(c.Frame)!));
                await Until(() => HasText(c.Groups, "Review the move again"), "a change during confirmation requires another review");
                await Until(() => Find<Button>(c.Groups, "GroupDiscard").IsEnabled, "the stopped move releases the editor");
                Check(s.Count("PUT", "/api/v2/admin/users/7") == 0, "no move under a stale confirmation");
                Click(Find<Button>(c.Groups, "GroupDiscard"));
            });
        }
    }
}
