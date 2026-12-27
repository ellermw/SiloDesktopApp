using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// A library image on a server-defined badge, with the size it will have before it is read. The same few pictures repeat
/// on every card of a grid, so each is decoded once per size and shared.
/// </summary>
internal sealed class OverlayBadgePicture
{
    private const int MaximumShared = 64;
    // Bitmaps belong to the thread that made them.
    [ThreadStatic] private static Dictionary<(ApiIdentityContext Owner, string Reference, int Height), Task<BitmapImage?>>? t_shared;
    /// <summary>Pictures decoded so far, for the native count of work per card.</summary>
    internal static int Decodes;

    private Image? _element;
    private BitmapImage? _bitmap;

    private OverlayBadgePicture(string reference, double width, double height) => (Reference, Width, Height) = (reference, width, height);

    internal string Reference { get; }
    internal double Width { get; }
    internal double Height { get; }
    /// <summary>The picture could not be read or decoded; the badge shows what it has without it.</summary>
    internal bool Failed { get; set; }

    /// <summary>The picture's place at this height, or null when the library has no such image.</summary>
    internal static OverlayBadgePicture? For(CardOverlayService images, string? reference, double height) =>
        images.ImageAspect(reference) is { } aspect ? new(reference!, height * aspect, height) : null;

    /// <param name="sized">False for a picture that fills a badge which itself has the picture's size.</param>
    internal Image Place(bool sized) => _element = new Image
    {
        FlowDirection = FlowDirection.LeftToRight, Source = _bitmap, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
        Width = sized ? Width : double.NaN, Height = sized ? Height : double.NaN,
    };

    internal void Show(BitmapImage bitmap)
    {
        _bitmap = bitmap;
        if (_element is not null) _element.Source = bitmap;
    }

    internal void Clear()
    {
        Failed = false;
        _bitmap = null;
        if (_element is not null) _element.Source = null;
    }

    internal static Task<BitmapImage?> ReadAsync(CardOverlayService images, string reference, ApiIdentityContext owner, int height)
    {
        var shared = t_shared ??= new();
        var key = (owner, reference, height);
        if (shared.TryGetValue(key, out var held)) return held;
        if (shared.Count >= MaximumShared) shared.Clear();
        var read = DecodeAsync(images, reference, owner, height);
        shared[key] = read;
        _ = ForgetFailureAsync();
        return read;

        // What failed is asked for again by the next card that wants it.
        async Task ForgetFailureAsync()
        {
            if (await read is null && shared.TryGetValue(key, out var current) && ReferenceEquals(current, read)) shared.Remove(key);
        }
    }

    private static async Task<BitmapImage?> DecodeAsync(CardOverlayService images, string reference, ApiIdentityContext owner, int height)
    {
        try
        {
            if (await images.GetImageAsync(reference) is not { } bytes) return null;
            var bitmap = await OverlayBadgeRenderer.DecodeAsync(bytes, height, () => images.IsCurrentImageOwner(owner));
            if (bitmap is not null) Decodes++;
            return bitmap;
        }
        catch { return null; }
    }
}
