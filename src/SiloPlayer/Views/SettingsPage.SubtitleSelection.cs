using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;
using static SiloPlayer.Core.Api.SubtitleSelectionSettings;

namespace SiloPlayer.Views;

public sealed partial class SettingsPage
{
    private ContentDialog? _subtitleLanguagePrompt;
    private static IEnumerable<(string Tag, string Label)> NamedSubtitleLanguages(IReadOnlyList<string> suggestions) =>
        MediaLanguageCatalog.All.Select(language => (language.Code, language.Label))
            .Concat(suggestions.Where(MediaLanguageCatalog.IsLanguageTag)
                .Select(tag => (tag, MediaLanguageCatalog.Label(tag))))
            .DistinctBy(language => language.Item1, StringComparer.OrdinalIgnoreCase);

    private void SyncProfileSubtitleChoices()
    {
        var previous = _suppressEvents;
        _suppressEvents = true;
        try
        {
            var enabled = ViewModel.CanEditSubtitleSelection;
            var language = ViewModel.SubtitleLanguage;
            var mode = ViewModel.SubtitleMode;
            var fallback = ViewModel.SubtitleFallbackLanguage;
            SubtitleFallbackRow.Visibility = SubtitleFallbackSeparator.Visibility =
                fallback == null ? Visibility.Collapsed : Visibility.Visible;
            SelectComboBoxByTag(SubtitleModeComboBox, mode);
            SelectLanguage(SubtitleLanguageComboBox, LanguageKey, language);
            SelectLanguage(SubtitleFallbackComboBox, FallbackKey, fallback ?? "");
            SubtitleModeComboBox.IsEnabled = ForcedSubtitlesToggle.IsEnabled = enabled;
            SubtitleLanguageComboBox.IsEnabled = enabled && !LanguageUnused(mode);
            SubtitleFallbackComboBox.IsEnabled = enabled && fallback != null && !FallbackUnused(mode, language);
            SubtitleLanguageNote.Visibility = ViewModel.SubtitleLanguageKnown && NeedsLanguage(mode, language)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _suppressEvents = previous; }

        void SelectLanguage(ComboBox combo, string key, string value)
        {
            foreach (var tag in ViewModel.SubtitleSuggestions(key).Where(MediaLanguageCatalog.IsLanguageTag))
                if (!combo.Items.OfType<ComboBoxItem>().Any(item =>
                    string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase)))
                    combo.Items.Add(new ComboBoxItem { Tag = tag, Content = MediaLanguageCatalog.Label(tag) });
            SelectComboBoxByTag(combo, value);
        }
    }

    private async void SubtitleModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices || _suppressEvents || !ViewModel.CanEditSubtitleSelection ||
            SubtitleModeComboBox.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        var save = ViewModel.ChangeProfileSubtitleModeAsync(mode,
            (options, choose) => ShowSubtitleLanguageDialogAsync(SubtitleModeComboBox, "Subtitles", options, choose));
        SyncProfileSubtitleChoices();
        await save;
        SyncProfileSubtitleChoices();
        if (ActiveSettingsSection == "Subtitles") SubtitleModeComboBox.Focus(FocusState.Programmatic);
    }

    private async void SubtitleLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await ChangeSubtitleLanguageAsync(SubtitleLanguageComboBox, LanguageKey, ViewModel.SubtitleLanguage);

    private async void SubtitleFallbackComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await ChangeSubtitleLanguageAsync(SubtitleFallbackComboBox, FallbackKey, ViewModel.SubtitleFallbackLanguage);

    private async Task ChangeSubtitleLanguageAsync(ComboBox combo, string key, string? previous)
    {
        if (_suppressEvents || !ViewModel.CanEditSubtitleSelection || !combo.IsEnabled || previous == null ||
            combo.SelectedItem is not ComboBoxItem { Tag: string tag } || tag == previous) return;
        var save = ViewModel.ChangeProfileSubtitleLanguageAsync(key, tag);
        SyncProfileSubtitleChoices();
        await save;
        SyncProfileSubtitleChoices();
    }

    private async Task ShowSubtitleLanguageDialogAsync(ComboBox trigger, string section,
        IReadOnlyList<string> suggestions, Func<string, Task<bool>> choose)
    {
        var visit = _settingsVisit;
        var root = trigger.XamlRoot;
        var api = ViewModel.SubtitleSettingsApi;
        var identity = api.CaptureSettingsIdentityContext();
        var access = api.CaptureSettingsContext().Request.AccessGeneration;
        // Let the ComboBox popup retire before opening the dialog.
        await Task.Yield();
        bool Current() => root != null && trigger.XamlRoot == root && visit == _settingsVisit && ActiveSettingsSection == section &&
            api.IsCurrentSettingsIdentityContext(identity) && api.CaptureSettingsContext().Request.AccessGeneration == access;
        if (!Current()) return;

        var dialog = new ContentDialog
        {
            Title = L("settings.subtitles.chooseLanguageTitle", "Choose a subtitle language"),
            CloseButtonText = L("common.cancel", "Cancel"),
            XamlRoot = root,
        };
        var choices = new StackPanel { Spacing = 2 };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = Math.Min(380, root!.Size.Height / 2),
            Content = choices,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        var code = new TextBox
        {
            Header = L("web.settings.languageSelect.codeLabel", "Language code"),
            PlaceholderText = L("web.settings.languageSelect.codePlaceholder", "Language code, e.g. pt-BR"),
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var useCode = new Button { Content = L("web.settings.languageSelect.use", "Use") };
        var entry = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        entry.Children.Add(code);
        entry.Children.Add(useCode);
        content.Children.Add(entry);
        content.Children.Add(error);
        dialog.Content = content;

        var saving = false;
        var saved = false;
        dialog.Closing += (_, args) => args.Cancel = saving && !saved && Current();
        async Task Save(string tag)
        {
            if (!Current()) { dialog.Hide(); return; }
            if (saving) return;
            error.Text = "";
            saving = true;
            choices.IsHitTestVisible = false;
            entry.IsHitTestVisible = false;
            try
            {
                saved = await choose(tag);
                if (saved || !Current()) return;
                error.Text = section == "Subtitles" ? L("web.settings.subtitleAppearance.subtitleSettingSaveFailed", "Failed to save subtitle setting")
                    : L("web.settings.library.playbackSaveFailed", "Failed to update playback defaults");
            }
            finally
            {
                saving = false;
                choices.IsHitTestVisible = true;
                entry.IsHitTestVisible = true;
                if (saved || !Current()) dialog.Hide();
            }
        }

        foreach (var (tag, label) in NamedSubtitleLanguages(suggestions))
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            button.Click += async (_, _) => await Save(tag);
            choices.Children.Add(button);
        }
        var other = new Button { Content = L("web.settings.languageSelect.otherChoice", "Other…") };
        other.Click += (_, _) =>
        {
            if (saving) return;
            entry.Visibility = Visibility.Visible;
            code.Focus(FocusState.Programmatic);
        };
        choices.Children.Add(other);
        async Task SaveCode()
        {
            if (saving) return;
            var tag = code.Text.Trim().Replace('_', '-');
            if (!MediaLanguageCatalog.IsLanguageTag(tag))
            {
                error.Text = L("web.settings.languageSelect.invalid", "Enter a valid language tag.");
                return;
            }
            await Save(tag);
        }
        useCode.Click += async (_, _) => await SaveCode();
        code.KeyDown += async (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            await SaveCode();
        };
        _subtitleLanguagePrompt = dialog;
        try { await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { /* Another dialog won the root. No choice was made. */ }
        finally { if (ReferenceEquals(_subtitleLanguagePrompt, dialog)) _subtitleLanguagePrompt = null; }
    }

    private void AddLibrarySubtitleRows(StackPanel panel, LibraryCardViewModel card)
    {
        var defaults = L("web.settings.library.profileDefault", "Profile default");
        var nameNone = L("settingsManifest.playback.subtitle_language.unsetLabel", "None");
        var fallbackNone = L("settingsManifest.playback.subtitle_fallback_language.unsetLabel", "None");
        var subtitleOptions = ViewModel.SubtitleSuggestions(LanguageKey);
        string LanguageLabel(string? value, string none) =>
            string.IsNullOrEmpty(value) ? none : MediaLanguageCatalog.Label(value);
        string Inherit(string value) => string.IsNullOrEmpty(value) ? defaults : $"{value} · {defaults}";
        (string, string)[] Languages(string none, IReadOnlyList<string> suggestions, string? inherited) =>
            [("", Inherit(LanguageLabel(inherited, none))), ("none", none), .. NamedSubtitleLanguages(suggestions)];

        var modeOptions = SubtitleModeOptions;
        modeOptions[0] = ("", Inherit(modeOptions.FirstOrDefault(item => item.Tag == ViewModel.SubtitleMode).Label ?? ""));
        var forcedOptions = ForcedSubtitleOptions;
        forcedOptions[0] = ("", Inherit(forcedOptions[ViewModel.ShowForcedSubtitles ? 1 : 2].Label));
        var choosing = false;

        // Install the handler once all of the rows it synchronizes exist.
        Action<string>? changeMode = null;
        var modeRow = BuildDropdownRow(L("web.settings.library.subtitleBehavior", "Subtitle behavior"),
            modeOptions, card.SubtitleMode, value => changeMode?.Invoke(value));
        var languageRow = BuildDropdownRow(L("web.settings.library.subtitleLanguage", "Subtitle language"),
            Languages(nameNone, subtitleOptions, ViewModel.SubtitleLanguage), card.SubtitleLanguage,
            tag => card.SubtitleLanguage = tag, languages: true);
        var note = new TextBlock
        {
            Text = L("settings.subtitles.chooseLanguageNote", "Choose a preferred subtitle language. Without one, only forced subtitles can appear."),
            Foreground = (Brush)Application.Current.Resources["WarningBrush"],
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        languageRow.Children.Add(note);
        var fallbackRow = card.FallbackAvailable ? BuildDropdownRow(
            L("settingsManifest.playback.subtitle_fallback_language.label", "Fallback subtitle language"),
            Languages(fallbackNone, card.FallbackSuggestions, ViewModel.SubtitleFallbackLanguage), card.SubtitleFallbackLanguage,
            tag => card.SubtitleFallbackLanguage = tag, languages: true) : null;
        var forcedRow = BuildDropdownRow(L("web.settings.library.forcedSubtitles", "Forced subtitles"),
            forcedOptions, card.ForcedSubtitles, tag => card.ForcedSubtitles = tag);
        panel.Children.Add(modeRow);
        panel.Children.Add(languageRow);
        if (fallbackRow != null) panel.Children.Add(fallbackRow);
        panel.Children.Add(forcedRow);

        var modeCombo = modeRow.Children.OfType<ComboBox>().Single();
        var languageCombo = languageRow.Children.OfType<ComboBox>().Single();
        var fallbackCombo = fallbackRow?.Children.OfType<ComboBox>().Single();
        var forcedCombo = forcedRow.Children.OfType<ComboBox>().Single();
        changeMode = ChangeMode;
        Sync();
        card.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(LibraryCardViewModel.SubtitleMode) or nameof(LibraryCardViewModel.SubtitleLanguage)
                or nameof(LibraryCardViewModel.SubtitleFallbackLanguage) or nameof(LibraryCardViewModel.ForcedSubtitles)
                or nameof(LibraryCardViewModel.SummaryText)) Sync();
        };

        void Sync()
        {
            var previous = _suppressEvents;
            _suppressEvents = true;
            try
            {
                var mode = card.SubtitleMode.Length == 0 ? ViewModel.SubtitleMode : card.SubtitleMode;
                var language = card.SubtitleLanguage switch { "" => ViewModel.SubtitleLanguage, "none" => "", var tag => tag };
                SelectComboBoxByTag(modeCombo, card.SubtitleMode);
                SelectComboBoxByTag(languageCombo, card.SubtitleLanguage);
                SelectComboBoxByTag(forcedCombo, card.ForcedSubtitles);
                modeCombo.IsEnabled = forcedCombo.IsEnabled = !choosing;
                languageCombo.IsEnabled = !choosing && !LanguageUnused(mode);
                if (fallbackCombo != null)
                {
                    SelectComboBoxByTag(fallbackCombo, card.SubtitleFallbackLanguage);
                    fallbackCombo.IsEnabled = !choosing && !FallbackUnused(mode, language);
                }
                note.Visibility = card.PlaybackPreferencesKnown && NeedsLanguage(mode, language)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { _suppressEvents = previous; }
        }

        async void ChangeMode(string value)
        {
            if (choosing || value == card.SubtitleMode || !card.IsCurrentPlaybackEditor) return;
            if (value != "always")
            {
                card.SubtitleMode = value;
                return;
            }
            var api = ViewModel.SubtitleSettingsApi;
            var editor = api.CaptureSettingsIdentityContext();
            var owner = api.CaptureSettingsContext();
            var visit = _settingsVisit;
            choosing = true;
            Sync();
            try
            {
                var language = await ViewModel.LibrarySubtitleLanguageBeyondDeviceAsync(card, owner);
                if (!api.IsCurrentSettingsContext(owner) || !card.IsCurrentPlaybackEditor ||
                    ActiveSettingsSection != "Libraries" || visit != _settingsVisit) return;
                if (string.IsNullOrEmpty(language))
                    await ShowSubtitleLanguageDialogAsync(modeCombo, "Libraries", subtitleOptions,
                        tag => api.CaptureSettingsContext(editor) is { } current &&
                            current.Request.AccessGeneration == owner.Request.AccessGeneration
                                ? card.ChooseAlwaysOnAsync(current, tag) : Task.FromResult(false));
                else card.SubtitleMode = value;
            }
            finally
            {
                choosing = false;
                Sync();
                if (ActiveSettingsSection == "Libraries") modeCombo.Focus(FocusState.Programmatic);
            }
        }
    }
}
