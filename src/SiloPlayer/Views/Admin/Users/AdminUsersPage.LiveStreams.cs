using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    /// <summary>What video transcoding comes to for the account: no more than the total of all streams.</summary>
    private static AdminUserVideoTranscoding VideoWithinTotal(JsonObject? effective) =>
        AdminLiveStreamLimits.WithinTotal(AdminUserVideoTranscoding.FromEffective(effective.Flag("transcode_allowed"), effective.Count("max_transcodes")), effective.Count("max_streams"));

    /// <summary>
    /// The rows of the Playback card (official <c>PlaybackCard</c>): Streams, then Quality and bitrate. The live stream rows are drawn only for an account
    /// that reports them; a server without live stream limits keeps the other rows under the same headings.
    /// </summary>
    private StackPanel PlaybackRows(JsonObject user, JsonObject? effective)
    {
        var panel = new StackPanel();
        var total = effective.Count("max_streams");
        panel.Children.Add(PlaybackRowGroups.Title("headingStreams", Gutter, first: true));
        panel.Children.Add(PolicyRow(AdminLiveStreamLimitsText.T("total"), AdminLiveStreamLimitsText.T("totalHelp"),
            total == 0 ? T("web.admin.users.detail.access.value.unlimited") : total.ToString(CultureInfo.CurrentCulture), "max_streams"));

        var standard = effective != null && AdminLiveStreamLimits.ValidAccountField(effective, AdminLiveStreamLimits.Standard)
            && effective[AdminLiveStreamLimits.Standard] != null ? effective.Count(AdminLiveStreamLimits.Standard) : (long?)null;
        var live = new List<FrameworkElement>();
        if (standard is { } count && AdminLiveStreamLimits.ValidAccountField(user, AdminLiveStreamLimits.Standard))
            live.Add(PolicyRow(AdminLiveStreamLimitsText.T("conditional"), AdminLiveStreamLimitsText.T("conditionalHelp"), AdminLiveStreamCountBox.Format(count), AdminLiveStreamLimits.Standard));
        if (AdminLiveStreamLimits.ValidAccountField(user, AdminLiveStreamLimits.Reserved))
            live.Add(KeyValueRow(AdminLiveStreamLimitsText.T("reserved"), AdminLiveStreamLimitsText.T("reservedHelp"), user.Count(AdminLiveStreamLimits.Reserved).ToString(CultureInfo.CurrentCulture)));
        if (AdminLiveStreamLimits.ValidAccountField(user, AdminLiveStreamLimits.Priority) && AdminLiveStreamLimits.AnyLive(user.Count(AdminLiveStreamLimits.Reserved), standard))
            live.Add(KeyValueRow(AdminLiveStreamLimitsText.T("priority"), AdminLiveStreamLimitsText.T("priorityHelp"), user.Count(AdminLiveStreamLimits.Priority).ToString(CultureInfo.CurrentCulture)));
        if (live.Count > 0) panel.Children.Add(PlaybackRowGroups.WithinTotal(live, Gutter));

        panel.Children.Add(PolicyRow(T("web.admin.users.detail.access.playback.video"), null, VideoAccessRow.Format(VideoWithinTotal(effective)), "transcode_allowed", "max_transcodes"));
        panel.Children.Add(PolicyRow(T("web.admin.users.detail.access.playback.audio"), null, Allowed(effective.Flag("audio_transcode_allowed")), "audio_transcode_allowed"));
        panel.Children.Add(PlaybackRowGroups.Title("headingQuality", Gutter));
        panel.Children.Add(PolicyRow(T("web.admin.users.detail.access.playback.maxQuality"), null, Quality(effective?["max_playback_quality"]?.GetValue<string>()), "max_playback_quality"));
        panel.Children.Add(PolicyRow(T("web.admin.users.detail.access.playback.remoteBitrate"), T("web.admin.users.detail.access.playback.remoteDescription"),
            Bitrate(effective.Count("max_remote_stream_bitrate_kbps")), "max_remote_stream_bitrate_kbps"));
        panel.Children.Add(PolicyRow(T("web.admin.users.detail.access.playback.localBitrate"), null, Bitrate(effective.Count("max_local_stream_bitrate_kbps")), "max_local_stream_bitrate_kbps"));
        return panel;
    }
}
