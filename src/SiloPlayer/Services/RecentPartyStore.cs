using System.Text.Json;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Services;

internal static class RecentPartyStore
{
    internal sealed record Entry(string RoomId, string Code, string Token, DateTimeOffset VisitedAt,
        string? Phase = null, bool Left = false, string? Role = null, string? Title = null)
    {
        public string? TitleContentId { get; init; }
        public int? TitleLibraryId { get; init; }
        public bool TitleIsSuggestion { get; init; }

        internal Entry ForSelection(WatchTogetherRoomSnapshot room)
        {
            // An accepted first suggestion can name a voting lobby, but never a staged selection.
            var matches = TitleIsSuggestion
                ? room.SelectionMode == "vote" && string.IsNullOrEmpty(room.SelectedContentId)
                : TitleContentId == room.SelectedContentId && TitleLibraryId == room.SelectedLibraryId;
            return matches && !string.IsNullOrEmpty(TitleContentId) ? this
                : this with { Title = null, TitleContentId = null, TitleLibraryId = null, TitleIsSuggestion = false };
        }
    }
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string PathFor(SiloApiClient client, AuthService auth, string? directory = null) => Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer", "recent-parties"),
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(client.BaseUrl + "|" + auth.CurrentUser?.Id + "|" + auth.SelectedProfileId))) + ".dat");
    public static async Task<List<Entry>> ReadAsync(SiloApiClient client, AuthService auth, string? directory = null)
    {
        var path = PathFor(client, auth, directory);
        // A confirmation immediately after adoption must see the promoted room.
        await Gate.WaitAsync();
        try { return await ReadFileAsync(path); }
        finally { Gate.Release(); }
    }
    private static async Task<List<Entry>> ReadFileAsync(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var buffer = CryptographicBuffer.CreateFromByteArray(await File.ReadAllBytesAsync(path));
            var clear = await new DataProtectionProvider().UnprotectAsync(buffer);
            return JsonSerializer.Deserialize<List<Entry>>(CryptographicBuffer.ConvertBinaryToString(BinaryStringEncoding.Utf8, clear)) ?? [];
        }
        catch { return []; }
    }
    public static async Task RememberAsync(SiloApiClient client, AuthService auth, WatchTogetherRoomResponse response, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(response.RoomAccessToken)) return;
        await UpdateAsync(client, auth, entries =>
        {
            var room = response.Room;
            var previous = entries.FirstOrDefault(e => e.RoomId == room.RoomId)?.ForSelection(room);
            entries.RemoveAll(e => e.RoomId == room.RoomId);
            entries.Insert(0, new(room.RoomId, room.Code, response.RoomAccessToken, DateTimeOffset.UtcNow,
                Role: string.IsNullOrEmpty(room.SelfRole) ? null : room.SelfRole, Title: previous?.Title)
            {
                TitleContentId = previous?.TitleContentId, TitleLibraryId = previous?.TitleLibraryId,
                TitleIsSuggestion = previous?.TitleIsSuggestion ?? false,
            });
            return true;
        }, directory);
    }

    internal static Task MarkPresenceAsync(SiloApiClient client, AuthService auth, string roomId, string proof,
        string? phase = null, bool? left = null, Func<bool>? canCommit = null, WatchTogetherRoomSnapshot? snapshot = null,
        string? directory = null)
        => UpdateAsync(client, auth, entries =>
        {
            // Only adoption (left: false) may bring an older engagement back to the front.
            var index = entries.FindIndex(e => e.RoomId == roomId && e.Token == proof);
            if (index < 0 || index != 0 && left != false) return false;
            var current = entries[index];
            if (current.Left && left != false || current.Phase == "ended") return false;
            if (snapshot != null) current = current.ForSelection(snapshot);
            entries.RemoveAt(index);
            entries.Insert(0, current with { Phase = phase ?? current.Phase, Left = left ?? current.Left, VisitedAt = DateTimeOffset.UtcNow,
                Role = string.IsNullOrEmpty(snapshot?.SelfRole) ? current.Role : snapshot.SelfRole });
            return true;
        }, directory, canCommit);

    /// <summary>Names what the room holds, for the lobby line of the leave question. A visit time is left alone.</summary>
    internal static Task SetTitleAsync(SiloApiClient client, AuthService auth, string roomId, string proof, string contentId,
        int? libraryId, string title, bool suggestion = false, string? directory = null)
        => UpdateAsync(client, auth, entries =>
        {
            var index = entries.FindIndex(e => e.RoomId == roomId && e.Token == proof);
            if (index < 0 || string.IsNullOrWhiteSpace(contentId) || string.IsNullOrWhiteSpace(title)) return false;
            var updated = entries[index] with { Title = title, TitleContentId = contentId, TitleLibraryId = libraryId, TitleIsSuggestion = suggestion };
            if (updated == entries[index]) return false;
            entries[index] = updated;
            return true;
        }, directory);

    /// <summary>The WebUI's stored headline, in English like the file it is stored in.</summary>
    internal static string Headline(MediaItemDetail item)
    {
        if (item.Type == "episode" && !string.IsNullOrEmpty(item.SeriesTitle))
        {
            var code = $"{item.SeriesTitle} — S{item.SeasonNumber?.ToString() ?? "?"} E{item.EpisodeNumber?.ToString() ?? "?"}";
            return EpisodeLabels.OwnTitle(item.EpisodeNumber, item.Title) is { } title ? $"{code} \"{title}\"" : code;
        }
        return item.Year > 0 ? $"{item.Title} ({item.Year})" : item.Title;
    }

    private static async Task UpdateAsync(SiloApiClient client, AuthService auth, Func<List<Entry>, bool> update, string? directory,
        Func<bool>? canCommit = null)
    {
        var authority = client.CaptureContext(); var path = PathFor(client, auth, directory);
        await Gate.WaitAsync();
        try
        {
            if (!client.IsCurrentContext(authority)) return;
            var entries = await ReadFileAsync(path);
            if (!client.IsCurrentContext(authority) || !update(entries)) return;
            var clear = CryptographicBuffer.ConvertStringToBinary(JsonSerializer.Serialize(entries.Take(8)), BinaryStringEncoding.Utf8);
            var encrypted = await new DataProtectionProvider("LOCAL=user").ProtectAsync(clear);
            CryptographicBuffer.CopyToByteArray(encrypted, out var bytes);
            if (!client.IsCurrentContext(authority)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // A complete sibling file, then a rename: an exit mid-write must not leave a file that
            // cannot be decrypted, which reads back as an empty history.
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(staging, bytes);
                if (!client.IsCurrentContext(authority) || canCommit?.Invoke() == false) return;
                File.Move(staging, path, overwrite: true);
            }
            finally
            {
                try { File.Delete(staging); } catch { /* Nothing reads a staging file. */ }
            }
        }
        catch { /* Optional history must not disrupt joining. */ }
        finally { Gate.Release(); }
    }
}
