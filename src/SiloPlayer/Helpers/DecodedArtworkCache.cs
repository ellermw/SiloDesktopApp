using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Helpers;

/// <summary>Retains a small working set of visible artwork across native unload/reload.</summary>
internal static class DecodedArtworkCache
{
    // A large Library row may borrow unused space from Home. The total limit
    // stays 32 MiB, and Library never displaces a Home image needed on Back.
    private const long MiB = 1024 * 1024;
    private sealed class WorkingSet(int count, long bytes)
    {
        internal readonly LinkedList<Entry> Recent = new();
        internal long Bytes;
        internal bool OverBudget => Recent.Count > count || Bytes > bytes;
        internal bool Fits(long size) => size <= bytes;
    }

    [ThreadStatic] private static Dictionary<Key, LinkedListNode<Entry>>? _entries;
    [ThreadStatic] private static WorkingSet? _general;
    [ThreadStatic] private static WorkingSet? _library;

    internal enum Surface { General, Library, LibraryCollection }
    internal sealed record Key(ImageService Images, SiloApiClient Client, ApiIdentityContext Owner,
        string Url, int DecodeWidth, bool Hidden, long? AdminEpoch, int DecodeHeight, Surface Target, double Scale);
    private sealed record Entry(Key Key, BitmapImage Bitmap, long Bytes);

    // A card can bind before it has a XamlRoot. Reuse the most recently
    // displayed scale provisionally, then check the actual root on Loaded.
    internal static double CardScale(FrameworkElement card) =>
        card.XamlRoot?.RasterizationScale ?? _general?.Recent.Last?.Value.Key.Scale ?? 0;

    internal static Key? Capture(ImageService images, SiloApiClient? client, string url, int width, bool hidden,
        long? adminEpoch = null, int height = 0, Surface target = Surface.General, double scale = 0)
        => client == null ? null : new(images, client, client.CaptureIdentityContext(), url, width, hidden, adminEpoch, height, target, scale);

    internal static bool IsCurrent(Key? key) => key == null || key.Client.IsCurrentIdentityContext(key.Owner);

    // Run on the owning UI thread. A token renewal for the same owner keeps its images.
    internal static void RetirePreviousOwners()
    {
        if (_entries == null) return;
        foreach (var (key, node) in _entries)
        {
            if (IsCurrent(key)) continue;
            var set = key.Target == Surface.General ? _general! : _library!;
            set.Recent.Remove(node);
            set.Bytes -= node.Value.Bytes;
            _entries.Remove(key);
        }
    }

    /// <summary>
    /// Lets go of the picture a card replaced by the same artwork in another size, so the working set does not keep both.
    /// </summary>
    internal static void Forget(Key? replaced, Key? shown)
    {
        if (replaced == null || shown == null || replaced.Url == shown.Url || !ArtworkRungs.AreSizesOfOneArtwork(replaced.Url, shown.Url)
            || _entries == null || !_entries.Remove(replaced, out var node)) return;
        var set = replaced.Target == Surface.General ? _general! : _library!;
        set.Recent.Remove(node);
        set.Bytes -= node.Value.Bytes;
    }

    internal static bool TryGet(Key? key, out BitmapImage? bitmap)
    {
        bitmap = null;
        if (key == null || !IsCurrent(key) || _entries == null || !_entries.TryGetValue(key, out var node)) return false;
        var recent = node.List!;
        recent.Remove(node); recent.AddLast(node);
        bitmap = node.Value.Bitmap;
        return true;
    }

    internal static void Remember(Key? key, BitmapImage bitmap, FrameworkElement card, bool visibleOnly = true)
    {
        if (key == null || !IsCurrent(key) || !card.IsLoaded || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return;
        // Library virtualization still releases offscreen cards. Only actual
        // viewport artwork competes for this bounded native working set.
        if (visibleOnly)
        {
            if (card.XamlRoot?.Content is not FrameworkElement root) return;
            var bounds = card.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0, 0, card.ActualWidth, card.ActualHeight));
            if (bounds.Bottom <= 0 || bounds.Top >= root.ActualHeight || bounds.Right <= 0 || bounds.Left >= root.ActualWidth) return;
        }
        var bytes = (long)bitmap.PixelWidth * bitmap.PixelHeight * 4;
        var set = key.Target == Surface.General
            ? _general ??= new(32, 24 * MiB)
            : _library ??= new(16, 16 * MiB);
        if (!set.Fits(bytes)) return;
        _entries ??= new();
        if (_entries.Remove(key, out var previous)) { set.Recent.Remove(previous); set.Bytes -= previous.Value.Bytes; }
        var node = set.Recent.AddLast(new Entry(key, bitmap, bytes)); _entries.Add(key, node); set.Bytes += bytes;
        while (set.OverBudget) EvictOldest(set);
        while (_library != null && _library.Bytes + (_general?.Bytes ?? 0) > 32 * MiB)
            EvictOldest(_library);

        static void EvictOldest(WorkingSet set)
        {
            var oldest = set.Recent.First!;
            set.Recent.RemoveFirst();
            _entries!.Remove(oldest.Value.Key);
            set.Bytes -= oldest.Value.Bytes;
        }
    }
}
