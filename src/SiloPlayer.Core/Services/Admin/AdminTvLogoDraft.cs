using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvLogoChange { Keep, Upload, Remove }

/// <summary>What a save does to one of the channel's images: nothing, a new image, or none (WebUI <c>logoDraft.ts</c>).</summary>
public sealed record AdminTvLogoDraft
{
    private AdminTvLogoDraft(AdminTvLogoChange change, AdminTvImageFile? file) { Change = change; File = file; }

    public static AdminTvLogoDraft Keep { get; } = new(AdminTvLogoChange.Keep, null);
    public static AdminTvLogoDraft Remove { get; } = new(AdminTvLogoChange.Remove, null);
    public static AdminTvLogoDraft Upload(AdminTvImageFile file) => new(AdminTvLogoChange.Upload, file);

    public AdminTvLogoChange Change { get; }
    /// <summary>The image chosen, of an upload only.</summary>
    public AdminTvImageFile? File { get; }
    public bool IsStaged => Change != AdminTvLogoChange.Keep;
    /// <summary>The server would refuse the chosen file for its size.</summary>
    public bool IsTooLarge => File is { Size: > AdminTvChannelPageApi.ImageMaxBytes };

    /// <summary>The image the draft shows: the chosen file, the stored one, or none.</summary>
    public AdminTvShownLogo Shown(string? stored) => Change switch
    {
        AdminTvLogoChange.Upload => new(null, File),
        AdminTvLogoChange.Remove => AdminTvShownLogo.None,
        _ => new(string.IsNullOrEmpty(stored) ? null : stored, null),
    };

    /// <summary>
    /// The draft after the channel was read again: a chosen image or a removal stays, and would replace an image changed meanwhile; the removal of one
    /// that is already gone is done.
    /// </summary>
    public (AdminTvLogoDraft Next, bool Updated, bool Kept, bool Overwrites) Rebase(string? previous, string? latest)
    {
        var moved = !SameArtwork(previous, latest);
        var next = Change == AdminTvLogoChange.Remove && string.IsNullOrEmpty(latest) ? Keep : this;
        return (next, !IsStaged && moved, next.IsStaged, next.IsStaged && moved);
    }

    /// <summary>The path names the artwork's revision; the signature after it can change on any read.</summary>
    public static bool SameArtwork(string? a, string? b) => Artwork(a) == Artwork(b);

    private static string Artwork(string? url) => url?.Split('?')[0] ?? "";
}

/// <summary>A picture to draw: from an address, from a file that was chosen and not sent yet, or none.</summary>
public sealed record AdminTvShownLogo(string? Url, AdminTvImageFile? File)
{
    public static AdminTvShownLogo None { get; } = new(null, null);
    public bool IsEmpty => Url == null && File == null;
    public AdminTvShownLogo Or(AdminTvShownLogo other) => IsEmpty ? other : this;
}
