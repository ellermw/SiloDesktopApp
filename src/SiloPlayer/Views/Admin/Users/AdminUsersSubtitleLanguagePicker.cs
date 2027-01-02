using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersFormKit;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

internal sealed class AdminUsersSubtitleLanguagePicker
{
    private const string Other = "__other__";
    private readonly ComboBox _choice;
    private readonly TextBox _code = new();

    internal StackPanel Content { get; }
    internal event Action? Changed;

    internal AdminUsersSubtitleLanguagePicker(string key, string label, string? current, bool allowNone)
    {
        var choices = new List<(string Value, string Label)>();
        if (allowNone) choices.Add(("", AppStrings.Get("settingsManifest." + key + ".unsetLabel")));
        var currentIdentity = LanguageIdentity(current ?? "");
        var found = false;
        foreach (var language in MediaLanguageCatalog.All)
        {
            var takeCurrent = current is { Length: > 0 } && LanguageIdentity(language.Code) == currentIdentity;
            var value = takeCurrent ? current! : language.Code;
            choices.Add((value, LanguageName(value)));
            found |= takeCurrent;
        }
        if (!found && current is { Length: > 0 })
            choices.Insert(allowNone ? 1 : 0, (current, LanguageName(current)));
        choices.Add((Other, AppStrings.Get("web.settings.languageSelect.otherChoice")));

        var codeLabel = AppStrings.Get("web.settings.languageSelect.codeLabel");
        _code.PlaceholderText = AppStrings.Get("web.settings.languageSelect.codePlaceholder");
        AutomationProperties.SetName(_code, codeLabel);
        AutomationProperties.SetAutomationId(_code, "SubtitleLanguageCode");
        var invalid = Problem();
        var codeField = Field(codeLabel, _code, invalid);
        codeField.Visibility = Visibility.Collapsed;
        _choice = Select(label, choices, current ?? "", value =>
        {
            codeField.Visibility = value == Other ? Visibility.Visible : Visibility.Collapsed;
            if (value == Other) _code.DispatcherQueue.TryEnqueue(() =>
            {
                if (_code.IsLoaded && codeField.Visibility == Visibility.Visible) _code.Focus(FocusState.Programmatic);
            });
            Changed?.Invoke();
        });
        if (!allowNone && current == null) _choice.SelectedIndex = -1;
        _choice.PlaceholderText = label;
        AutomationProperties.SetAutomationId(_choice, allowNone ? "SettingValue" : "ChooseSubtitleLanguage");
        _code.TextChanged += (_, _) =>
        {
            var value = _code.Text.Trim();
            Say(invalid, value.Length > 0 && !AdminUserSubtitlePreferences.IsConcreteLanguage(value)
                ? AppStrings.Get("web.settings.languageSelect.invalid") : null);
            Changed?.Invoke();
        };
        Content = Field(label, _choice, codeField);
    }

    internal bool TryRead(out string? language)
    {
        language = null;
        if (_choice.SelectedItem is not ComboBoxItem { Tag: string selected }) return false;
        if (selected.Length == 0) return true; // The explicit None option in nullable editors.
        if (selected == Other) selected = _code.Text.Trim();
        if (!AdminUserSubtitlePreferences.IsConcreteLanguage(selected)) return false;
        language = selected;
        return true;
    }

    internal static string LanguageName(string code) => AdminLibrarySettingsRules.SavedLanguageName(code);

    private static string LanguageIdentity(string tag)
    {
        var normalized = tag.Replace('_', '-').ToLowerInvariant();
        var separator = normalized.IndexOf('-');
        return MediaLanguageCatalog.Normalize(normalized) + (separator < 0 ? "" : normalized[separator..]);
    }
}
