namespace SiloPlayer.Player;

public sealed partial class MpvPlayer
{
    private string _subtitleFontsDirectory = "";

    /// <summary>
    /// The folder of extra fonts subtitles may be drawn with, beside the fonts inside the loaded file and the installed
    /// ones; null for none. libass reads it when a subtitle track is first shown: a track that has been shown keeps the
    /// fonts it was given then.
    /// </summary>
    public void SetSubtitleFontsDirectory(string? path)
    {
        path ??= "";
        if (path == _subtitleFontsDirectory) return;
        ThrowIfNotInitialized();
        _subtitleFontsDirectory = path;
        SetNativeString("sub-fonts-dir", path);
    }
}
