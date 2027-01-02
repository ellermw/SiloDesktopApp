using SiloPlayer.Core.Localization;
using System.Text.Json.Nodes;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using static SiloPlayer.Views.Admin.AdminUsersUi;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    private long _homeReadGeneration;

    private async Task ReadPreferencesAsync(long generation, string root)
    {
        await DocumentAsync("settings-capabilities", "/api/v2/settings/contract/capabilities", generation);
        if (!_workspace.IsCurrent(generation) || _loadErrors.ContainsKey("settings-capabilities") ||
            !AdminUsersRules.Available(Document("settings-capabilities"))) return;
        await Task.WhenAll(
            RowsAsync("settings", root + "/settings/values", generation, limit: 200),
            RowsAsync("profiles", root + "/profiles", generation, true),
            Feature("account_devices") ? RowsAsync("devices", root + "/devices", generation, true) : Task.CompletedTask,
            DocumentAsync("manifest", "/api/v2/settings/contract", generation));
        if (!CanPublish(generation)) return;
        _settingIdentity = SelectedPreferenceLevel(PreferenceLevels());
        if (_settingIdentity?.Scope == "profile" && Feature("profile_sections"))
        {
            var path = HomePath(root, _settingIdentity);
            var settings = new ReadScope(path + "/settings?scope=home", 100, true);
            var overrides = new ReadScope(path + "?scope=home", 100, true);
            if (_data.Scopes.TryGetValue("home-settings", out var fromSettings) && fromSettings != settings ||
                _data.Scopes.TryGetValue("home-overrides", out var fromOverrides) && fromOverrides != overrides)
            {
                EvictRead(_data, "home-settings"); EvictRead(_data, "home-overrides");
            }
            _homeReadGeneration = generation;
            await Task.WhenAll(RowsAsync("home-settings", settings.Query, generation, true), RowsAsync("home-overrides", overrides.Query, generation, true));
            if (!CanPublish(generation)) return;
            _homeReadGeneration = 0;
            if (_data.Fresh.ContainsKey("home-settings") && _data.Fresh.ContainsKey("home-overrides"))
                AcceptReloadReadback(generation, overrides.Query);
            QueueReadRender(generation);
        }
    }
    private static string HomePath(string root, AdminUserSettingIdentity identity) => root + "/profiles/" + AdminUsersApi.Segment(identity.ProfileId!) + "/sections";
    private AdminUserSettingIdentity? SelectedPreferenceLevel(List<AdminUserSettingIdentity> levels) => _location.Get("level") is { } level
        ? levels.FirstOrDefault(identity => AdminUserPreferences.LevelId(identity) == level)
        : levels.FirstOrDefault(identity => identity.Scope == "profile") ?? levels.FirstOrDefault();
    private List<AdminUserSettingIdentity> PreferenceLevels()
    {
        var levels = new List<AdminUserSettingIdentity> { new("account") };
        foreach (var profile in Rows("profiles"))
        {
            var profileId = profile.Text("id"); levels.Add(new("profile", profileId));
            foreach (var family in AdminUserSettingIdentity.Families) levels.Add(new("profile_client", profileId, ClientFamily: family));
            foreach (var device in Rows("devices").Where(device => (device["profiles"] as JsonArray)?.OfType<JsonObject>().Any(row => row.Text("profile_id") == profileId) == true))
                levels.Add(new("profile_device", profileId, DeviceId: device.Text("device_id")));
        }
        foreach (var row in Rows("settings"))
        {
            var identity = AdminUserSettingIdentity.FromRow(row);
            if (!levels.Contains(identity)) levels.Add(identity);
        }
        if (_settingIdentity != null && (_settingIdentity.Scope == "account" || Rows("profiles").Any(row => row.Text("id") == _settingIdentity.ProfileId)) && !levels.Contains(_settingIdentity)) levels.Add(_settingIdentity);
        var scopes = Document("settings-capabilities")?["scopes"] as JsonArray;
        return levels.Where(identity => scopes?.OfType<JsonValue>().Any(scope => scope.TryGetValue<string>(out var value) && value == identity.Scope) == true).ToList();
    }
    // ── Rendering ─────────────────────────────────────────────────────────────────────────────────────────

    private string DeviceLevelName(string? deviceId) =>
        Rows("devices").FirstOrDefault(device => device.Text("device_id") == deviceId) is { } device ? device.Text("device_name", T("web.admin.users.detail.common.unnamedDevice")) : T("web.admin.users.detail.preferences.levels.deviceById", ("id", deviceId ?? ""));

    private string LevelName(AdminUserSettingIdentity identity) => identity.Scope switch
    {
        "account" => T("web.admin.users.detail.preferences.levels.accountWide"),
        "profile" => T("web.admin.users.detail.preferences.levels.allDevices"),
        "profile_client" => T("web.admin.users.detail.preferences.levels.clientApps", ("family", identity.ClientFamily ?? "web")),
        "profile_device" => DeviceLevelName(identity.DeviceId),
        "profile_library" => T("web.admin.users.detail.preferences.levels.libraryById", ("id", identity.LibraryId ?? "")),
        _ => T("web.admin.users.detail.preferences.levels.series", ("id", identity.SeriesId ?? "")),
    };

    private string LevelProfile(AdminUserSettingIdentity identity) =>
        identity.ProfileId == null ? "" : Rows("profiles").FirstOrDefault(row => row.Text("id") == identity.ProfileId)?.Text("name") is { Length: > 0 } name ? name : T("web.admin.users.detail.preferences.levels.unknownProfile");

    private string LevelGroup(AdminUserSettingIdentity identity) => identity.Scope == "account"
        ? T("web.admin.users.detail.preferences.levels.accountGroup") : T("web.admin.users.detail.preferences.levels.profileGroup", ("profile", LevelProfile(identity)));

    private int LevelCount(AdminUserSettingIdentity identity) => Rows("settings").Count(row => AdminUserSettingIdentity.FromRow(row) == identity);

    private List<JsonObject> PreferenceDefinitions(AdminUserSettingIdentity identity)
    {
        var definitions = (Document("manifest")?["definitions"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var revision = Document("settings-capabilities").Count("manifest_revision");
        return AdminUserSubtitlePreferences.InDisplayOrder(definitions)
            .Where(definition => AdminUserPreferences.Supports(definition, identity) &&
                (!AdminUserSubtitlePreferences.Includes(definition.Text("key")) || definition.Count("introduced_in") <= revision))
            .ToList();
    }

    internal static string PreferenceLabel(JsonObject definition)
    {
        var key = definition.Text("key");
        var label = definition.Text("label", key);
        return AdminUserSubtitlePreferences.Includes(key) ? AppStrings.Get("settingsManifest." + key + ".label", fallback: label) : label;
    }

    internal static string PreferenceDescription(JsonObject definition)
    {
        var key = definition.Text("key");
        var description = definition.Text("description");
        return AdminUserSubtitlePreferences.Includes(key)
            ? AppStrings.Get("settingsManifest." + key + ".description", fallback: description) : description;
    }

    private static string SettingValue(JsonNode? value)
    {
        if (value == null) return T("admin.native.users.prefs.stored");
        if (value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag)) return flag ? "On" : "Off";
        var text = value.Display();
        return text.Length > 80 ? text[..79] + "…" : text;
    }

    private FrameworkElement PreferencesTab()
    {
        var capability = Document("settings-capabilities");
        if (capability == null) return Failure("settings-capabilities", T("web.admin.users.detail.preferences.tab.loadFailed"), Action(T("common.retry"), () => LoadAsync(_location)));
        if (!AdminUsersRules.Available(capability)) return Message(T("admin.native.users.prefs.unavailable"));
        if (!_rows.ContainsKey("settings")) return Failure(_loadErrors.ContainsKey("settings-capabilities") ? "settings-capabilities" : "settings",
            T("web.admin.users.detail.preferences.tab.loadFailed"), Action(T("common.retry"), () => LoadAsync(_location)));
        if (Document("manifest") == null) return Failure("manifest", T("web.admin.users.detail.preferences.tab.loadFailed"), Action(T("common.retry"), () => LoadAsync(_location)));
        var levels = PreferenceLevels();
        var identity = SelectedPreferenceLevel(levels);
        if (identity == null) return Message(AwaitingRead("profiles") ? "Loading Users…" : T("web.admin.users.detail.preferences.tab.noProfiles"));
        void Choose(string id)
        {
            var chosen = levels.FirstOrDefault(level => AdminUserPreferences.LevelId(level) == id);
            if (chosen == null || chosen == identity) return;
            _settingIdentity = chosen;
            Navigate(_review!.User.Text("id"), "preferences", AdminUserPreferences.LevelId(chosen));
        }
        var main = new StackPanel { Spacing = 16 };
        main.Children.Add(LevelCard(identity));
        if (_rows.GetValueOrDefault("settings") is { Complete: false } partial)
        {
            var more = new LogsWrapPanel { Spacing = 12, RowSpacing = 8 };
            more.Children.Add(Text(T("admin.native.users.prefs.partial"), 13, true));
            more.Children.Add(Action(T("admin.native.users.prefs.loadMore"), () => MoreAsync("settings"), partial.Items.Count < AdminUsersApi.MaxRows));
            main.Children.Add(more);
        }
        foreach (var unknown in StoredOnlyCards(identity)) main.Children.Add(unknown);
        if (identity.Scope == "profile" && Feature("profile_sections")) main.Children.Add(HomeSectionsCard(identity));

        var wideNav = (XamlRoot?.Size.Width ?? 1024) >= 761;
        if (!wideNav)
        {
            var select = Select(T("web.admin.users.detail.preferences.tab.levelSelectAria"),
                levels.Select(level => (AdminUserPreferences.LevelId(level), LevelProfile(level).Length > 0
                    ? T("web.admin.users.detail.preferences.tab.levelOption", ("profile", LevelProfile(level)), ("level", LevelName(level)), ("count", LevelCount(level)))
                    : T("web.admin.users.detail.preferences.tab.levelOptionNoProfile", ("level", LevelName(level)), ("count", LevelCount(level))))),
                AdminUserPreferences.LevelId(identity), Choose);
            var stack = new StackPanel { Spacing = 16 };
            stack.Children.Add(select); stack.Children.Add(main);
            return stack;
        }
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 208, MaxWidth = 288 }); grid.ColumnDefinitions.Add(new() { Width = new(3, GridUnitType.Star) });
        var nav = new StackPanel { Spacing = 0 };
        foreach (var group in levels.GroupBy(LevelGroup))
        {
            var title = Text(group.Key.ToUpper(CultureInfo.CurrentCulture), 11, true); title.FontWeight = FontWeights.SemiBold; title.CharacterSpacing = 80; title.TextTrimming = TextTrimming.CharacterEllipsis; title.TextWrapping = TextWrapping.NoWrap;
            title.Margin = new(12, 10, 12, 6); nav.Children.Add(title);
            foreach (var level in group)
            {
                var active = level == identity;
                var top = level.Scope is "account" or "profile";
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.Children.Add(Truncated(LevelName(level), 14, medium: active));
                var count = Text(LevelCount(level).ToString(CultureInfo.CurrentCulture), 12, true); count.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(count, 1); row.Children.Add(count);
                var button = new Button
                {
                    Content = row, Style = (Style)Application.Current.Resources["GhostButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 32, MinWidth = 0, Padding = new(top ? 12 : 28, 6, 12, 6), CornerRadius = new(8), Background = active ? Brush("AccentBackgroundBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                };
                AutomationProperties.SetName(button, LevelName(level) + " (" + LevelCount(level) + ")");
                AutomationProperties.SetAutomationId(button, "UsersLevel_" + AdminUserPreferences.LevelId(level));
                var id = AdminUserPreferences.LevelId(level);
                Wire(button, () => { Choose(id); return Task.CompletedTask; });
                nav.Children.Add(button);
            }
        }
        var navCard = Surface(new Border { Child = nav, Padding = new(8) });
        navCard.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetName(navCard, T("web.admin.users.detail.preferences.tab.levelsNavAria"));
        grid.Children.Add(navCard); Grid.SetColumn(main, 1); grid.Children.Add(main);
        return grid;
    }

    private FrameworkElement LevelCard(AdminUserSettingIdentity identity)
    {
        var profile = LevelProfile(identity);
        var title = identity.Scope == "account" ? LevelName(identity) : T("web.admin.users.detail.preferences.level.title", ("level", LevelName(identity)), ("profile", profile));
        var description = identity.Scope switch
        {
            "account" => T("web.admin.users.detail.preferences.level.descAccount"),
            "profile" => T("web.admin.users.detail.preferences.level.descProfile", ("profile", profile)),
            "profile_client" => T("web.admin.users.detail.preferences.level.descClient", ("profile", profile)),
            "profile_device" => T("web.admin.users.detail.preferences.level.descDevice", ("profile", profile)),
            "profile_library" => T("web.admin.users.detail.preferences.level.descLibrary", ("profile", profile)),
            _ => T("web.admin.users.detail.preferences.level.descSeries", ("profile", profile)),
        };
        var entries = Rows("settings").Where(row => AdminUserSettingIdentity.FromRow(row) == identity).ToList();
        var eligible = PreferenceDefinitions(identity);
        var complete = _rows.GetValueOrDefault("settings")?.Complete == true;
        var subtitles = complete ? AdminUserSubtitlePreferences.Inspect(identity, eligible, Rows("settings")) : default;
        var stored = eligible.Where(definition => entries.Any(row => row.Text("key") == definition.Text("key"))).ToList();
        var noteKey = stored.Select(definition => definition.Text("key")).Where(AdminUserSubtitlePreferences.Includes)
            .OrderByDescending(key => key == AdminUserSubtitlePreferences.Language).FirstOrDefault();
        var rows = new List<Border>();
        foreach (var definition in stored)
        {
            var key = definition.Text("key");
            var row = entries.First(item => item.Text("key") == key);
            rows.Add(SettingRow(identity, definition, row, subtitles.IsUnused(key), subtitles.LacksLanguage && key == noteKey));
        }
        UIElement body;
        if (rows.Count > 0) body = RowStack(rows);
        else
        {
            var empty = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            var heading = Medium(identity.Scope == "account" ? T("web.admin.users.detail.preferences.empty.accountTitle") : T("web.admin.users.detail.preferences.empty.profileTitle", ("profile", profile)), 14);
            heading.TextAlignment = TextAlignment.Center; empty.Children.Add(heading);
            var detail = Text(identity.Scope == "account" ? T("web.admin.users.detail.preferences.empty.accountDetail") : identity.Scope == "profile" ? T("web.admin.users.detail.preferences.empty.profileDetail") : T("web.admin.users.detail.preferences.empty.detail", ("profile", profile)), 13, true);
            detail.TextAlignment = TextAlignment.Center; empty.Children.Add(detail);
            body = new Border { Child = empty, Padding = new(Gutter, 40, Gutter, 40) };
        }
        var footer = new StackPanel { Spacing = 12 };
        var tools = new LogsWrapPanel { Spacing = 8, RowSpacing = 8 };
        if (Manage)
        {
            var addOptions = eligible.Where(definition => !entries.Any(row => row.Text("key") == definition.Text("key"))).ToList();
            var add = Select(T("admin.native.users.prefs.addSetting"), addOptions.Select(definition => (definition.Text("key"), PreferenceLabel(definition))), "", _ => { }, 240);
            foreach (var option in add.Items.OfType<ComboBoxItem>())
                option.IsEnabled = !subtitles.IsUnused((string)option.Tag);
            add.SelectedItem = add.Items.OfType<ComboBoxItem>().FirstOrDefault(option => option.IsEnabled);
            tools.Children.Add(add);
            tools.Children.Add(Wire(ActionButton(T("web.admin.users.detail.preferences.picker.addOne"), "plus", "OutlineButtonStyle", 32, T("admin.native.users.prefs.addSelected")),
                () => SettingAsync(identity, addOptions.First(definition => definition.Text("key") == LogsNativeUi.Selected(add)), null), add.SelectedItem != null && complete));
            tools.Children.Add(Wire(ActionButton(T("admin.native.users.prefs.chooseLevel")), NewPreferenceLevelAsync));
        }
        footer.Children.Add(tools);
        footer.Children.Add(Text(T("admin.native.users.prefs.note"), 12, true));
        return DetailCard(title, description, null, body, footer, "UsersPreferencesLevel");
    }

    private static string PreferenceValue(string key, JsonNode? value)
    {
        var code = value is JsonValue scalar && scalar.TryGetValue<string>(out var tag) ? tag : null;
        if (value != null && code == null) return SettingValue(value);
        return key switch
        {
            AdminUserSubtitlePreferences.Language or AdminUserSubtitlePreferences.Fallback => !string.IsNullOrEmpty(code)
                ? AdminUsersSubtitleLanguagePicker.LanguageName(code) : AppStrings.Get("settingsManifest." + key + ".unsetLabel"),
            AdminUserSubtitlePreferences.Mode => AppStrings.Get("settingsManifest.playback.subtitle_mode.option." + code, fallback: SettingValue(value)),
            _ => SettingValue(value),
        };
    }

    private Border SettingRow(AdminUserSettingIdentity identity, JsonObject definition, JsonObject row, bool unused, bool needsLanguage)
    {
        var key = definition.Text("key");
        var label = PreferenceLabel(definition);
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var copy = new StackPanel { Spacing = 2 };
        var name = Medium(label, 14); name.IsTextSelectionEnabled = true; copy.Children.Add(name);
        if (PreferenceDescription(definition) is { Length: > 0 } description) copy.Children.Add(Text(description, 12, true));
        var inherited = AdminUserSubtitlePreferences.Includes(key)
            ? AdminUserSubtitlePreferences.Replaces(definition, identity, Rows("settings"), LevelProfile(identity), value => PreferenceValue(key, value))
            : T("admin.native.users.prefs.afterReset", ("value", AdminUserPreferences.Inherited(definition, identity, Rows("settings"))));
        copy.Children.Add(Text(inherited, 12, true));
        if (needsLanguage)
        {
            var note = Text(AppStrings.Get("settings.subtitles.chooseLanguageNote"), 13);
            note.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Amber300, .9);
            copy.Children.Add(note);
        }
        grid.Children.Add(copy);
        var side = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var display = PreferenceValue(key, row["value"]);
        var value = Mono(display, 12); value.MaxWidth = 224; value.TextTrimming = TextTrimming.CharacterEllipsis; value.TextWrapping = TextWrapping.NoWrap; value.VerticalAlignment = VerticalAlignment.Center;
        if (unused) value.Opacity = 0.6;
        ToolTipService.SetToolTip(value, display);
        side.Children.Add(value);
        side.Children.Add(Wire(ActionButton(T("admin.native.users.prefs.viewJson"), null, "GhostButtonStyle", 28, "View JSON · " + key), () => SettingJsonAsync(row)));
        if (Manage)
        {
            side.Children.Add(Wire(ActionButton(T("admin.native.users.prefs.edit"), null, "OutlineButtonStyle", 28, "Edit · " + key), () => SettingAsync(identity, definition, row), !unused));
            side.Children.Add(Wire(IconAction("trash-2", T("web.admin.users.detail.preferences.row.removeAria", ("setting", label)), 28, 14), () => ResetSettingAsync(identity, row)));
        }
        if (_phone)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(side, 1); Grid.SetColumnSpan(side, 2);
        }
        else Grid.SetColumn(side, 1);
        grid.Children.Add(side);
        var result = new Border { Child = grid, Padding = new(Gutter, 12, Gutter, 12), BorderThickness = new(0, 1, 0, 0), BorderBrush = Tint("BorderBrush", 0.5) };
        if (AdminUserSubtitlePreferences.Includes(key)) AutomationProperties.SetAutomationId(result, "UserPreference_" + key);
        return result;
    }

    /// <summary>Stored rows the loaded manifest cannot edit: shown with their exact stored value and the same two actions.</summary>
    private IEnumerable<FrameworkElement> StoredOnlyCards(AdminUserSettingIdentity identity)
    {
        var eligible = PreferenceDefinitions(identity);
        var entries = Rows("settings").Where(row => AdminUserSettingIdentity.FromRow(row) == identity);
        var rows = new List<Border>();
        foreach (var row in entries.Where(row => !eligible.Any(definition => definition.Text("key") == row.Text("key"))))
        {
            var side = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var value = Mono(SettingValue(row["value"]), 12); value.MaxWidth = 224; value.TextTrimming = TextTrimming.CharacterEllipsis; value.TextWrapping = TextWrapping.NoWrap; side.Children.Add(value);
            side.Children.Add(Wire(ActionButton(T("admin.native.users.prefs.viewStored"), null, "GhostButtonStyle", 28), () => SettingJsonAsync(row)));
            if (Manage) side.Children.Add(Wire(IconAction("trash-2", T("web.admin.users.detail.preferences.row.removeAria", ("setting", row.Text("key"))), 28, 14), () => ResetSettingAsync(identity, row)));
            rows.Add(ListRow(null, row.Text("key"), T("web.admin.users.detail.preferences.row.notInVersion"), side, mono: true));
        }
        if (rows.Count > 0) yield return DetailCard(T("admin.native.users.prefs.unknownCard"), null, null, RowStack(rows), null, "UsersPreferencesStored");
    }

    private FrameworkElement HomeSectionsCard(AdminUserSettingIdentity identity)
    {
        var profile = LevelProfile(identity);
        var title = T("web.admin.users.detail.preferences.home.title", ("profile", profile));
        var path = HomePath(AdminUsersApi.UserPath(_review!.User.Text("id")), identity);
        var matched = _data.Scopes.GetValueOrDefault("home-settings") == new ReadScope(path + "/settings?scope=home", 100, true) &&
            _data.Scopes.GetValueOrDefault("home-overrides") == new ReadScope(path + "?scope=home", 100, true);
        if (!matched || _homeReadGeneration == _generation)
        {
            var waiting = _loadingLocation && !_loadErrors.ContainsKey("home-settings") && !_loadErrors.ContainsKey("home-overrides") && !_loadErrors.ContainsKey("settings-capabilities");
            return DetailCard(title, null, null, Empty(waiting ? "Loading Users…" : T("web.admin.users.detail.preferences.home.loadFailed", ("profile", profile))), null, "UsersPreferencesHome");
        }
        var rows = new List<Border>();
        foreach (var row in Rows("home-settings").OrderBy(row => row.Count("position")))
        {
            var id = row.Text("id");
            var side = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (Manage)
            {
                side.Children.Add(Wire(IconAction(row.Flag("hidden") ? "eye" : "eye-off", row.Flag("hidden") ? T("admin.native.users.prefs.show") : T("admin.native.users.prefs.hide"), 28, 14), () => ChangeHomeAsync(identity, id, !row.Flag("hidden"))));
                side.Children.Add(Wire(IconAction("arrow-up", T("admin.native.users.prefs.moveUp"), 28, 14), () => ChangeHomeAsync(identity, id, direction: -1)));
                side.Children.Add(Wire(IconAction("arrow-down", T("admin.native.users.prefs.moveDown"), 28, 14), () => ChangeHomeAsync(identity, id, direction: 1)));
            }
            var stateBadge = row.Flag("hidden") ? AdminLibrariesUi.Badge(T("admin.native.users.prefs.hidden"), AdminLibrariesUi.BadgeTone.Secondary) : AdminLibrariesUi.Badge(T("admin.native.users.prefs.shown"), AdminLibrariesUi.BadgeTone.Outline);
            var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            trailing.Children.Add(stateBadge); trailing.Children.Add(side);
            rows.Add(ListRow(null, row.Text("title", row.Text("default_title")), null, trailing));
        }
        UIElement? footer = null;
        if (Manage)
            footer = Wire(ActionButton(T("web.admin.users.detail.preferences.home.reset"), "rotate-cw", "OutlineButtonStyle", 32, T("admin.native.users.prefs.resetHome")), async () =>
            {
                var generation = _generation;
                var resetPath = path + "?scope=home";
                var baseline = await ReadResourceAsync(resetPath, generation);
                if (!JsonNode.DeepEquals(baseline.Body, Baselines("home-overrides").Single().Body)) throw new AdminUsersReviewRequiredException();
                await ConfirmAsync(new(T("web.admin.users.detail.preferences.home.resetTitle", ("profile", profile)), T("web.admin.users.detail.preferences.home.resetDescription", ("profile", profile)), T("web.admin.users.detail.preferences.home.resetConfirm")),
                    new(AdminUsersOperation.ResetSections, ResourceId: identity.ProfileId, Readbacks: [new(resetPath, baseline.Body!)]), expectedGeneration: generation);
            });
        return DetailCard(title, T("web.admin.users.detail.preferences.home.description", ("profile", profile)), null, rows.Count > 0 ? RowStack(rows) : Empty(T("admin.native.users.noRecords")), footer, "UsersPreferencesHome");
    }

    private async Task NewPreferenceLevelAsync()
    {
        var profile = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var row in Rows("profiles")) profile.Items.Add(new ComboBoxItem { Content = row.Text("name"), Tag = row.Text("id") });
        profile.SelectedItem = profile.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == _settingIdentity?.ProfileId) ?? profile.Items.OfType<ComboBoxItem>().FirstOrDefault();
        var scope = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (value, label) in new[] { ("profile_device", T("admin.native.users.prefs.levelDevice")), ("profile_client", T("admin.native.users.prefs.levelClient")), ("profile_library", T("admin.native.users.prefs.levelLibrary")), ("profile_series", T("admin.native.users.prefs.levelSeries")) })
            scope.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        scope.SelectedIndex = 0;
        var qualifier = new TextBox { MaxLength = 256 };
        var qualifierLabel = Text("", 14);
        void Describe() => qualifierLabel.Text = T((scope.SelectedItem as ComboBoxItem)?.Tag as string switch { "profile_client" => "admin.native.users.prefs.idClient", "profile_library" => "admin.native.users.prefs.idLibrary", "profile_series" => "admin.native.users.prefs.idSeries", _ => "admin.native.users.prefs.idDevice" });
        scope.SelectionChanged += (_, _) => Describe(); Describe();
        var error = AlertText();
        var panel = new StackPanel { Spacing = 16, MinWidth = 280 };
        panel.Children.Add(error);
        panel.Children.Add(AdminUsersFormKit.Field(T("admin.native.users.prefs.levelProfile"), profile));
        panel.Children.Add(AdminUsersFormKit.Field(T("admin.native.users.prefs.levelKind"), scope));
        var qualifierField = new StackPanel { Spacing = 6 }; qualifierField.Children.Add(qualifierLabel); qualifierField.Children.Add(qualifier);
        panel.Children.Add(qualifierField);
        var dialog = NewFormDialog(T("admin.native.users.prefs.chooseLevel"), panel, T("admin.native.users.prefs.choose"), AppStrings.Get("common.cancel", fallback: "Cancel"), 448);
        AdminUserSettingIdentity? selected = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var value = qualifier.Text.Trim();
                var profileId = (profile.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                selected = (scope.SelectedItem as ComboBoxItem)?.Tag as string switch
                {
                    "profile_device" => new("profile_device", profileId, DeviceId: value),
                    "profile_client" => new("profile_client", profileId, ClientFamily: value),
                    "profile_library" => new("profile_library", profileId, LibraryId: value),
                    _ => new("profile_series", profileId, SeriesId: value)
                };
                selected.Validate();
            }
            catch (ArgumentException) { Show(error, T("admin.native.users.prefs.idInvalid")); args.Cancel = true; qualifier.Focus(FocusState.Programmatic); }
        };
        _dialog = dialog; var generation = _generation;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && selected != null && _workspace.IsCurrent(generation))
            { _settingIdentity = selected; Navigate(_review!.User.Text("id"), "preferences", AdminUserPreferences.LevelId(selected)); }
        }
        finally { if (ReferenceEquals(_dialog, dialog)) _dialog = null; }
    }
    private async Task<List<AdminUsersReadback>> SettingReadbacksAsync(long generation)
    {
        if (_rows.GetValueOrDefault("settings") is not { Complete: true } state) throw new InvalidOperationException("Load a complete bounded settings snapshot before editing.");
        var result = new List<AdminUsersReadback>();
        foreach (var baseline in state.Baselines)
        {
            var doc = await ReadResourceAsync(baseline.Path, generation);
            if (!JsonNode.DeepEquals(doc.Body, baseline.Body)) throw new AdminUsersReviewRequiredException();
            result.Add(new(baseline.Path, doc.Body!));
        }
        return result;
    }
    private async Task SettingAsync(AdminUserSettingIdentity identity, JsonObject definition, JsonObject? row)
    {
        var generation = _generation;
        RequireGeneration(generation);
        if (FormBlocked(AdminUsersOperation.SetSetting)) return;
        var baselines = await SettingReadbacksAsync(generation);
        var review = await FreshReviewAsync(generation);
        RequireGeneration(generation);
        if (!_workspace.IsCurrent(generation) || XamlRoot == null) return;
        var key = definition.Text("key");
        // Device notifications may have replaced the live collection with just its first page during review.
        var rows = baselines.SelectMany(page => page.Body.Items()).OfType<JsonObject>().ToArray();
        var reviewed = rows.SingleOrDefault(item => item.Text("key") == key && AdminUserSettingIdentity.FromRow(item) == identity);
        if (!JsonNode.DeepEquals(row, reviewed)) throw new AdminUsersReviewRequiredException();
        var initial = reviewed != null ? reviewed["value"] : AdminUserSubtitlePreferences.Includes(key)
            ? AdminUserSubtitlePreferences.InheritedValue(definition, identity, rows) : definition["default_value"];
        var label = PreferenceLabel(definition);
        var schema = definition["value_schema"];
        var usesPicker = (key is AdminUserSubtitlePreferences.Language or AdminUserSubtitlePreferences.Fallback) &&
            schema.Text("type") == "language_tag";
        var picker = usesPicker ? new AdminUsersSubtitleLanguagePicker(key, label,
            initial is JsonValue scalar && scalar.TryGetValue<string>(out var language) ? language : null,
            allowNone: schema.Flag("nullable")) : null;
        var form = picker == null ? new AdminUsersSettingForm(definition, initial?.DeepClone()) : null;
        AdminUsersSubtitleLanguagePicker? prompt = null;
        var needsLanguage = false;
        if (key == AdminUserSubtitlePreferences.Mode)
        {
            var definitions = PreferenceDefinitions(identity);
            var usage = AdminUserSubtitlePreferences.Inspect(identity, definitions, rows);
            needsLanguage = !usage.HasLanguage;
            if (usage.PromptForAlways && AdminUsersRules.Feature(review.Capabilities, "settings_batch") &&
                definitions.Any(item => item.Text("key") == AdminUserSubtitlePreferences.Language))
            {
                if (FormBlocked(AdminUsersOperation.ChooseAlwaysOn)) return;
                prompt = new(AdminUserSubtitlePreferences.Language, AppStrings.Get("settings.subtitles.chooseLanguageTitle"), null, allowNone: false);
            }
        }
        var content = new StackPanel { Spacing = 12 };
        if (picker != null)
            content.Children.Add(Text(AppStrings.Get("settingsManifest." + key + ".description"), 14, true));
        content.Children.Add(picker?.Content ?? form!.Content);
        if (prompt != null)
        {
            prompt.Content.Visibility = RequiresLanguage() ? Visibility.Visible : Visibility.Collapsed;
            content.Children.Add(prompt.Content);
        }
        var spec = new FormDialogSpec
        {
            Title = label, Body = content, Review = review, MaxWidth = 512, AutomationId = "SettingForm",
            Primary = form?.RawJson == true ? T("web.admin.users.detail.preferences.json.save") : AppStrings.Get("common.save", fallback: "Save"), Saving = T("web.admin.users.detail.access.card.saving"),
            FailureText = T("admin.native.users.confirmFailed"),
            Footnote = () => RequiresLanguage() && prompt == null ? T("admin.native.users.prefs.languageFirst") : "",
            CanSave = () => RequiresLanguage() ? prompt?.TryRead(out _) == true : picker?.TryRead(out _) ?? true,
            OnChanged = callback =>
            {
                if (picker != null) picker.Changed += callback;
                if (prompt != null) prompt.Changed += callback;
                if (form != null) form.Changed += () =>
                {
                    if (prompt != null) prompt.Content.Visibility = RequiresLanguage() ? Visibility.Visible : Visibility.Collapsed;
                    callback();
                };
            },
            Build = _ =>
            {
                if (RequiresLanguage())
                    return prompt != null && prompt.TryRead(out var chosen) ? new(AdminUsersOperation.ChooseAlwaysOn,
                        new JsonObject { ["language"] = chosen }, Identity: identity, Readbacks: baselines) : null;

                (bool Ok, JsonNode? Value) read = picker == null ? form!.Read() :
                    (picker.TryRead(out var selected), JsonValue.Create(selected));
                return read.Ok ? new(AdminUsersOperation.SetSetting, new JsonObject { ["value"] = read.Value },
                    Identity: identity, SettingKey: key, Readbacks: baselines) : null;
            },
        };
        var result = await FormDialogAsync(spec, generation);
        if (result != null) { RequireGeneration(generation); await LoadAsync(_location); }

        bool RequiresLanguage() => needsLanguage && form?.SelectedChoice == "always";
    }
    private async Task ResetSettingAsync(AdminUserSettingIdentity identity, JsonObject row)
    {
        var generation = _generation;
        RequireGeneration(generation);
        if (_rows.GetValueOrDefault("settings") is not { Complete: true } state) throw new InvalidOperationException("Load a complete bounded settings snapshot before editing.");
        // The submit guard compares with the collection the admin saw, including a row removed elsewhere.
        var baselines = state.Baselines.ToArray();
        var definition = (Document("manifest")?["definitions"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(item => item.Text("key") == row.Text("key"));
        var setting = definition == null ? row.Text("key") : PreferenceLabel(definition);
        var place = identity.Scope == "account" ? T("admin.native.users.prefs.placeAccount") : T("admin.native.users.prefs.placeLevel", ("level", LevelName(identity)), ("profile", LevelProfile(identity)));
        const string removal = "web.admin.users.detail.preferences.removal.";
        var key = row.Text("key");
        ConfirmText confirmation;
        if (definition != null && AdminUserSubtitlePreferences.Includes(key))
        {
            var profile = LevelProfile(identity);
            var destination = AdminUserSubtitlePreferences.ResolveInheritance(definition, identity,
                baselines.SelectMany(page => page.Body.Items()).OfType<JsonObject>());
            var value = PreferenceValue(key, destination.Value);
            if (destination.VariesBy != null)
                confirmation = new(T("web.admin.users.detail.preferences.row.removeAria", ("setting", setting)) + " " + place + "?",
                    T("admin.native.users.prefs.afterReset", ("value", destination.Describe(profile, value, preview: false))),
                    AppStrings.Get("common.remove", fallback: "Remove"));
            else if (destination.FromProfile)
                confirmation = new(T(removal + "titleProfile", ("profile", profile), ("place", place)),
                    T(removal + "toProfileWithValue", ("setting", setting), ("profile", profile), ("value", value), ("place", place)),
                    T(removal + "confirmProfile", ("profile", profile)));
            else confirmation = new(T(removal + "titleDefault"), T(removal + "toDefaultWithValue", ("setting", setting), ("value", value), ("place", place)),
                T(removal + "confirmDefault"));
        }
        else confirmation = new(T(removal + "titleDefault"), T(removal + "toDefault", ("setting", setting), ("place", place)), T(removal + "confirmDefault"));
        await ConfirmAsync(confirmation, new(AdminUsersOperation.ResetSetting, Identity: identity, SettingKey: key, Readbacks: baselines), expectedGeneration: generation);
    }
    private void RemoveResetPreference(AdminUserSettingIdentity identity, string key)
    {
        if (_rows.TryGetValue("settings", out var state) && AdminUserPreferences.RemoveStoredSetting(state.Items, identity, key) > 0)
            RenderAt();
    }

    private async Task SettingJsonAsync(JsonObject row)
    {
        var content = new TextBox { Text = row.ToJsonString(new() { WriteIndented = true }), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 580 };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = T("admin.native.users.prefs.storedTitle", ("key", row.Text("key"))), Content = content, CloseButtonText = T("admin.native.users.prefs.close") };
        _dialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { content.Text = ""; if (ReferenceEquals(_dialog, dialog)) _dialog = null; }
    }
    private async Task ChangeHomeAsync(AdminUserSettingIdentity identity, string sectionId, bool? hidden = null, int direction = 0)
    {
        var generation = _generation;
        RequireGeneration(generation);
        var root = AdminUsersApi.UserPath(_review!.User.Text("id")) + "/profiles/" + AdminUsersApi.Segment(identity.ProfileId!) + "/sections";
        var settings = await ReadResourceAsync(root + "/settings?scope=home", generation);
        var overrides = await ReadResourceAsync(root + "?scope=home", generation);
        if (!JsonNode.DeepEquals(settings.Body!.Items(), new JsonArray(Rows("home-settings").Select(row => (JsonNode)row.Copy()).ToArray())) ||
            !JsonNode.DeepEquals(overrides.Body!.Items(), new JsonArray(Rows("home-overrides").Select(row => (JsonNode)row.Copy()).ToArray()))) throw new AdminUsersReviewRequiredException();
        var body = new JsonObject { ["overrides"] = AdminUserHomeSections.Change(settings.Body!.Items(), overrides.Body!.Items(), sectionId, hidden, direction) };
        await QuickWriteAsync(new(AdminUsersOperation.SaveSections, body, identity.ProfileId, Readbacks: [new(root + "/settings?scope=home", settings.Body), new(root + "?scope=home", overrides.Body)]), T("web.admin.users.detail.preferences.home.saveFailed"), generation);
    }
}
