using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class FeatureTourDialog
{
    private CancellationTokenSource? _subtitleStep;
    private Action? _cancelLanguage;

    private void StopSubtitleStep()
    {
        _subtitleStep?.Cancel();
        _subtitleStep?.Dispose();
        _subtitleStep = null;
        _cancelLanguage = null;
    }

    // The tour is already a ContentDialog. Put the language chooser inside it
    // so Escape can return to the step without completing or skipping the tour.
    private FrameworkElement BuildSubtitleStep(OnboardingSettingSpec spec, ApiRequestContext owner)
    {
        _subtitleStep = new CancellationTokenSource();
        var auth = App.Services.GetRequiredService<AuthService>();
        var identity = _settingsApi.CaptureSettingsIdentityContext();
        var panel = new StackPanel { Spacing = 8 };
        var options = new SiloPlayer.Controls.WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["WarningBrush"] };
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var selected = auth.SelectedProfile?.SubtitleMode is { Length: > 0 } modeValue ? modeValue : spec.Default ?? "auto";
        string? language = null;
        var known = false;
        var step = _subtitleStep;
        bool Current() => ReferenceEquals(step, _subtitleStep) && _settingsApi.IsCurrentSettingsIdentityContext(identity) &&
            owner.AccessGeneration == _settingsApi.CaptureContext().AccessGeneration && auth.SelectedProfileId == owner.ProfileId;

        if (!string.IsNullOrWhiteSpace(spec.Label))
            panel.Children.Add(new TextBlock { Text = spec.Label, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(options);
        panel.Children.Add(note);
        panel.Children.Add(problem);
        foreach (var option in spec.Options)
        {
            var radio = new RadioButton
            {
                Content = option.Label, Tag = option.Value, GroupName = $"TourSetting{_index}", IsEnabled = false,
                Background = (Brush)Application.Current.Resources["SurfaceBrush"], Padding = new Thickness(12, 8, 12, 8),
            };
            AutomationProperties.SetAutomationId(radio, "TourSubtitle_" + option.Value);
            radio.Click += async (_, _) =>
            {
                if (!Current() || _settingBusy || _progress.IsSaving) { Sync(); return; }
                if (option.Value == "always" && string.IsNullOrEmpty(language)) ChooseLanguage();
                else await SaveAsync(option.Value, null);
            };
            options.Children.Add(radio);
        }
        _ = ReadAsync();
        return new Border { BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(12), Child = panel };

        void Sync()
        {
            foreach (var radio in options.Children.OfType<RadioButton>())
            {
                radio.IsChecked = Equals(radio.Tag, selected);
                radio.IsEnabled = !_settingBusy && _cancelLanguage == null && Current();
            }
            note.Text = AppStrings.Get("settings.subtitles.chooseLanguageNote");
            note.Visibility = known && selected == "always" && string.IsNullOrEmpty(language) && _cancelLanguage == null
                ? Visibility.Visible : Visibility.Collapsed;
            IsPrimaryButtonEnabled = !_settingBusy && !_progress.IsSaving && _cancelLanguage == null;
            IsSecondaryButtonEnabled = IsPrimaryButtonEnabled && _index > 0;
            CloseButtonText = AppStrings.Get(_cancelLanguage == null ? "web.onboarding.tour.skip" : "common.cancel");
            ReflowPresentation();
        }

        async Task ReadAsync()
        {
            // Read the stored profile, not a device override or a stale sign-in snapshot.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(step.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var context = _settingsApi.CaptureContext();
            async Task<string?> Read(string key)
            {
                try
                {
                    var row = await _settingsApi.GetContractStoredSettingAsync(context, key, "profile", ct: timeout.Token);
                    return row.Value.ValueKind == System.Text.Json.JsonValueKind.String ? row.Value.GetString() : null;
                }
                catch (ApiException e) when (e.StatusCode == 404) { return null; }
            }
            try
            {
                var mode = Read("playback.subtitle_mode");
                var preferred = Read("playback.subtitle_language");
                await Task.WhenAll(mode, preferred);
                selected = await mode ?? spec.Default ?? "auto";
                language = await preferred;
                known = true;
            }
            catch (Exception) { /* An unknown language still prompts for Always. */ }
            if (ReferenceEquals(step, _subtitleStep)) Sync();
        }

        async Task SaveAsync(string mode, string? chosen)
        {
            if (_settingBusy || !Current()) return;
            _settingBusy = true;
            problem.Visibility = Visibility.Collapsed;
            panel.IsHitTestVisible = false;
            Sync();
            try
            {
                var fields = new Dictionary<string, object?> { ["subtitle_mode"] = mode };
                if (chosen != null) fields["subtitle_language"] = chosen;
                var profile = await _settingsApi.UpdateProfileAsync(owner.ProfileId!, fields);
                if (!Current()) return;
                selected = mode;
                if (chosen != null) { language = chosen; known = true; }
                auth.RefreshSelectedProfile(profile);
                _settingsApi.NotifyLocalizedSettingChanged("playback.subtitle_mode");
                _cancelLanguage?.Invoke();
            }
            catch (Exception error)
            {
                if (Current() && !SettingSaveReconciler.IsDefinitiveRejection(error))
                {
                    known = false;
                    language = null;
                    await ReadAsync();
                    if (known && selected == mode && (chosen == null || chosen == language))
                    {
                        _cancelLanguage?.Invoke();
                        return;
                    }
                }
                problem.Text = AppStrings.Get("web.settings.subtitleAppearance.subtitleSettingSaveFailed");
                problem.Visibility = Visibility.Visible;
            }
            finally
            {
                _settingBusy = false;
                panel.IsHitTestVisible = true;
                if (ReferenceEquals(step, _subtitleStep)) Sync();
            }
        }

        void ChooseLanguage()
        {
            var picker = new StackPanel { Spacing = 6 };
            var title = AppStrings.Get("settings.subtitles.chooseLanguageTitle");
            picker.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var languages = new StackPanel();
            var scroll = new ScrollViewer { MaxHeight = 205, Content = languages };
            picker.Children.Add(scroll);
            foreach (var item in MediaLanguageCatalog.All)
            {
                var button = new Button { Content = item.Label, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
                AutomationProperties.SetAutomationId(button, "TourLanguage_" + item.Code);
                button.Click += async (_, _) => await SaveAsync("always", item.Code);
                languages.Children.Add(button);
            }
            var other = new Button { Content = AppStrings.Get("web.settings.languageSelect.otherChoice") };
            var code = new TextBox { PlaceholderText = AppStrings.Get("web.settings.languageSelect.codePlaceholder"), Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(code, AppStrings.Get("web.settings.languageSelect.codeLabel"));
            var use = new Button { Content = AppStrings.Get("web.settings.languageSelect.use"), Visibility = Visibility.Collapsed };
            picker.Children.Add(other); picker.Children.Add(code); picker.Children.Add(use);
            other.Click += (_, _) =>
            {
                scroll.Visibility = other.Visibility = Visibility.Collapsed;
                code.Visibility = use.Visibility = Visibility.Visible;
                code.Focus(FocusState.Programmatic);
            };
            async Task UseCodeAsync()
            {
                var tag = code.Text.Trim().Replace('_', '-');
                if (MediaLanguageCatalog.IsLanguageTag(tag)) await SaveAsync("always", tag);
                else { problem.Text = AppStrings.Get("web.settings.languageSelect.invalid"); problem.Visibility = Visibility.Visible; }
            }
            use.Click += async (_, _) => await UseCodeAsync();
            picker.KeyDown += async (_, args) =>
            {
                if (code.Visibility != Visibility.Visible) return;
                if (args.Key == Windows.System.VirtualKey.Enter)
                {
                    args.Handled = true;
                    await UseCodeAsync();
                }
                else if (args.Key == Windows.System.VirtualKey.Escape && !_settingBusy)
                {
                    args.Handled = true;
                    code.Visibility = use.Visibility = problem.Visibility = Visibility.Collapsed;
                    scroll.Visibility = other.Visibility = Visibility.Visible;
                    other.Focus(FocusState.Programmatic);
                }
            };
            panel.Children.Add(picker);
            _cancelLanguage = () =>
            {
                panel.Children.Remove(picker);
                _cancelLanguage = null;
                problem.Visibility = Visibility.Collapsed;
                Sync();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (Current() && _cancelLanguage == null)
                        options.Children.OfType<RadioButton>().FirstOrDefault(radio => Equals(radio.Tag, "always"))?.Focus(FocusState.Programmatic);
                });
            };
            var first = (Button)languages.Children[0];
            first.Loaded += (_, _) => first.Focus(FocusState.Programmatic);
            Sync();
        }
    }
}
