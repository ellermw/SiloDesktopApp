using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>Manifest 35 makes null an explicit original-language choice. Removing an override still inherits.</summary>
public static class PlaybackAudioLanguage
{
    public const string Key = "playback.audio_language";
    public const string Original = "x-silo-original";
    public const int OriginalByDefaultRevision = 35;

    public static bool IsOriginal(string? value) =>
        string.Equals(value?.Trim(), Original, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value?.Trim(), "original", StringComparison.OrdinalIgnoreCase);

    public static string OriginalLabel =>
        AppStrings.Get("web.settings.metadataLanguage.originalLanguage", fallback: "Original language");

    public static string UnsetLabel(int revision) =>
        revision >= OriginalByDefaultRevision ? OriginalLabel : LegacyUnsetLabel();

    // The upstream key was repurposed in revision 35. Preserve its previous
    // translations from Desktop 1.2.2703-beta.1 only for older servers.
    private static string LegacyUnsetLabel() => AppStrings.Language switch
    {
        "ar" => "بلا تفضيل",
        "bg" => "Без предпочитание",
        "ca" => "Sense preferència",
        "cs" => "Bez preference",
        "da" => "Ingen præference",
        "de" => "Keine Vorgabe",
        "el" => "Καμία προτίμηση",
        "es" => "Sin preferencia",
        "et" => "Eelistus puudub",
        "fi" => "Ei valintaa",
        "fr" => "Aucune préférence",
        "he" => "ללא העדפה",
        "hi" => "कोई प्राथमिकता नहीं",
        "hr" => "Bez preferencije",
        "hu" => "Nincs preferencia",
        "id" => "Tidak ada preferensi",
        "it" => "Nessuna preferenza",
        "ja" => "指定なし",
        "ko" => "선호 언어 없음",
        "lt" => "Nėra pirmenybės",
        "lv" => "Bez preferences",
        "ms" => "Tiada pilihan",
        "nb" => "Ingen preferanse",
        "nl" => "Geen voorkeur",
        "pl" => "Brak preferencji",
        "pt-BR" => "Sem preferência",
        "pt-PT" => "Sem preferência",
        "ro" => "Nicio preferință",
        "ru" => "Без предпочтений",
        "sk" => "Bez preferencie",
        "sl" => "Brez prednostne izbire",
        "sv" => "Ingen preferens",
        "th" => "ไม่ระบุ",
        "tr" => "Tercih yok",
        "uk" => "Без переваги",
        "vi" => "Không ưu tiên",
        "zh-Hans" => "无偏好",
        "zh-Hant" => "無偏好",
        _ => "No preference",
    };

    public static string PickerValue(string? value, int revision)
    {
        if (!IsOriginal(value)) return value ?? "";
        if (revision >= OriginalByDefaultRevision) return "";
        return revision >= 9 ? Original : "original";
    }

    // GET omits inherited members, but returns an empty string for a stored null.
    // In the editor the empty tag is reserved for Profile default instead.
    public static string LibraryValue(string? value, int revision = OriginalByDefaultRevision) =>
        value == "" ? revision >= OriginalByDefaultRevision ? Original : "none" : LibraryTag(value ?? "");

    public static string LibraryTag(string tag) => IsOriginal(tag) ? Original : tag;
}
