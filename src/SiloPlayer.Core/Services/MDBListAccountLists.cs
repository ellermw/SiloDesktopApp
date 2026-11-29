using System.Text.Json;
using SiloPlayer.Core.Models.Collections;

namespace SiloPlayer.Core.Services;

/// <summary>What the MDBList picker of a synced list shows: the key account's own lists, or popular picks and MDBList search.</summary>
public enum MDBListPickerView { Own, Browse }

/// <summary>
/// The "Your lists" choice of the Synced list MDBList picker (official MDBListBrowser and lib/collections/synced.ts,
/// silo-server #5534/#5535), shared by the personal and the server collection editors. Each editor reads its lists
/// through its own authority: the profile's MDBList connection, or the account that owns the server's API key.
/// </summary>
public static class MDBListAccountLists
{
    private const string PickPrefix = "mdblist-account:";

    /// <summary>The pick identity of one of the account's lists (official mdblistAccountPickId).</summary>
    public static string PickId(MDBListAccountList list) => PickPrefix + list.Url;

    /// <summary>Whether a pick identity came from <see cref="PickId"/>: one of the account's own lists.</summary>
    public static bool IsPickId(string? id) => id?.StartsWith(PickPrefix, StringComparison.Ordinal) == true;

    /// <summary>The list a pick follows: its JSON feed, <c>&lt;url&gt;/json</c>.</summary>
    public static string Feed(MDBListAccountList list) => list.Url + "/json";

    /// <summary>movie or tv when the list holds one kind; mixed for both or when MDBList did not say.</summary>
    public static string MediaKind(MDBListAccountList list) => list.MediaTypes is [var only]
        ? only switch { "movie" => "movie", "show" => "tv", _ => "mixed" }
        : "mixed";

    /// <summary>One of the account's lists as a pick: its name, its feed and its kind; nothing else (official mdblistAccountPick).</summary>
    public static CollectionTemplate Pick(MDBListAccountList list) => new()
    {
        Id = PickId(list), Source = "mdblist", Title = list.Name, MediaKind = MediaKind(list),
        Mdblist = new() { Url = Feed(list) },
    };

    /// <summary>A pick made while browsing reopens there; anything else starts on the account's own lists.</summary>
    public static MDBListPickerView InitialView(string? selectedPickId)
        => !string.IsNullOrEmpty(selectedPickId) && !IsPickId(selectedPickId) ? MDBListPickerView.Browse : MDBListPickerView.Own;

    /// <summary>Whether the switch is offered: the scope can list the account's lists and, once read, it has some.</summary>
    public static bool OffersOwnLists(bool accountListsEnabled, IReadOnlyCollection<MDBListAccountList>? loaded)
        => accountListsEnabled && loaded is not { Count: 0 };

    /// <summary>The view on screen: the chosen one while the switch is offered, otherwise browsing.</summary>
    public static MDBListPickerView Showing(bool offered, MDBListPickerView chosen) => offered ? chosen : MDBListPickerView.Browse;

    /// <summary>The lists whose name contains the typed text, ignoring case; all of them for no text.</summary>
    public static IReadOnlyList<MDBListAccountList> Filter(IReadOnlyList<MDBListAccountList> lists, string? query)
    {
        var term = query?.Trim() ?? "";
        return term.Length == 0 ? lists : lists.Where(list => list.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>The { configured, items } envelope both reads answer with.</summary>
    public static MDBListAccountListsResponse Parse(JsonElement body, JsonSerializerOptions options)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The MDBList lists answer was not recognized.");
        return new()
        {
            Configured = body.TryGetProperty("configured", out var configured) && configured.ValueKind == JsonValueKind.True,
            Items = items.Deserialize<List<MDBListAccountList>>(options)?.Where(list => list != null).ToList() ?? [],
        };
    }
}
