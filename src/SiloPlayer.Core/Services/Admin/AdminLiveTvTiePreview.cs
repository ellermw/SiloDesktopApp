using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One of the channels that tie, as a card of the preview.</summary>
public sealed record AdminLiveTvTiedChannel(string Id, string Name, int Viewers, DateTimeOffset StartedAt);

/// <summary>What the tie preview shows. <see cref="Source"/> is null for the made-up example.</summary>
public sealed record AdminLiveTvTie(string? Source, IReadOnlyList<AdminLiveTvTiedChannel> Channels, string FewestId, string OldestId)
{
    /// <summary>The channel that ends under <paramref name="tieBreak"/>.</summary>
    public string StopsId(string tieBreak) => tieBreak == AdminLiveTvSettings.Oldest ? OldestId : FewestId;

    public AdminLiveTvTiedChannel? Stops(string tieBreak)
    {
        var id = StopsId(tieBreak);
        return Channels.FirstOrDefault(channel => channel.Id == id);
    }

    /// <summary>Whether a channel that keeps playing has as many viewers as the one that stops.</summary>
    public bool SameViewers(string tieBreak)
    {
        var stops = Stops(tieBreak);
        return stops != null && Channels.Any(channel => channel.Id != stops.Id && channel.Viewers == stops.Viewers);
    }
}

/// <summary>The official <c>LiveTieBreak</c> rules. Which channel would stop is the server's answer, never worked out here.</summary>
public static class AdminLiveTvTiePreview
{
    /// <summary>The first source on which channels tie now and every one of them can be named, or null.</summary>
    public static AdminLiveTvTie? TiedNow(AdminLiveTvStreams? streams, IReadOnlyList<AdminLiveTvSource>? sources)
    {
        foreach (var first in streams?.FirstToStop ?? [])
        {
            var source = sources?.FirstOrDefault(candidate => candidate.Id == first.SourceId)?.Name;
            if (first.TiedIngestIds is not { Count: >= 2 } tied || string.IsNullOrEmpty(source)) continue;
            var channels = new List<AdminLiveTvTiedChannel>(tied.Count);
            foreach (var id in tied)
            {
                var ingest = streams!.Ingests?.FirstOrDefault(candidate => candidate.Id == id);
                var viewers = streams.Viewers?.Where(viewer => viewer.IngestId == id).ToArray() ?? [];
                var name = viewers.FirstOrDefault(viewer => !string.IsNullOrEmpty(viewer.ChannelName))?.ChannelName;
                if (ingest != null && name != null) channels.Add(new(id, name, viewers.Length, ingest.StartedAt));
            }
            // Every channel named, or the sentence could speak of one that is not shown.
            if (channels.Count != tied.Count) continue;
            return new(source, channels, first.FewestViewersIngestId, first.OldestIngestId);
        }
        return null;
    }

    /// <summary>The example shown while nothing is tied: A with three viewers since 7:00 PM, B with one since 8:30 PM.</summary>
    public static AdminLiveTvTie Example(TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        DateTimeOffset Local(int hour, int minute)
        {
            var time = new DateTime(2026, 1, 1, hour, minute, 0, DateTimeKind.Unspecified);
            return new(time, zone.GetUtcOffset(time));
        }
        return new(null,
        [
            new("first", AdminLiveTvSettingsText.T("tieBreak.exampleFirst"), 3, Local(19, 0)),
            new("second", AdminLiveTvSettingsText.T("tieBreak.exampleSecond"), 1, Local(20, 30)),
        ], "second", "first");
    }

    /// <summary>The sentence below the cards, or null when the server names a channel that is not among them.</summary>
    public static string? Why(AdminLiveTvTie tie, string tieBreak)
    {
        if (tie.Stops(tieBreak) is not { } stops) return null;
        if (tieBreak == AdminLiveTvSettings.Oldest)
            return AdminLiveTvSettingsText.T("tieBreak.whyOldest", ("channel", stops.Name), ("count", stops.Viewers));
        return AdminLiveTvSettingsText.T(tie.SameViewers(tieBreak) ? "tieBreak.whySame" : "tieBreak.whyFewest", ("channel", stops.Name));
    }
}
