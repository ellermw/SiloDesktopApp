using System.Collections.ObjectModel;
using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Brings the catalog page's loaded cards in line with a reread window by ID: a card that is already
/// loaded is moved into place and keeps its instance (or takes the fresh one on a metadata refresh), a new
/// card is inserted, and cards past the end of the window are dropped.
/// </summary>
public static class CatalogWindowReconciler
{
    public static void Apply(ObservableCollection<MediaItem> items, IReadOnlyList<MediaItem> incoming, bool replaceMatched)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(incoming);
        // Cards before the current index are placed; the loaded tail is indexed once instead of being
        // searched from the current index for every incoming card.
        var waiting = new ReconcileRemainder(items, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < incoming.Count; index++)
        {
            var item = incoming[index];
            var slot = waiting.FindFirst(item.ContentId);
            if (slot < 0) items.Insert(index, item);
            else
            {
                var existingIndex = index + waiting.RankOf(slot);
                waiting.Take(slot);
                if (existingIndex != index) items.Move(existingIndex, index);
                // Matching IDs do not imply unchanged title/artwork. Replace
                // the card snapshot for an explicit metadata reread.
                if (replaceMatched) items[index] = item;
            }
        }
        while (items.Count > incoming.Count) items.RemoveAt(items.Count - 1);
    }
}
