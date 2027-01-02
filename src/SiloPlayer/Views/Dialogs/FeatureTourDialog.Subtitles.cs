using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class FeatureTourDialog
{
    private CancellationTokenSource? _subtitleStep;
    private Action? _cancelLanguage;
    private Func<bool>? _ensureSubtitleOwner;

    private void StopSubtitleStep()
    {
        var step = _subtitleStep;
        _subtitleStep = null;
        _cancelLanguage = null;
        _ensureSubtitleOwner = null;
        step?.Cancel();
        step?.Dispose();
    }

    // The tour is already a ContentDialog. Put the language chooser inside it
    // so Escape can return to the step without completing or skipping the tour.
    private FrameworkElement BuildSubtitleStep(OnboardingSettingSpec spec, ApiRequestContext owner)
    {
        _subtitleStep = new CancellationTokenSource();
        var auth = App.Services.GetRequiredService<AuthService>();
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var identity = _settingsApi.CaptureSettingsIdentityContext();
        var panel = new StackPanel { Spacing = 8 };
        var options = new SiloPlayer.Controls.WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Foreground = (Brush)Application.Current.Resources["WarningBrush"] };
        Localized.SetText(note, "settings.subtitles.chooseLanguageNote");
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var selected = auth.SelectedProfile?.SubtitleMode is { Length: > 0 } modeValue ? modeValue : spec.Default ?? "auto";
        string? language = null;
        var modeKnown = false;
        var languageKnown = false;
        var step = _subtitleStep;
        bool SameOwner() => _settingsApi.IsCurrentSettingsIdentityContext(identity) && auth.SelectedProfileId == owner.ProfileId;
        bool Current() => ReferenceEquals(step, _subtitleStep) && SameOwner() &&
            owner.AccessGeneration == _settingsApi.CaptureContext().AccessGeneration;

        bool EnsureOwner()
        {
            if (_finished || !ReferenceEquals(step, _subtitleStep)) return false;
            if (Current()) return true;
            if (!SameOwner())
            {
                _finished = true;
                StopSubtitleStep();
                Hide();
            }
            else if (!_settingBusy && !_progress.IsSaving)
            {
                // Retire the picker and read again under the new permissions. Let an in-flight write settle first.
                IsPrimaryButtonEnabled = true;
                CloseButtonText = AppStrings.Get("web.onboarding.tour.skip");
                RenderStep();
            }
            return false;
        }
        _ensureSubtitleOwner = EnsureOwner;
        var queue = DispatcherQueue;
        void OwnerChanged() => queue.TryEnqueue(() => EnsureOwner());
        client.ContextInvalidated += OwnerChanged;
        client.ServerChanged += OwnerChanged;
        auth.ProfileChanged += OwnerChanged;
        auth.ProfileVerificationRequired += OwnerChanged;
        auth.UserChanged += OwnerChanged;
        auth.LoggedOut += OwnerChanged;
        step.Token.Register(() =>
        {
            client.ContextInvalidated -= OwnerChanged;
            client.ServerChanged -= OwnerChanged;
            auth.ProfileChanged -= OwnerChanged;
            auth.ProfileVerificationRequired -= OwnerChanged;
            auth.UserChanged -= OwnerChanged;
            auth.LoggedOut -= OwnerChanged;
        });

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
                if (_settingBusy || _progress.IsSaving) { Sync(); return; }
                await SaveAsync(option.Value, null);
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
            note.Visibility = modeKnown && languageKnown && selected == "always" && !SubtitleAutoSelect.IsConcreteLanguage(language) && _cancelLanguage == null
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
            async Task<(bool Known, string? Value)> Read(string key)
            {
                try
                {
                    var row = await _settingsApi.GetContractStoredSettingAsync(context, key, "profile", ct: timeout.Token);
                    return row.Value.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.String => (true, row.Value.GetString()),
                        System.Text.Json.JsonValueKind.Null => (true, null),
                        _ => (false, null),
                    };
                }
                catch (ApiException e) when (e.StatusCode == 404) { return (true, null); }
                catch (Exception) { return (false, null); }
            }
            var mode = Read("playback.subtitle_mode");
            var preferred = Read("playback.subtitle_language");
            var storedMode = await mode;
            var storedLanguage = await preferred;
            if (!Current()) { OwnerChanged(); return; }
            modeKnown = storedMode.Known;
            languageKnown = storedLanguage.Known;
            if (modeKnown) selected = storedMode.Value ?? spec.Default ?? "auto";
            if (languageKnown) language = storedLanguage.Value;
            Sync();
        }

        async Task SaveAsync(string mode, string? chosen)
        {
            if (_settingBusy || !EnsureOwner()) return;
            _settingBusy = true;
            problem.Visibility = Visibility.Collapsed;
            panel.IsHitTestVisible = false;
            Sync();
            try
            {
                if (mode == "always" && chosen == null)
                {
                    // An unavailable row isn't evidence that the viewer needs a new preference.
                    if (!languageKnown) await ReadAsync();
                    if (!Current()) return;
                    if (!languageKnown)
                    {
                        Localized.SetText(problem, "error.dependency_unavailable");
                        problem.Visibility = Visibility.Visible;
                        return;
                    }
                    if (!SubtitleAutoSelect.IsConcreteLanguage(language)) { ChooseLanguage(); return; }
                }
                var fields = new Dictionary<string, object?> { ["subtitle_mode"] = mode };
                if (chosen != null) fields["subtitle_language"] = chosen;
                Profile? profile;
                try
                {
                    profile = await _settingsApi.UpdateProfileAsync(owner.ProfileId!, fields);
                }
                catch (Exception error)
                {
                    if (!Current()) return;
                    var refused = SettingSaveReconciler.IsDefinitiveRejection(error);
                    if (!refused) await ReadAsync();
                    if (!Current()) return;
                    if (refused || !modeKnown || selected != mode ||
                        (chosen != null && (!languageKnown || chosen != language)))
                    {
                        Localized.SetText(problem, "web.settings.subtitleAppearance.subtitleSettingSaveFailed");
                        problem.Visibility = Visibility.Visible;
                        return;
                    }
                    // The PATCH committed but its reply was lost. Keep unrelated profile metadata intact.
                    var snapshot = auth.SelectedProfile ?? await _settingsApi.TryGetPlaybackProfileAsync(
                        _settingsApi.CaptureContext(), CancellationToken.None);
                    profile = snapshot?.WithSubtitlePreferences(mode, languageKnown ? language ?? "" : null);
                }
                if (!Current()) return;
                selected = mode;
                modeKnown = true;
                if (chosen != null) { language = chosen; languageKnown = true; }
                if (profile != null) auth.RefreshSelectedProfile(profile);
                _settingsApi.NotifyLocalizedSettingChanged("playback.subtitle_mode");
                if (chosen != null) _settingsApi.NotifyLocalizedSettingChanged("playback.subtitle_language");
                _cancelLanguage?.Invoke();
            }
            finally
            {
                _settingBusy = false;
                panel.IsHitTestVisible = true;
                if (EnsureOwner()) Sync();
            }
        }

        void ChooseLanguage()
        {
            var picker = new StackPanel { Spacing = 6 };
            var title = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            Localized.SetText(title, "settings.subtitles.chooseLanguageTitle");
            picker.Children.Add(title);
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
            var other = new Button { Name = "TourLanguageOther" };
            Localized.SetContent(other, "web.settings.languageSelect.otherChoice");
            var code = new TextBox { Name = "TourLanguageCode", Visibility = Visibility.Collapsed };
            Localized.SetPlaceholder(code, "web.settings.languageSelect.codePlaceholder");
            Localized.SetName(code, "web.settings.languageSelect.codeLabel");
            var use = new Button { Name = "TourLanguageUse", Visibility = Visibility.Collapsed };
            Localized.SetContent(use, "web.settings.languageSelect.use");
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
                if (MediaLanguageCatalog.IsLanguageTag(tag) && SubtitleAutoSelect.IsConcreteLanguage(tag)) await SaveAsync("always", tag);
                else { Localized.SetText(problem, "web.settings.languageSelect.invalid"); problem.Visibility = Visibility.Visible; }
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
