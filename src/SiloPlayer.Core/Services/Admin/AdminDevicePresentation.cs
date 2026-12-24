using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Why a device was flagged: the numbers behind it, as the official detail pane shows them.</summary>
public sealed record AdminDeviceAnomaly(bool Outlier, bool Stale, int OverrideCount, int PlatformMedian, string Platform, int? StaleDays, string Summary, string Detail);

/// <summary>A suspect override row: <c>extreme</c>, <c>conflict</c> or <c>stale</c>, with the reason shown under it.</summary>
public sealed record AdminSettingAnomaly(string Kind, string Reason);

/// <summary>Where a device row's inherited value comes from. <paramref name="ProfileName"/> is null for the app default.</summary>
public sealed record AdminInheritedValue(string? ProfileName, string? Varies, string Display, string Raw);

/// <summary>The counts around the list: the stats bar and the filter rail (official FleetStats).</summary>
public sealed record AdminDeviceFleet(int Users, int Devices, int Profiles, int Overrides, int WithOverrides, IReadOnlyList<int> OverrideCounts,
    IReadOnlyDictionary<string, int> Platforms, IReadOnlyDictionary<string, int> Ranges, IReadOnlyDictionary<string, int> Recency,
    IReadOnlyDictionary<string, int> SavedViews);

/// <summary>Official 217ff25 admin devices rules: <c>AdminDevices.tsx</c>, <c>deviceOverrides.tsx</c>, <c>settingsDisplay.ts</c>, <c>inheritedSettingValue.ts</c>.</summary>
public static class AdminDevicePresentation
{
    private static readonly IReadOnlyList<DeviceSettingDefinition> All = LoadDefinitions();
    private static string T(string key, params (string Name, object? Value)[] args) => AdminUserResourceText.T(key, args);

    public static string ConnectionLabel(string connection) => connection switch
    {
        "local" or "remote" or "direct" => T("web.admin.common.deviceConnections." + connection),
        _ when connection.StartsWith("provider:", StringComparison.Ordinal) =>
            T("web.admin.common.deviceConnections.provider", ("provider", connection[9..])),
        _ => "Other connection",
    };

    // The device-scoped, remotely stored settings in manifest order. Only the retired ui.theme is withheld (official ALL_DEVICE_SETTING_KEYS).
    private static IReadOnlyList<DeviceSettingDefinition> LoadDefinitions()
    {
        using var source = typeof(AdminDevicePresentation).Assembly.GetManifestResourceStream("SiloPlayer.Core.Models.Admin.admin-device-settings.json")!;
        using var document = JsonDocument.Parse(source);
        return document.RootElement.EnumerateArray().Select(x => new DeviceSettingDefinition(x.Clone()))
            .Where(x => x.Data.Text("persistence") == "remote" && x.Data.Rows("allowed_scopes").Any(scope => (scope.ValueKind == JsonValueKind.String ? scope.GetString() : scope.Text("scope")) == "profile_device") && x.Key != "ui.theme").ToArray();
    }
    public static IReadOnlyList<DeviceSettingDefinition> AllDefinitions => All;
    public static DeviceSettingDefinition? Definition(string key, int? revision = null) =>
        All.FirstOrDefault(x => x.Key == key)?.AtRevision(revision);
    /// <summary>Manifest position, so rows keep a stable order as overrides come and go. Unknown keys sort last.</summary>
    public static int Order(string key) { for (var i = 0; i < All.Count; i++) if (All[i].Key == key) return i; return int.MaxValue; }
    /// <summary>
    /// Settings the platform reads, plus any already stored so a stale override can still be seen and reset. With the server's settings
    /// contract revision, only keys that revision has (official #5994 <c>deviceSettingKeysForPlatform</c>): an older server neither shows
    /// nor accepts a newer key such as <c>playback.subtitle_brightness</c>.
    /// </summary>
    public static IReadOnlyList<DeviceSettingDefinition> ForPlatform(string platform, IEnumerable<string>? stored = null, int? revision = null)
    {
        var keys = (stored ?? []).ToHashSet(StringComparer.Ordinal);
        return All.Where(x => (revision is not { } current || Supported(x, current)) && (keys.Contains(x.Key) || x.AppliesTo(platform))).Select(x => x.AtRevision(revision)).ToArray();
    }
    /// <summary>Official <c>supportsSetting</c>: a key this client does not define is left to the server; a defined one needs its revision.</summary>
    public static bool Supported(DeviceSettingDefinition? definition, int revision) =>
        definition == null || (!definition.Data.TryGetProperty("introduced_in", out var introduced) || introduced.GetInt32() <= revision);
    public static bool Supported(string key, int revision) => Supported(Definition(key), revision);

    public static string Platform(string value)
    {
        var p = value.ToLowerInvariant();
        // The server's Go regexp treats only ASCII letters, digits and '_' as word characters.
        if (new[] { "tvos", "apple tv", "androidtv", "android tv", "roku", "firetv", "fire tv", "webos", "tizen" }.Any(p.Contains) || Regex.IsMatch(p, "(?<![a-z0-9_])tv(?![a-z0-9_])")) return "tv";
        if (p.Contains("ipad") || p.Contains("tablet")) return "tablet";
        if (new[] { "ios", "iphone", "android", "mobile", "phone" }.Any(p.Contains)) return "mobile";
        if (new[] { "mac", "win", "linux", "desktop", "chrome", "safari", "firefox", "edge", "web", "browser" }.Any(p.Contains)) return "desktop";
        return "unknown";
    }
    public static readonly IReadOnlyList<string> PlatformOrder = ["tv", "mobile", "tablet", "desktop", "unknown"];
    public static string PlatformKindLabel(string kind) => T("web.common.devicePlatform.kind." + kind);
    public static string PlatformLabel(string raw) => string.IsNullOrWhiteSpace(raw) ? T("web.common.devicePlatform.unknown") : raw;

    public static double? Age(JsonElement device, DateTimeOffset now) => DateTimeOffset.TryParse(device.Text("last_updated"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? (now - at).TotalDays : null;
    public static string Recency(JsonElement row, DateTimeOffset now) => Age(row, now) is { } age ? age < 1 ? "<24h" : age < 7 ? "<7d" : age < 30 ? "<30d" : ">30d" : ">30d";
    public static string OverrideRange(JsonElement row) => row.Number("override_count") switch { 0 => "none", <= 2 => "1-2", <= 5 => "3-5", _ => "6+" };
    public static string DeviceKey(JsonElement row) => row.Text("user_id") + "/" + row.Text("device_id");
    public static int ProfileCount(JsonElement row) => row.Rows("profiles").Count;

    public static string FormatDecimal(double value, int maximum, int minimum = 0)
    {
        var text = Math.Round(value, maximum, MidpointRounding.AwayFromZero).ToString("0." + new string('0', minimum) + new string('#', Math.Max(0, maximum - minimum)), CultureInfo.CurrentCulture);
        return text.EndsWith('.') ? text[..^1] : text;
    }

    /// <summary>The counts over devices that are loaded.</summary>
    public static AdminDeviceFleet Fleet(IReadOnlyList<JsonElement> devices, IReadOnlySet<string> anomalies, DateTimeOffset now)
    {
        var counts = devices.Select(row => row.Number("override_count")).OrderDescending().ToArray();
        Dictionary<string, int> Tally(IEnumerable<string> keys) => keys.GroupBy(key => key).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return new(devices.Select(row => row.Text("user_id")).Distinct().Count(), devices.Count, devices.Sum(ProfileCount), counts.Sum(), counts.Count(count => count > 0), counts,
            Tally(devices.Select(row => Platform(row.Text("device_platform")))), Tally(devices.Select(OverrideRange)), Tally(devices.Select(row => Recency(row, now))),
            new[] { "anomalies", "recent", "hdr", "subtitle", "dormant" }.ToDictionary(view => view, view => devices.Count(row => SavedView(row, view, anomalies, now)), StringComparer.Ordinal));
    }

    /// <summary>The same counts from the server's summary, before the devices themselves are loaded (official fleetStatsOfSummary).</summary>
    public static AdminDeviceFleet Fleet(JsonElement summary)
    {
        // Totals come from the (overrides, devices) buckets themselves, so they hold for a fleet of any size.
        var buckets = summary.Rows("override_counts")
            .Select(row => (Overrides: Math.Max(0, row.Number("overrides")), Devices: Math.Max(0, row.Number("devices"))))
            .Where(bucket => bucket.Devices > 0).OrderByDescending(bucket => bucket.Overrides).ToArray();
        static int Capped(long value) => (int)Math.Min(value, int.MaxValue);
        int Devices(Func<int, bool> which) => Capped(buckets.Where(bucket => which(bucket.Overrides)).Sum(bucket => (long)bucket.Devices));
        var ranges = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var bucket in buckets)
        {
            var range = bucket.Overrides switch { 0 => "none", <= 2 => "1-2", <= 5 => "3-5", _ => "6+" };
            ranges[range] = Capped((long)ranges.GetValueOrDefault(range) + bucket.Devices);
        }
        var activity = summary.Member("activity") ?? default;
        int day = activity.Number("day"), week = activity.Number("week"), month = activity.Number("month"), older = activity.Number("older");
        var platforms = summary.Rows("platform_kinds").GroupBy(row => row.Text("kind")).ToDictionary(group => group.Key, group => group.Sum(row => row.Number("devices")), StringComparer.Ordinal);
        return new(summary.Number("accounts"), summary.Number("devices"), summary.Number("profiles"),
            Capped(buckets.Sum(bucket => (long)bucket.Overrides * bucket.Devices)), Devices(count => count > 0), new BucketedCounts(buckets), platforms, ranges,
            new Dictionary<string, int>(StringComparer.Ordinal) { ["<24h"] = day, ["<7d"] = week, ["<30d"] = month, [">30d"] = older + activity.Number("unknown") },
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["anomalies"] = summary.Number("flagged_devices"), ["recent"] = day + week, ["hdr"] = summary.Number("hdr_capable"),
                ["subtitle"] = Devices(count => count >= 3), ["dormant"] = older,
            });
    }

    /// <summary>The buckets read as one list of per-device counts, highest first, without writing it out: the histogram samples a few of them.</summary>
    private sealed class BucketedCounts : IReadOnlyList<int>
    {
        private readonly (int Overrides, int Devices)[] _buckets;
        private readonly long[] _ends;
        public BucketedCounts((int Overrides, int Devices)[] buckets)
        {
            _buckets = buckets; _ends = new long[buckets.Length]; long end = 0;
            for (var i = 0; i < buckets.Length; i++) _ends[i] = end += buckets[i].Devices;
        }
        public int Count => _ends.Length == 0 ? 0 : (int)Math.Min(_ends[^1], int.MaxValue);
        public int this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                var found = Array.BinarySearch(_ends, index + 1L);
                return _buckets[found >= 0 ? found : ~found].Overrides;
            }
        }
        public IEnumerator<int> GetEnumerator()
        {
            foreach (var bucket in _buckets)
                for (var i = 0; i < bucket.Devices; i++) yield return bucket.Overrides;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The server's median overrides per device family, over every device.</summary>
    public static IReadOnlyDictionary<string, int> Medians(JsonElement summary) =>
        summary.Rows("platform_kinds").GroupBy(row => row.Text("kind")).ToDictionary(group => group.Key, group => group.First().Number("median_overrides"), StringComparer.Ordinal);

    /// <summary>An account's devices as the full list has them: each row with its owner.</summary>
    public static IReadOnlyList<JsonElement> OwnedBy(IReadOnlyList<JsonElement> devices, string userId, string username, string email) => devices.Select(device =>
    {
        var row = JsonNode.Parse(device.GetRawText())!.AsObject();
        row["user_id"] = userId; row["username"] = username; row["email"] = email;
        return JsonSerializer.SerializeToElement(row);
    }).OrderByDescending(row => row.Text("last_updated"), StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Flags devices whose override pattern is unusual among their platform peers: far above the median, or dormant for 30+ days yet still overriding.
    /// <paramref name="medians"/> covers every device; pass it when <paramref name="devices"/> is only some of them.
    /// </summary>
    public static IReadOnlyDictionary<string, AdminDeviceAnomaly> Anomalies(IReadOnlyList<JsonElement> devices, DateTimeOffset now, IReadOnlyDictionary<string, int>? medians = null)
    {
        var result = new Dictionary<string, AdminDeviceAnomaly>(StringComparer.Ordinal);
        if (devices.Count == 0) return result;
        medians ??= devices.GroupBy(row => Platform(row.Text("device_platform"))).ToDictionary(group => group.Key,
            group => { var counts = group.Select(row => row.Number("override_count")).Order().ToArray(); return counts[counts.Length / 2]; });
        foreach (var row in devices)
        {
            var platform = Platform(row.Text("device_platform")); var count = row.Number("override_count"); var median = medians.GetValueOrDefault(platform);
            var outlier = count >= 6 || median > 0 && count >= median * 2 && count >= 4;
            var days = Age(row, now); var stale = (days ?? 0) > 30 && count > 0;
            if (!outlier && !stale) continue;
            var platformText = PlatformKindLabel(platform).ToLowerInvariant();
            var summary = new List<string>(); var detail = new List<string>();
            if (outlier)
            {
                double? ratio = median > 0 ? Math.Round(count / (double)median * 10, MidpointRounding.AwayFromZero) / 10 : null;
                summary.Add(ratio is >= 1.2 ? T("web.admin.devices.anomaly.summaryRatio", ("count", count), ("count_text", count), ("ratio", FormatDecimal(ratio.Value, 1)), ("platform", platformText))
                    : T("web.admin.devices.anomaly.summaryCount", ("count", count), ("count_text", count)));
                detail.Add(median > 0 ? T("web.admin.devices.anomaly.detailMedian", ("count", count), ("count_text", count), ("ratio", FormatDecimal(ratio ?? 0, 1)), ("platform", platformText), ("median", FormatDecimal(median, 2)))
                    : T("web.admin.devices.anomaly.detailTypical", ("count", count), ("count_text", count), ("platform", platformText)));
            }
            if (stale)
            {
                var floor = (int)Math.Floor(days ?? 0);
                summary.Add(T("web.admin.devices.anomaly.summaryStale", ("days", floor)));
                detail.Add(T("web.admin.devices.anomaly.detailStale", ("days", floor), ("days_text", floor)));
            }
            result[DeviceKey(row)] = new(outlier, stale, count, median, platform, stale ? (int)Math.Floor(days ?? 0) : null,
                summary.Count > 1 ? T("web.admin.devices.anomaly.summarySeparator", ("first", summary[0]), ("second", summary[1])) : summary[0],
                detail.Count > 1 ? T("web.admin.devices.anomaly.detailJoin", ("first", detail[0]), ("second", detail[1])) : detail[0]);
        }
        return result;
    }

    public static bool SavedView(JsonElement row, string view, IReadOnlySet<string> anomalies, DateTimeOffset now) => view switch
    {
        "anomalies" => anomalies.Contains(DeviceKey(row)),
        "recent" => (Age(row, now) ?? double.PositiveInfinity) < 7,
        "hdr" => Regex.IsMatch((row.Text("device_platform") + " " + row.Text("device_name")).ToLowerInvariant(), "tv|appletv|tvos|shield"),
        "subtitle" => row.Number("override_count") >= 3,
        "dormant" => (Age(row, now) ?? 0) > 30,
        _ => true,
    };

    // ----- per-setting rows -----
    /// <summary>The string form the admin controls edit: null and absent are empty, scalars print as themselves, structures as JSON.</summary>
    public static string ValueString(JsonElement? value) => value is not { } v || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? ""
        : v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText();

    /// <summary>Re-types an edited string through the manifest. Throws <see cref="ArgumentException"/> with the official message for a bad number or JSON.</summary>
    public static JsonElement ValueFromString(string key, string raw)
    {
        var definition = Definition(key); var trimmed = raw.Trim();
        if (definition?.Data.Member("value_schema") is { } schema && schema.Flag("nullable") && trimmed.Length == 0) return JsonSerializer.SerializeToElement((object?)null);
        switch (definition?.Type)
        {
            case "boolean": return JsonSerializer.SerializeToElement(trimmed == "true");
            case "integer" or "number":
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed))
                    throw new ArgumentException(T("web.common.settingValue.notANumber", ("key", key), ("raw", raw)));
                return definition.Type == "integer" ? JsonSerializer.SerializeToElement((long)Math.Truncate(parsed)) : JsonSerializer.SerializeToElement(parsed);
            case "object":
                try { using var document = JsonDocument.Parse(trimmed); return document.RootElement.Clone(); }
                catch (JsonException) { throw new ArgumentException(T("web.common.settingValue.invalidJson", ("key", key))); }
            default: return JsonSerializer.SerializeToElement(raw);
        }
    }

    /// <summary>
    /// The step the official slider (Radix) moves by: the manifest's <c>step</c>, else 1. Page Up and Page Down, and an arrow with Shift, move ten steps.
    /// The range is the manifest's <c>minimum</c> and <c>maximum</c>, else 0 and 100.
    /// </summary>
    public static double SliderStep(DeviceSettingDefinition definition) =>
        definition.Schema.TryGetProperty("step", out var step) && step.ValueKind == JsonValueKind.Number && step.GetDouble() is > 0 and var value && double.IsFinite(value) ? value : 1;

    /// <summary>The fraction digits a number setting's step implies (0.05 gives 2; an integer setting has none), six at most.</summary>
    public static int StepDigits(DeviceSettingDefinition definition)
    {
        if (definition.Type == "integer") return 0;
        var step = (decimal)SliderStep(definition); var digits = 0;
        while (digits < 6 && step != decimal.Truncate(step)) { step *= 10; digits++; }
        return digits;
    }

    /// <summary>The value beside the official slider (<c>SettingSlider</c>): the shown value at the step's precision, with the manifest's unit as <c>formatWithUnit</c> prints it.</summary>
    public static string SliderReadout(DeviceSettingDefinition definition, double shown)
    {
        var text = Math.Round(shown, StepDigits(definition), MidpointRounding.AwayFromZero).ToString("R", CultureInfo.InvariantCulture);
        var unit = definition.Data.Text("unit");
        return unit.Length > 0 ? FormatWithUnit(text, unit) : text;
    }

    private static readonly int[] AccentHues = [12, 38, 145, 195, 220, 265, 295, 335];
    /// <summary>The hue (of <c>hsl(hue 70% 62%)</c>) the official profile tabs and bar take from a profile id: a 31-multiplier string hash over the UTF-16 units.</summary>
    public static int ProfileAccentHue(string profileId)
    {
        var hash = 0; foreach (var unit in profileId) hash = unchecked(hash * 31 + unit);
        return AccentHues[(int)(Math.Abs((long)hash) % AccentHues.Length)];
    }

    /// <summary>
    /// What a number control writes when its box reports <paramref name="next"/>: the value at the step's precision, or null when
    /// nothing changed. The box shows ten significant digits, so its own text read back on focus loss can differ from the stored
    /// value by that much; that is not a change, and a stored value the step would not produce is never rewritten by it.
    /// </summary>
    public static string? NumberChange(DeviceSettingDefinition definition, double current, double next)
    {
        if (!double.IsFinite(next) || Math.Abs(next - current) <= 1e-9 * Math.Max(1, Math.Abs(current))) return null;
        var snapped = Math.Round(next, StepDigits(definition), MidpointRounding.AwayFromZero);
        return snapped == current ? null : snapped.ToString("R", CultureInfo.InvariantCulture);
    }

    public static string ControlKind(DeviceSettingDefinition definition)
    {
        if (definition.Data.TryGetProperty("recommended_control", out var recommended) && recommended.ValueKind == JsonValueKind.String)
        {
            var control = recommended.GetString();
            if (control is "switch" or "select" or "slider" or "stepper" or "panel" or "text") return control;
        }
        if (definition.Type == "boolean") return "switch";
        if (definition.Type is "enum" or "language_tag") return "select";
        return definition.Type is "integer" or "number" ? "slider" : "text";
    }
    /// <summary>Object-valued settings and panels have no inline widget: they open a bespoke panel or raw JSON.</summary>
    public static bool IsStructured(DeviceSettingDefinition? definition) => definition == null || definition.Type == "object" || ControlKind(definition) == "panel";
    public static string DefaultString(DeviceSettingDefinition definition) => ValueString(definition.Data.Member("default_value"));
    public static string Label(DeviceSettingDefinition definition) => definition.Label;
    private static JsonElement? Bound(DeviceSettingDefinition definition, string name) => definition.Schema.Member(name);

    /// <summary>The select entries: enum members in manifest order, a leading unset entry for a nullable value, languages from the catalog, and the bandwidth ladder for a numeric cap.</summary>
    public static IReadOnlyList<(string Value, string Label)> Options(DeviceSettingDefinition definition, string current)
    {
        if (definition.Type == "language_tag")
        {
            current = definition.PickerValue(current);
            var audio = definition.Key == PlaybackAudioLanguage.Key;
            var unset = audio ? PlaybackAudioLanguage.UnsetLabel(definition.ManifestRevision) : definition.Data.Text("unset_label");
            var rows = new List<(string, string)> { ("", unset.Length > 0 ? unset : T("web.settings.value.unset")) };
            if (audio && (definition.ManifestRevision is >= 9 and < PlaybackAudioLanguage.OriginalByDefaultRevision ||
                PlaybackAudioLanguage.IsOriginal(current)))
                rows.Add((PlaybackAudioLanguage.PickerValue(PlaybackAudioLanguage.Original, definition.ManifestRevision), PlaybackAudioLanguage.OriginalLabel));
            rows.AddRange(MediaLanguageCatalog.All.Select(language => (language.Code, language.Label)));
            if (current.Length > 0 && rows.All(row => row.Item1 != current)) rows.Add((current, current));
            return rows;
        }
        var members = definition.Options.ToList();
        if (definition.Schema.Flag("nullable")) members.Insert(0, ("", T("web.settings.value.unset")));
        var numeric = definition.Type is "integer" or "number";
        if (!numeric || members.Any(x => x.Value.Length > 0)) return members;
        var min = Bound(definition, "minimum") is { ValueKind: JsonValueKind.Number } lo ? lo.GetDouble() : 0; var max = Bound(definition, "maximum") is { ValueKind: JsonValueKind.Number } hi ? hi.GetDouble() : double.MaxValue;
        var ladder = new[] { 1500, 2000, 4000, 6000, 10000, 15000, 20000, 40000, 60000, 100000, 200000 }.Where(kbps => kbps >= min && kbps <= max)
            .Select(kbps => (kbps.ToString(CultureInfo.InvariantCulture), FormatBitrate(kbps))).ToList();
        if (current.Length > 0 && ladder.All(x => x.Item1 != current) && double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
        { ladder.Add((current, FormatBitrate(parsed))); ladder.Sort((a, b) => double.Parse(a.Item1, CultureInfo.InvariantCulture).CompareTo(double.Parse(b.Item1, CultureInfo.InvariantCulture))); }
        ladder.Insert(0, ("", definition.Data.Text("unit") == "kbps" ? T("web.settings.value.noLimit") : T("web.settings.value.unset")));
        return ladder;
    }
    public static string FormatBitrate(double kbps) => kbps >= 1000
        ? T("web.common.format.bitrate.mbps", ("rate", FormatDecimal(kbps / 1000, 1))) : T("web.common.format.bitrate.kbps", ("rate", FormatDecimal(kbps, 0)));

    /// <summary>A stored value as the official rows print it.</summary>
    public static string FormatValue(string key, string? value, int? revision = null)
    {
        var definition = Definition(key, revision);
        if (definition?.Key == PlaybackAudioLanguage.Key) value = definition.PickerValue(value ?? "");
        if (definition == null) return value ?? T("web.settings.value.unset");
        if (ControlKind(definition) == "switch") return value == "true" ? T("web.settings.value.enabled") : T("web.settings.value.disabled");
        var unit = definition.Data.Text("unit");
        if (definition.Type == "language_tag") return Options(definition, value ?? "").FirstOrDefault(x => x.Value == (value ?? "")).Label ?? (string.IsNullOrEmpty(value) ? T("web.settings.value.unset") : value);
        if (definition.Options.Length > 0)
        {
            var fallback = value ?? DefaultString(definition);
            foreach (var option in definition.Options) if (option.Value == fallback) return option.Label;
            return fallback.Length > 0 ? fallback : T("web.settings.value.unset");
        }
        if (unit == "kbps")
        {
            var raw = value is null ? "" : value.Length > 0 ? value : DefaultString(definition);
            return raw.Length > 0 && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var kbps) && double.IsFinite(kbps) ? FormatBitrate(kbps) : T("web.settings.value.noLimit");
        }
        if (unit.Length > 0) return FormatWithUnit(value ?? (DefaultString(definition) is { Length: > 0 } d ? d : "0"), unit);
        if (definition.Type == "object") return string.IsNullOrEmpty(value) ? T("web.settings.value.usingFallback") : T("web.settings.value.custom");
        return !string.IsNullOrEmpty(value) ? value : DefaultString(definition) is { Length: > 0 } fallbackValue ? fallbackValue : T("web.settings.value.unset");
    }
    private static string FormatWithUnit(string value, string unit)
    {
        var key = unit switch { "milliseconds" => "web.settings.value.milliseconds", "seconds" => "web.settings.value.seconds", "minutes" => "web.settings.value.minutes", "episodes" => "web.settings.value.episodes", _ => "" };
        if (key.Length == 0 || value.Length == 0 || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)) return value + " " + unit;
        return T(key, ("count", count), ("value", value));
    }

    internal static bool MatchesOverride(JsonElement row, string profile, string device) =>
        row.Text("scope") == "profile_device" && row.Text("profile_id") == profile && row.Text("device_id") == device;

    public static IReadOnlyList<JsonElement> UpsertOverride(IReadOnlyList<JsonElement> rows, JsonElement stored)
    {
        var profile = stored.Text("profile_id");
        var device = stored.Text("device_id");
        var key = stored.Text("key");
        var next = rows.ToList();
        Upsert(key, stored);
        if (IntroSkipCompanion(key) is { } companion)
        {
            var mirror = JsonNode.Parse(stored.GetRawText())!.AsObject();
            mirror["key"] = companion;
            mirror["value"] = key == "playback.intro_skip_mode"
                ? JsonValue.Create(stored.Text("value") == "always")
                : JsonValue.Create(stored.Flag("value") ? "always" : "ask");
            Upsert(companion, JsonSerializer.SerializeToElement(mirror));
        }
        return next;

        void Upsert(string rowKey, JsonElement value)
        {
            var index = next.FindIndex(row => MatchesOverride(row, profile, device) && row.Text("key") == rowKey);
            if (index < 0) next.Add(value);
            else next[index] = value;
        }
    }

    internal static string? IntroSkipCompanion(string key)
    {
        const string autoSkip = "playback.auto_skip_intro", skipMode = "playback.intro_skip_mode";
        return key switch { autoSkip => skipMode, skipMode => autoSkip, _ => null };
    }

    public static IEnumerable<string> OverrideResetKeys(IEnumerable<string> keys)
    {
        var cleared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!cleared.Add(key)) continue;
            if (IntroSkipCompanion(key) is { } companion) cleared.Add(companion);
            yield return key;
        }
    }

    public static IReadOnlyList<JsonElement> RemoveOverride(IReadOnlyList<JsonElement> rows, string profile, string device, string key)
    {
        var mirror = IntroSkipCompanion(key);
        return rows.Where(row => !MatchesOverride(row, profile, device) || row.Text("key") != key && row.Text("key") != mirror).ToArray();
    }

    /// <summary>What a setting resolves to for a profile on a device that stores no value of its own, following the key's resolution order.</summary>
    public static AdminInheritedValue Inherited(DeviceSettingDefinition definition, string profileId, string profileName, IReadOnlyList<JsonElement> values)
    {
        string? varies = null;
        foreach (var scopeValue in definition.Data.Rows("resolution_order"))
        {
            var scope = scopeValue.GetString();
            if (scope == "profile_device") continue;
            if (scope == "profile")
            {
                var stored = values.FirstOrDefault(x => x.Text("key") == definition.Key && x.Text("scope") == "profile" && x.Text("profile_id") == profileId);
                if (stored.ValueKind == JsonValueKind.Object) { var raw = ValueString(stored.Member("value")); return new(profileName, varies, FormatValue(definition.Key, raw, definition.ManifestRevision), raw); }
            }
            var scopeKind = scope switch { "profile_client" => "app family", "profile_library" => "library", "profile_series" => "series", _ => null };
            if (scopeKind != null && varies == null && values.Any(x => x.Text("key") == definition.Key && x.Text("scope") == scope && x.Text("profile_id") == profileId)) varies = scopeKind;
            if (scope == "default") break;
        }
        var fallback = DefaultString(definition);
        return new(null, varies, definition.Type == "object" ? "" : FormatValue(definition.Key, fallback, definition.ManifestRevision), fallback);
    }
    public static string InheritedSource(AdminInheritedValue inherited)
    {
        var source = inherited.ProfileName != null ? T("web.admin.common.deviceOverrides.source.profile", ("name", inherited.ProfileName)) : T("web.admin.common.deviceOverrides.source.appDefault");
        return inherited.Varies == null ? source : T("web.admin.common.deviceOverrides.source.orVaries", ("source", source), ("scope", inherited.Varies.Replace(' ', '_')));
    }

    /// <summary>Pairwise inconsistencies among one profile's overrides on a device, keyed by setting key.</summary>
    public static IReadOnlyDictionary<string, AdminSettingAnomaly> Conflicts(IReadOnlyDictionary<string, string> overrides)
    {
        var result = new Dictionary<string, AdminSettingAnomaly>(StringComparer.Ordinal);
        string? Get(string key) => overrides.TryGetValue(key, out var value) ? value : null;
        if (Get("player.hdr_enabled") == "false" && Get("player.dv_profile7_hdr10_fallback") == "true")
        {
            result["player.dv_profile7_hdr10_fallback"] = new("conflict", T("web.admin.common.deviceOverrides.conflict.dvFallbackWithoutHdr"));
            result["player.hdr_enabled"] = new("conflict", T("web.admin.common.deviceOverrides.conflict.hdrWithDvFallback"));
        }
        if (Get("playback.auto_skip_credits") == "true" && Get("playback.auto_play_next") == "false")
            result["playback.auto_skip_credits"] = new("conflict", T("web.admin.common.deviceOverrides.conflict.skipCreditsWithoutAutoPlay"));
        return result;
    }

    /// <summary>The anomaly, if any, of one override row. Rows synthesized from a default are never flagged.</summary>
    public static AdminSettingAnomaly? RowAnomaly(string key, string value, bool isOverride, IReadOnlyDictionary<string, AdminSettingAnomaly> conflicts, int? deviceStaleDays)
    {
        if (!isOverride) return null;
        if (conflicts.TryGetValue(key, out var conflict)) return conflict;
        var definition = Definition(key);
        if (definition != null && ControlKind(definition) == "slider" && Bound(definition, "minimum") is { ValueKind: JsonValueKind.Number } lo && Bound(definition, "maximum") is { ValueKind: JsonValueKind.Number } hi
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.TryParse(DefaultString(definition).Length == 0 ? "0" : DefaultString(definition), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && double.IsFinite(v) && double.IsFinite(d))
        {
            var range = Math.Abs(hi.GetDouble() - lo.GetDouble());
            if (range > 0 && Math.Abs(v - d) / range >= 0.4)
            {
                var unit = definition.Data.Text("unit") is { Length: > 0 } u ? " " + u : "";
                return new("extreme", T("web.admin.common.deviceOverrides.anomaly.extreme", ("value", FormatDecimal(v, 4) + unit), ("default_value", FormatDecimal(d, 4) + unit)));
            }
        }
        if (deviceStaleDays is > 30) return new("stale", T("web.admin.common.deviceOverrides.anomaly.stale", ("count", deviceStaleDays), ("count_text", deviceStaleDays)));
        return null;
    }
}
