using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminAccessGroupsPage
{
    private static string L(string key) => AdminLiveStreamLimitsText.T(key);

    /// <summary>
    /// The Concurrent streams section (official <c>StreamLimitFields</c>): the total, the live streams that count toward it set in under it, and what may be
    /// transcoded. The live row is there only for a group the server returns with it, so a server without live stream limits is sent nothing new.
    /// </summary>
    private StackPanel StreamsSection()
    {
        var streams = Stack(12); streams.Children.Add(Text(G("streams.heading"), 16));
        var transcodeHint = Text("", 12, true);
        Border? transcodes = null;
        // No more of one kind can play at once than the total allows, and the video count matters only while video transcoding is allowed.
        void Sync()
        {
            var total = DraftCount("max_streams");
            var above = AdminLiveStreamLimits.AboveTotal(DraftCount("max_transcodes"), total);
            transcodeHint.Text = above ? AdminLiveStreamLimitsText.AboveTotal(total) : L("zeroTotal");
            if (transcodes != null) transcodes.Visibility = Flag("transcode_allowed") ? Visibility.Visible : Visibility.Collapsed;
        }
        streams.Children.Add(LimitRow("GroupStreams", L("total"), Text(L("totalHint"), 12, true), "max_streams", Sync));
        if (_draft!.ContainsKey(AdminAccessGroupBody.LiveStreams)) streams.Children.Add(LiveStreamsBlock());
        streams.Children.Add(ToggleRow(G("streams.videoTranscode"), G("streams.videoTranscodeDescription"), Flag("transcode_allowed"), value => { Edit("transcode_allowed", value); Sync(); }, true, "GroupVideoTranscode"));
        transcodes = LimitRow("GroupTranscodes", L("video"), transcodeHint, "max_transcodes", Sync);
        streams.Children.Add(transcodes);
        streams.Children.Add(ToggleRow(G("streams.audioTranscode"), G("streams.audioTranscodeDescription"), Flag("audio_transcode_allowed"), value => Edit("audio_transcode_allowed", value), true, "GroupAudioTranscode"));
        Sync();
        return streams;
    }

    private long DraftCount(string key) => _draft.Count(key);

    private static Border Bordered(UIElement child) =>
        new() { Child = child, Padding = new(12, 10, 12, 10), CornerRadius = new(8), BorderThickness = new(1), BorderBrush = Brush("BorderBrush") };

    private static StackPanel RowCopy(string label, TextBlock hint)
    {
        var copy = Stack(2); copy.VerticalAlignment = VerticalAlignment.Center;
        var name = Text(label, 14); name.FontWeight = FontWeights.Medium; copy.Children.Add(name); copy.Children.Add(hint);
        return copy;
    }

    /// <summary>
    /// A limit in a bordered row, beside the switches it is listed with. A whole number of at least 0 (0 is unlimited): typing that is not a number is not
    /// taken and an emptied box reads as 0. A stored value stays as stored until edited.
    /// </summary>
    private Border LimitRow(string id, string label, TextBlock hint, string key, Action changed)
    {
        var box = Id(new TextBox { Text = Raw(key), Width = 96, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } } }, id);
        AutomationProperties.SetName(box, label);
        var last = box.Text; var syncing = false;
        box.TextChanged += (_, _) =>
        {
            if (syncing) return;
            var raw = box.Text;
            if (raw.Length == 0) { syncing = true; box.Text = "0"; box.SelectAll(); syncing = false; last = "0"; Edit(key, 0); changed(); return; }
            if (raw.Any(c => c is < '0' or > '9') || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) { syncing = true; box.Text = last; box.SelectionStart = last.Length; syncing = false; return; }
            last = raw; Edit(key, number); changed();
        };
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(RowCopy(label, hint)); Grid.SetColumn(box, 1); row.Children.Add(box);
        return Bordered(row);
    }

    /// <summary>The standard live streams each member gets, indented under the total they count toward.</summary>
    private Border LiveStreamsBlock()
    {
        var label = L("conditional");
        var count = new AdminLiveStreamCountBox(label, "GroupLiveStreams", DraftCount(AdminAccessGroupBody.LiveStreams));
        count.Changed += () =>
        {
            Edit(AdminAccessGroupBody.LiveStreams, count.Value);
            UpdateLiveStreamsNote();
        };
        var control = count.Content; control.VerticalAlignment = VerticalAlignment.Center;
        var row = Bordered(new AdminUsersUi.SplitRow(RowCopy(label, Text(L("conditionalMemberHelp"), 12, true)), control) { MinStart = 240, Gap = 16, RowGap = 8, CenterVertically = true });
        var title = Text(L("headingLive"), 12); title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        var stack = Stack(12); stack.Children.Add(title); stack.Children.Add(row);
        var block = new Border { Child = stack, Margin = new(16, 0, 0, 0), Padding = new(20, 0, 0, 0), BorderThickness = new(1, 0, 0, 0), BorderBrush = Brush("BorderBrush") };
        return Id(block, "GroupLiveStreamsBlock");
    }
}
