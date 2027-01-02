using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services.PlaybackMenus;

internal enum PlaybackQualityMenuOptionKind { Information, Version, Quality }

internal sealed record PlaybackQualityMenuOption(string Id, PlaybackQualityMenuOptionKind Kind,
    string Title, string Metadata, IReadOnlyList<string> Badges, bool IsCurrent = false,
    bool IsPending = false, bool IsEnabled = true, int? FileId = null, string? QualityId = null,
    string DisabledReason = "")
{
    /// <summary>The rung's bitrate as the menu shows it at the end of the row ("8 Mbps"); empty for Auto.</summary>
    internal string Rate { get; init; } = "";
}

/// <summary>Presentation of accepted plans and viewer intent; never executes playback or settings work.</summary>
internal static class PlaybackQualityMenuModel
{
    internal static IReadOnlyList<PlaybackQualityMenuOption> Build(IReadOnlyList<FileVersion> versions,
        PlaybackStartResponse session, string selectedQualityMenuId, int? requestedFileId,
        bool isRoom, bool switching, string bufferingLimit)
    {
        var rows = new List<PlaybackQualityMenuOption>();
        if (isRoom)
            rows.Add(new("room-version", PlaybackQualityMenuOptionKind.Information, "Shared version",
                "The room controls the source version. Streaming quality is your own choice.", [], IsEnabled: false));
        else if (versions.Count > 1)
        {
            var hasEditions = HasEditions(versions);
            foreach (var version in versions)
            {
                var playing = version.FileId == session.MediaFileId;
                var requested = version.FileId == requestedFileId && !playing;
                var badges = new List<string>();
                if (playing) badges.Add(AppStrings.Get("web.player.quality.versionPlaying", fallback: "Playing"));
                if (requested) badges.Add(AppStrings.Get("web.player.quality.versionRequested", fallback: "Requested"));
                rows.Add(new("file:" + version.FileId.ToString(CultureInfo.InvariantCulture),
                    PlaybackQualityMenuOptionKind.Version, SourceFileLabel(version, hasEditions),
                    "Source version", badges, playing, requested && switching, !switching, FileId: version.FileId));
            }
        }

        // For protocol 3 the server ladder is authoritative, including an empty ladder.
        var qualities = session.ProtocolVersion >= 3
            ? PlaybackQualityPreferences.MenuOptions(session.AvailableQualities)
            : LegacyOptions(versions.FirstOrDefault(v => v.FileId == session.MediaFileId)?.Resolution);
        foreach (var quality in qualities)
        {
            var auto = quality.Label == "auto";
            // The current backend normalizes unknown preference IDs to Auto.
            // Keep a future advertised option visible without issuing a different intent.
            var supported = string.Equals(PlaybackQualityPreferences.Normalize(quality.Label), quality.Label, StringComparison.OrdinalIgnoreCase)
                || (session.ProtocolVersion < 3 && quality.Label is "original" or "420p");
            var title = quality.DisplayName ?? quality.Label;
            if (auto && bufferingLimit.Length > 0)
                title = AppStrings.Get("bufferingQuality.autoLimited", fallback: title + " · limited after buffering");
            var details = new List<string>();
            if (quality.BitrateKbps is > 0)
                details.Add(Bitrate(quality.BitrateKbps.Value));
            if (auto && !string.IsNullOrWhiteSpace(session.ActiveQuality)) details.Add($"Playing: {session.ActiveQuality}");
            if (auto && bufferingLimit.Length > 0) details.Add(bufferingLimit);
            rows.Add(new("quality:" + quality.Label, PlaybackQualityMenuOptionKind.Quality, title,
                string.Join(" · ", details), [], quality.Label == selectedQualityMenuId,
                IsEnabled: !switching && supported, QualityId: quality.Label,
                DisabledReason: supported ? "" : "This quality option requires a newer player.")
                { Rate = quality.BitrateKbps is > 0 ? Bitrate(quality.BitrateKbps.Value) : "" });
        }
        return rows;
    }

    /// <summary>Whether any file of the list names an edition: then every row says which one it is.</summary>
    internal static bool HasEditions(IEnumerable<FileVersion> versions) => versions.Any(file =>
        !string.IsNullOrWhiteSpace(file.EditionRaw) || !string.IsNullOrWhiteSpace(file.EditionKey));

    /// <summary>
    /// What tells one file of the title from another, "Extended Cut · 1080p HEVC · Part 2", for the native menu
    /// and the HUD's own list (WebUI <c>QualityMenu.tsx</c> <c>sourceFileLabel</c>).
    /// </summary>
    internal static string SourceFileLabel(FileVersion file, bool hasEditions)
    {
        var quality = string.Join(" ", new[] { file.Resolution?.Trim(), file.CodecVideo?.Trim().ToUpperInvariant(), file.Hdr ? "HDR" : null }
            .Where(part => !string.IsNullOrEmpty(part)));
        string? edition = null;
        if (hasEditions)
        {
            var name = EditionNames.Name(file.EditionRaw, file.EditionKey);
            if (name.Length == 0) name = AppStrings.Get("web.detail.versions.standardEdition", fallback: "Standard");
            edition = EditionNames.Isolated(name, AppStrings.IsRightToLeft);
        }
        return IssueText.VersionChoiceLabel(edition, quality, file.FileId, file.PresentationPartIndex, file.PresentationPartTotal);
    }

    // Display only: numbers in the display culture with the catalog's units.
    private static string Bitrate(int kbps) => kbps >= 1000
        ? AppStrings.Get("web.common.format.bitrate.mbps", new Dictionary<string, object?>
            { ["rate"] = (kbps / 1000d).ToString("0.#", AppStrings.FormatCulture) }, fallback: $"{kbps / 1000d:0.#} Mbps")
        : AppStrings.Get("web.common.format.bitrate.kbps", new Dictionary<string, object?>
            { ["rate"] = kbps.ToString(AppStrings.FormatCulture) }, fallback: $"{kbps} kbps");

    private static IReadOnlyList<PlaybackQualityV3> LegacyOptions(string? sourceResolution)
    {
        var sourceHeight = Height(sourceResolution);
        (string Id, string Title, int Height, int Bitrate)[] legacy =
        [("original", AppStrings.Get("settingsManifest.downloads.default_quality.option.original", fallback: "Original"), 0, 0),
         ("auto", AppStrings.Get("web.player.quality.auto", fallback: "Auto"), 0, 0),
         ("1080p-high", "1080p High", 1080, 10000), ("1080p", "1080p", 1080, 5000),
         ("720p-high", "720p High", 720, 4000), ("720p", "720p", 720, 2000),
         ("480p", "480p", 480, 1500), ("420p", "420p", 420, 720)];
        return legacy.Where(t => t.Height == 0 || sourceHeight == 0 || t.Height < sourceHeight)
            .Select(t => new PlaybackQualityV3 { Label = t.Id, DisplayName = t.Title,
                Height = t.Height > 0 ? t.Height : null, BitrateKbps = t.Bitrate > 0 ? t.Bitrate : null }).ToArray();
    }

    private static int Height(string? resolution) => resolution switch
    { "2160p" => 2160, "1440p" => 1440, "1080p" => 1080, "720p" => 720,
      "480p" => 480, "420p" => 420, "360p" => 360, _ => 0 };
}
