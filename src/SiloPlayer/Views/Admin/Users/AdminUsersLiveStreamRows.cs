using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUsersFormKit;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

/// <summary>Standard live streams of an account: Default or Custom, and for Custom not allowed, unlimited or up to a number.</summary>
internal sealed class LiveCountAccessRow : AccessRow
{
    private readonly AdminLiveStreamCountBox _count;
    private readonly long? _inherited;

    /// <summary>What a Custom value holds now.</summary>
    internal long Count => _count.Value;

    internal LiveCountAccessRow(string label, string description, string id, JsonNode? start, long? inherited, Action raise, bool enabled = true)
    {
        Fields = [AdminLiveStreamLimits.Standard]; Raise = raise; _inherited = inherited;
        var initial = start is JsonValue value && SiloPlayer.Core.Services.Admin.Users.UserJson.TryInteger(value, out var count) ? count : (long?)null;
        _count = new AdminLiveStreamCountBox(label, id + "Value", initial ?? inherited ?? AdminLiveStreamLimits.Unlimited);
        _count.Changed += () => Raise();
        _count.Enabled = enabled;
        Segment = new(label, id, inherited == null ? null : AdminLiveStreamCountBox.Format(inherited.Value), initial != null, custom =>
        {
            if (custom) _count.Set(_inherited ?? AdminLiveStreamLimits.Unlimited);
            Raise();
        }, _count.Content, enabled);
        Row = EditRow(label, description, Segment.Content, id: id + "Row");
    }

    internal override bool Valid => true;
    internal override JsonNode?[] Values() => [Segment.Custom ? JsonValue.Create(_count.Value) : null];
}

/// <summary>A number the account always holds itself (reserved live streams, live stream priority): a box, without Default or Custom.</summary>
internal sealed class WholeNumberAccessRow : AccessRow
{
    private readonly AdminWholeNumberBox _box;

    internal long Number => _box.Value;

    internal WholeNumberAccessRow(string label, string description, string id, string field, long start, long max, Action raise, bool enabled = true)
    {
        Fields = [field]; Raise = raise;
        _box = new AdminWholeNumberBox(label, id + "Value", start, 0, max);
        _box.Changed += () => Raise();
        _box.Box.IsEnabled = enabled;
        Row = EditRow(label, description, _box.Box, id: id + "Row");
    }

    internal override bool Valid => true;
    internal override JsonNode?[] Values() => [JsonValue.Create(_box.Value)];
}

/// <summary>
/// How the Playback card groups its rows (official <c>PlaybackCard</c>): Streams, with the live streams that count toward the total set in under a line,
/// then Quality and bitrate. Shared by the card and its edit form; only the side padding differs.
/// </summary>
internal static class PlaybackRowGroups
{
    internal static Border Title(string key, double side, bool first = false)
    {
        var title = Text(AdminLiveStreamLimitsText.T(key), 12); title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level4);
        return new Border { Child = title, Padding = new(side, first && side <= 0 ? 4 : 16, side, 4), BorderThickness = new(0, first ? 0 : 1, 0, 0), BorderBrush = Tint("BorderBrush", 0.5) };
    }

    /// <summary>The live streams: a line at the left under the total they count toward.</summary>
    internal static Border WithinTotal(IEnumerable<FrameworkElement> rows, double side)
    {
        var stack = new StackPanel();
        var title = Text(AdminLiveStreamLimitsText.T("headingLive"), 12); title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level5);
        stack.Children.Add(new Border { Child = title, Padding = new(side > 0 ? side : 16, 12, side, 4) });
        foreach (var row in rows)
        {
            // In the edit form the rows have no side padding of their own, so they are set off from the line.
            if (side <= 0 && row is Border border) border.Padding = new(16, border.Padding.Top, 0, border.Padding.Bottom);
            stack.Children.Add(row);
        }
        var block = new Border { Child = stack, Margin = new(side + 8, 0, 0, 8), BorderThickness = new(1, 0, 0, 0), BorderBrush = Brush("BorderBrush") };
        AutomationProperties.SetAutomationId(block, side > 0 ? "UsersLiveStreams" : "AccessLiveStreams");
        return block;
    }

    /// <summary>The edit form's order: Total streams, the live streams under it, the transcoding rows, then quality and bitrate.</summary>
    internal static void Arrange(StackPanel root, IReadOnlyList<AccessRow> rows)
    {
        AccessRow? Row(string field) => rows.FirstOrDefault(row => row.Fields[0] == field);
        void Add(string field) { if (Row(field) is { } row) root.Children.Add(row.Row); }
        root.Children.Add(Title("headingStreams", 0, first: true));
        Add("max_streams");
        var live = new[] { AdminLiveStreamLimits.Standard, AdminLiveStreamLimits.Reserved, AdminLiveStreamLimits.Priority }
            .Select(Row).Where(row => row != null).Select(row => (FrameworkElement)row!.Row).ToArray();
        if (live.Length > 0) root.Children.Add(WithinTotal(live, 0));
        Add("transcode_allowed"); Add("audio_transcode_allowed");
        root.Children.Add(Title("headingQuality", 0));
        Add("max_playback_quality"); Add("max_remote_stream_bitrate_kbps"); Add("max_local_stream_bitrate_kbps");
    }
}
