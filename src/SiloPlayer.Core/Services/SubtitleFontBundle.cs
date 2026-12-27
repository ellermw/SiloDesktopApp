using System.Security.Cryptography;
using System.Text.Json;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>One font a media file carries for its styled subtitles.</summary>
public sealed record SubtitleFont(string Extension, byte[] Data);

/// <summary>
/// The attached fonts of a media file, as the server lists them for an embedded ASS/SSA track
/// (<c>font_bundle_url</c>, <c>{"items":[{"name","data"}]}</c>). A stream the server converts no longer
/// carries the file's attachments, so its styled subtitles need them from here.
/// </summary>
public static class SubtitleFontBundle
{
    // The server's own limits for one bundle; a bundle beyond them keeps the fonts that fit.
    public const int MaxFonts = 32;
    public const int MaxFontBytes = 32 * 1024 * 1024;
    // Base64 of that limit, with room for the names and the JSON around it.
    public const int MaxResponseBytes = MaxFontBytes / 3 * 4 + 1024 * 1024;

    /// <summary>Whether the server offers attached fonts for this track.</summary>
    public static bool IsOffered(SubtitleTrackInfo track)
        => !string.IsNullOrWhiteSpace(track.FontBundleUrl) && track.Codec?.Trim().ToLowerInvariant() is "ass" or "ssa";

    /// <summary>
    /// What a bundle address asks for, without the credentials that change while the file stays the same:
    /// the signed stream reference (<c>st</c>) and the account token.
    /// </summary>
    public static string Identity(string url)
    {
        var split = url.IndexOf('?');
        return split < 0 ? url : url[..split] + "?" + string.Join('&', url[(split + 1)..].Split('&').Where(part =>
            !part.StartsWith("st=", StringComparison.Ordinal) && !part.StartsWith("token=", StringComparison.Ordinal)));
    }

    /// <summary>Reads a bundle. The address carries its own authority; no account header is added.</summary>
    public static async Task<IReadOnlyList<SubtitleFont>> ReadAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes) throw new InvalidDataException("The subtitle fonts exceed the size limit.");
        using var buffer = new MemoryStream((int)(response.Content.Headers.ContentLength ?? 0));
        await using (var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes) throw new InvalidDataException("The subtitle fonts exceed the size limit.");
                buffer.Write(chunk, 0, read);
            }
        }
        return Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    /// <summary>The fonts of a bundle body, in its order. A body of another shape throws.</summary>
    public static IReadOnlyList<SubtitleFont> Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Not a subtitle font bundle.");
        var fonts = new List<SubtitleFont>();
        var room = MaxFontBytes;
        foreach (var item in items.EnumerateArray())
        {
            if (fonts.Count == MaxFonts) break;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("data", out var value) ||
                value.ValueKind != JsonValueKind.String || !value.TryGetBytesFromBase64(out var data))
                throw new InvalidDataException("A subtitle font is not readable.");
            if (data.Length == 0 || data.Length > room) continue;
            room -= data.Length;
            fonts.Add(new(ExtensionOf(item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null), data));
        }
        return fonts;
    }

    // The name was authored in the media file. Only a known font suffix is taken from it, never a path or a file name:
    // libass finds a font by the family names inside the data.
    private static string ExtensionOf(string? name)
    {
        var dot = name?.LastIndexOf('.') ?? -1;
        var extension = dot < 0 ? "" : name![dot..].ToLowerInvariant();
        return extension is ".ttf" or ".otf" or ".ttc" or ".otc" or ".woff" or ".woff2" ? extension : ".font";
    }
}

/// <summary>
/// The local folder one playback session's attached fonts are in while libmpv draws with them. Every file is named after
/// its content, so the same font from two tracks is one file, and appears whole or not at all.
/// </summary>
public sealed class SubtitleFontFolder
{
    // Two tracks of a file whose fonts exceed one bundle may bring different ones.
    internal const int MaxFolderBytes = 2 * SubtitleFontBundle.MaxFontBytes;

    private readonly object _gate = new();
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private readonly string _temp;
    private long _bytes;
    private volatile bool _deleted;

    public SubtitleFontFolder(string? temp = null)
    {
        _temp = temp ?? Path.GetTempPath();
        FolderPath = Path.Combine(_temp, "silo-subtitle-fonts-" + Guid.NewGuid().ToString("N"));
    }

    public string FolderPath { get; }

    /// <summary>Writes the fonts that are not in the folder yet; false when there was none.</summary>
    public bool Add(IEnumerable<SubtitleFont> fonts, CancellationToken ct)
    {
        var added = false;
        lock (_gate)
        {
            try
            {
                foreach (var font in fonts)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_deleted) return false;
                    var name = Convert.ToHexString(SHA256.HashData(font.Data)).ToLowerInvariant();
                    if (_files.Contains(name) || _bytes + font.Data.Length > MaxFolderBytes) continue;
                    Directory.CreateDirectory(FolderPath);
                    // libass reads every file of the folder, so an unfinished one must not be in it.
                    var part = Path.Combine(_temp, "silo-subtitle-" + Guid.NewGuid().ToString("N") + ".part");
                    try
                    {
                        File.WriteAllBytes(part, font.Data);
                        File.Move(part, Path.Combine(FolderPath, name + font.Extension));
                    }
                    catch
                    {
                        try { File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        throw;
                    }
                    _files.Add(name);
                    _bytes += font.Data.Length;
                    added = true;
                }
            }
            finally { if (_deleted) RemoveFiles(); }
        }
        return added && !_deleted;
    }

    /// <summary>Removes the folder. A write in progress removes what it wrote itself, so this never waits for one.</summary>
    public void Delete()
    {
        _deleted = true;
        RemoveFiles();
    }

    private void RemoveFiles()
    {
        try { if (Directory.Exists(FolderPath)) Directory.Delete(FolderPath, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
