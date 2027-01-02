using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Windows.UI;
using Defaults = SiloPlayer.Core.Services.Admin.NewProfileSubtitles;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

internal sealed partial class AdminPlaybackSettingsPanel
{
    private const string SubtitleGroup = "newProfileSubtitles";
    private const string SubtitleId = "PlaybackNewProfileSubtitles_";
    private readonly List<Action<Defaults, SubtitleAppearance>> _subtitleBindings = [];
    private readonly List<(Control Input, string Property)> _subtitleInputs = [];
    private Button? _subtitleReset;
    private AdminSettingsRow? _subtitleLanguage;
    private AdminSettingsRow? _subtitleFallback;
    private TextBlock? _languageNote;
    private Button? _removeFallback;
    private TextBlock? _subtitleError;
    private Action<AdminPlaybackSettingsState, bool>? _subtitleReview;
    private string? _renderedSubtitles;

    private static string SubtitleText(string key) => AppStrings.Get("web.settings.subtitleAppearance." + key);
    private static string SubtitleOption(string key) => AppStrings.Get("web.settings.subtitleOptions." + key);

    private void BuildNewProfileSubtitles()
    {
        var group = new AdminSettingsGroup(P("newProfileSubtitles.heading")) { Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(group, SubtitleId + "group");
        _groups[SubtitleGroup] = group;
        _fields.Children.Add(group);
    }

    private void RenderNewProfileSubtitles(AdminPlaybackSettingsState state, bool current)
    {
        var group = _groups[SubtitleGroup];
        var raw = current && state.Loaded ? state.Values.GetValueOrDefault(Defaults.Key, "") : "";
        group.Visibility = raw.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_subtitleReset == null)
        {
            if (raw.Length == 0) return;
            BuildSubtitleInputs(group);
        }
        group.State(state.DirtyKeys.Contains(Defaults.Key), P("newProfileSubtitles.description"));
        var locked = raw.Length == 0 || state.Loading || state.Saving || _confirming || state.ManagedByEnv.Contains(Defaults.Key);
        _subtitleReview!(state, locked);
        locked |= state.SubtitleConflict;
        var data = Defaults.Read(raw);
        var languageApplies = data.Mode != "off" || data.Language.Length > 0 && !MediaLanguageCatalog.IsLanguageTag(data.Language);
        var invalidFallback = data.Fallback.Length > 0 && !MediaLanguageCatalog.IsLanguageTag(data.Fallback);
        var fallbackApplies = invalidFallback || data.Mode != "off" && data.Language.Length > 0;
        var supported = state.SubtitleFallbackSupported == true;
        var offerRemoval = !supported && (invalidFallback || state.SubtitleFallbackNeedsReview);
        _subtitleFallback!.Visibility = supported || offerRemoval ? Visibility.Visible : Visibility.Collapsed;
        _removeFallback!.Visibility = offerRemoval ? Visibility.Visible : Visibility.Collapsed;
        _removeFallback.IsEnabled = offerRemoval && !locked;
        _subtitleLanguage!.Opacity = languageApplies ? 1 : 0.5;
        _subtitleFallback.Opacity = fallbackApplies ? 1 : 0.5;
        _languageNote!.Visibility = data.Mode is "auto" or "always" && data.Language.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
        var appearance = data.Appearance;
        foreach (var (input, property) in _subtitleInputs)
        {
            var applicable = property switch
            {
                "language" => languageApplies,
                "fallback" => supported && fallbackApplies,
                "textOutlineColor" => appearance.TextOutline || appearance.BackgroundStyle == "outline",
                "backgroundOpacity" or "backgroundColor" => appearance.BackgroundStyle == "box",
                _ => true,
            };
            input.IsEnabled = !locked && applicable;
            if (input is ToggleButton) input.Opacity = input.IsEnabled ? 1 : 0.4;
        }
        _subtitleReset!.IsEnabled = !locked;
        _subtitleReset.Visibility = raw.Length > 0 && raw != "{}" ? Visibility.Visible : Visibility.Collapsed;
        _subtitleLanguage!.SetEnvironmentNote(state.EnvManaged.Note(Defaults.Key));
        _subtitleLanguage.State(false, state.RestartKeys.Has(Defaults.Key));
        var error = state.Errors.GetValueOrDefault(Defaults.Key, "");
        if (offerRemoval)
            error = (error + " " + (state.SubtitleFallbackSupported == null
                ? "Use Refresh to check fallback language support or remove the fallback language."
                : "This server does not support fallback languages. Remove the fallback language before saving.")).Trim();
        U.UpdateLiveText(_subtitleError!, error);
        if (raw == _renderedSubtitles) return;
        _renderedSubtitles = raw;
        foreach (var bind in _subtitleBindings) bind(data, appearance);
    }

    private void EditSubtitles(Func<Defaults, string> change)
    {
        if (_syncing || _disposed || _confirming) return;
        var state = _controller.State;
        var raw = state.Values.GetValueOrDefault(Defaults.Key, "");
        if (raw.Length == 0 || state.Owner?.IsCurrent != true) return;
        // Read the latest draft even if another input's render is still queued.
        _renderedSubtitles = null;
        Set(Defaults.Key, change(Defaults.Read(raw)));
    }

    private void BuildSubtitleInputs(AdminSettingsGroup group)
    {
        _subtitleReset = U.Action(AppStrings.Get("web.settings.resetButton.label"), SubtitleId + "reset");
        _subtitleReset.Click += (_, _) => EditSubtitles(_ => "{}");
        group.SetAction(_subtitleReset);
        var review = new StackPanel { Spacing = 6 };
        var message = U.Text("", 13);
        var useServer = U.Action("Use server version", SubtitleId + "useServer");
        var keepDraft = U.Action("Keep my draft", SubtitleId + "keepDraft");
        useServer.Click += (_, _) => _controller.ResolveSubtitleConflict(keepDraft: false);
        keepDraft.Click += (_, _) => _controller.ResolveSubtitleConflict(keepDraft: true);
        review.Children.Add(U.Alert(message));
        review.Children.Add(new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6, Children = { useServer, keepDraft } });
        group.Add(review);
        _subtitleReview = (state, locked) =>
        {
            review.Visibility = state.SubtitleConflict ? Visibility.Visible : Visibility.Collapsed;
            useServer.IsEnabled = keepDraft.IsEnabled = !locked;
            U.UpdateLiveText(message, state.SubtitleConflict
                ? $"Subtitle defaults changed on the server. Choose which version to keep before saving.\nServer: {state.PersistedValues[Defaults.Key]}\nDraft: {state.Values[Defaults.Key]}"
                : "");
        };
        group.Add(SubtitleSelect("mode", SubtitleText("subtitles.behaviorLabel"), SubtitleText("subtitles.behaviorDescription"),
            new[] { "auto", "always", "off" }.Select(value => (value, AppStrings.Get("settingsManifest.playback.subtitle_mode.option." + value))),
            (data, _) => data.Mode, (data, value) => data.WithMode(value)));
        _subtitleLanguage = SubtitleSelect("language", SubtitleText("subtitles.languageLabel"),
            SubtitleText("subtitles.languageDescription"),
            [("", AppStrings.Get("settingsManifest.playback.subtitle_language.unsetLabel")),
                .. MediaLanguageCatalog.All.Select(language => (language.Code, language.Label))],
            (data, _) => data.Language, (data, value) => data.WithLanguage(value));
        group.Add(_subtitleLanguage);
        _languageNote = U.Text(AppStrings.Get("settings.subtitles.chooseLanguageNote"), 13, true);
        _languageNote.Foreground = (Brush)Application.Current.Resources["WarningBrush"];
        group.Add(_languageNote);
        _subtitleFallback = SubtitleSelect("fallback", AppStrings.Get("settingsManifest.playback.subtitle_fallback_language.label"),
            AppStrings.Get("settingsManifest.playback.subtitle_fallback_language.description"),
            [("", AppStrings.Get("settingsManifest.playback.subtitle_fallback_language.unsetLabel")),
                .. MediaLanguageCatalog.All.Select(language => (language.Code, language.Label))],
            (data, _) => data.Fallback, (data, value) => data.WithFallback(value));
        group.Add(_subtitleFallback);
        _removeFallback = U.Action("Remove fallback language", SubtitleId + "removeFallback");
        _removeFallback.Click += (_, _) => EditSubtitles(data => data.WithoutFallback());
        _subtitleFallback.AddStatus(_removeFallback);
        group.Add(SubtitleToggle("forced", AppStrings.Get("settingsManifest.playback.show_forced_subtitles.label"),
            SubtitleText("subtitles.forcedDescription"), (data, _) => data.Forced, (data, value) => data.WithForced(value)));

        var style = new StackPanel();
        var disclosure = new Expander
        {
            Header = AppStrings.Get("settingsManifest.playback.subtitle_appearance.label"),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = style,
        };
        AutomationProperties.SetAutomationId(disclosure, SubtitleId + "appearance");
        ConfigureAdvanced(SubtitleGroup, disclosure);
        group.Add(disclosure);
        style.Children.Add(SubtitleSample());
        var fallback = U.Text("The preview uses defaults for appearance options this app doesn’t support.", 12, true);
        style.Children.Add(fallback);
        _subtitleBindings.Add((data, a) => fallback.Visibility =
            data.Style("fontFamily") is { } font && font != a.FontFamily || data.Style("fontSize") is { } size && size != a.FontSize ||
            data.Style("position") is { } position && position != a.Position || data.Style("backgroundStyle") is { } background && background != a.BackgroundStyle
                ? Visibility.Visible : Visibility.Collapsed);
        style.Children.Add(StyleSelect("fontSize", "text.fontSize", a => a.FontSize,
            [("small", "small"), ("medium", "medium"), ("large", "large"), ("xlarge", "xLarge"), ("xxlarge", "xxLarge")]));
        style.Children.Add(StyleSelect("fontFamily", "text.fontFamily", a => a.FontFamily,
            [("sans-serif", "sansSerif"), ("serif", "serif"), ("monospace", "monospace")]));
        style.Children.Add(SubtitleColors("fontColor", "text.fontColor", a => a.FontColor));
        style.Children.Add(SubtitleOpacity("textOpacity", "text.opacity", 1, a => a.TextOpacity));
        style.Children.Add(SubtitleToggle("textOutline", SubtitleText("text.outline"), "", (_, a) => a.TextOutline,
            (data, value) => data.WithAppearance("textOutline", value)));
        style.Children.Add(SubtitleColors("textOutlineColor", "text.outlineColor", a => a.TextOutlineColor));
        style.Children.Add(StyleSelect("backgroundStyle", "background.style", a => a.BackgroundStyle,
            [("box", "box"), ("shadow", "dropShadow"), ("outline", "outline"), ("none", "none")]));
        style.Children.Add(SubtitleOpacity("backgroundOpacity", "background.opacity", 0, a => a.BackgroundOpacity));
        style.Children.Add(SubtitleColors("backgroundColor", "background.color", a => a.BackgroundColor));
        style.Children.Add(StyleSelect("position", "background.position", a => a.Position,
            [("bottom", "bottom"), ("lower-third", "lowerThird"), ("top", "top")]));
        _subtitleError = U.Text("", 12);
        AutomationProperties.SetLiveSetting(_subtitleError, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        group.Add(_subtitleError);
    }

    private AdminSettingsRow StyleSelect(string property, string label, Func<SubtitleAppearance, string> get,
        (string Value, string Key)[] options) => SubtitleSelect(property, SubtitleText(label), "",
            options.Select(pair => (pair.Value, SubtitleOption(property + "." + pair.Key))),
            (data, appearance) => data.Style(property) ?? get(appearance), (data, value) => data.WithAppearance(property, value));

    private AdminSettingsRow SubtitleSelect(string name, string label, string description,
        IEnumerable<(string Value, string Label)> choices, Func<Defaults, SubtitleAppearance, string> get,
        Func<Defaults, string, string> change)
    {
        var combo = U.Select(label, SubtitleId + name, choices);
        combo.Width = 220;
        _subtitleInputs.Add((combo, name));
        if (name is "language" or "fallback")
        {
            combo.IsEditable = true;
            combo.PlaceholderText = AppStrings.Get("web.settings.languageSelect.otherChoice");
            combo.TextSubmitted += (_, args) =>
            {
                args.Handled = true;
                if (name == "fallback" && _controller.State.SubtitleFallbackSupported != true) return;
                var text = args.Text.Trim();
                var tag = text.Replace('_', '-');
                var match = text.Length == 0 ? null : combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                    string.Equals(item.Content as string, text, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    combo.SelectedItem = match;
                    combo.Text = match.Content?.ToString() ?? "";
                    U.UpdateLiveText(_subtitleError!, "");
                    return;
                }
                if (MediaLanguageCatalog.IsLanguageTag(tag))
                {
                    EditSubtitles(data => change(data, tag));
                    return;
                }
                combo.Text = (combo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
                U.UpdateLiveText(_subtitleError!, AppStrings.Get("web.settings.languageSelect.invalid"));
            };
        }
        long modeRequest = 0;
        combo.SelectionChanged += (_, _) =>
        {
            if (_syncing || combo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            if (name == "fallback" && _controller.State.SubtitleFallbackSupported != true) return;
            if (name == "mode")
            {
                // A queued render may restore the draft's mode. Only a newer user choice supersedes this request.
                var request = ++modeRequest;
                var state = _controller.State;
                var draft = state.Values.GetValueOrDefault(Defaults.Key, "");
                if (tag == "always" && Defaults.Read(draft).Language.Length == 0)
                {
                    var owner = state.Owner;
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        var latest = _controller.State;
                        if (_disposed || request != modeRequest || owner?.IsCurrent != true || !ReferenceEquals(owner, latest.Owner) ||
                            latest.Values.GetValueOrDefault(Defaults.Key) != draft) return;
                        combo.IsDropDownOpen = false;
                        await ChooseLanguageAsync();
                        if (!_disposed && owner.IsCurrent && combo.IsEnabled) combo.Focus(FocusState.Programmatic);
                    });
                    return;
                }
            }
            EditSubtitles(data => change(data, tag));
        };
        ComboBoxItem? extra = null;
        _subtitleBindings.Add((data, appearance) =>
        {
            var current = get(data, appearance);
            // Select the replacement before removing an unlisted value. Removing
            // a selected item during a reload can reenter WinUI selection.
            var previous = extra;
            var selected = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, current));
            if (selected == null)
            {
                // Show the actual stored value even when this app has no built-in option for it.
                var caption = current;
                if (name is "language" or "fallback")
                {
                    try { caption = System.Globalization.CultureInfo.GetCultureInfo(current).DisplayName; }
                    catch (System.Globalization.CultureNotFoundException) { }
                }
                selected = extra = new ComboBoxItem { Tag = current, Content = caption };
                combo.Items.Add(extra);
            }
            combo.SelectedItem = selected;
            if (previous != null && !ReferenceEquals(previous, selected))
            {
                combo.Items.Remove(previous);
                if (ReferenceEquals(previous, extra)) extra = null;
            }
        });
        return new(label, description, combo);
    }

    private async Task ChooseLanguageAsync()
    {
        var state = _controller.State;
        var owner = state.Owner;
        if (_disposed || _confirming || _dialog != null || owner?.IsCurrent != true || state.Loading ||
            state.Saving || state.SubtitleConflict || state.ManagedByEnv.Contains(Defaults.Key)) return;

        // Always is only staged together with a language. Restore the previous
        // selection now so that Escape, Back and an owner change leave no edit.
        _confirming = true;
        _renderedSubtitles = null;
        Render();
        var title = AppStrings.Get("settings.subtitles.chooseLanguageTitle");
        var list = new StackPanel { Spacing = 2 };
        var choices = new ScrollViewer { Content = list, MaxHeight = 320 };
        AutomationProperties.SetName(choices, title);
        var other = U.Action(AppStrings.Get("web.settings.languageSelect.otherChoice"), SubtitleId + "other");
        var code = new TextBox { PlaceholderText = AppStrings.Get("web.settings.languageSelect.codePlaceholder"), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(code, AppStrings.Get("web.settings.languageSelect.codeLabel"));
        var problem = U.Text("", 13);
        var dialog = new ContentDialog
        {
            XamlRoot = _host.XamlRoot, Title = title, CloseButtonText = T("common.cancel"),
            Content = new StackPanel { Spacing = 8, Children = { choices, other, code, problem } },
        };
        string? choice = null;
        foreach (var language in MediaLanguageCatalog.All)
        {
            var button = U.Action(language.Label, SubtitleId + "choice_" + language.Code);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Style = (Style)Application.Current.Resources["GhostButtonStyle"];
            button.Click += (_, _) => { choice = language.Code; dialog.Hide(); };
            list.Children.Add(button);
        }
        other.Click += (_, _) =>
        {
            other.Visibility = choices.Visibility = Visibility.Collapsed;
            code.Visibility = Visibility.Visible;
            dialog.PrimaryButtonText = AppStrings.Get("web.settings.languageSelect.use");
            dialog.DefaultButton = ContentDialogButton.Primary;
            code.Focus(FocusState.Programmatic);
        };
        code.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape) return;
            args.Handled = true;
            dialog.DefaultButton = ContentDialogButton.None;
            dialog.PrimaryButtonText = "";
            code.Visibility = Visibility.Collapsed;
            problem.Text = "";
            other.Visibility = choices.Visibility = Visibility.Visible;
            other.Focus(FocusState.Programmatic);
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var value = code.Text.Trim().Replace('_', '-');
            if (MediaLanguageCatalog.IsLanguageTag(value)) choice = value;
            else
            {
                args.Cancel = true;
                U.UpdateLiveText(problem, AppStrings.Get("web.settings.languageSelect.invalid"));
            }
        };
        _dialog = dialog;
        using var retired = owner.Token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        try { await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { return; }
        finally { _dialog = null; _confirming = false; Render(); }
        var latest = _controller.State;
        if (choice != null && owner.IsCurrent && ReferenceEquals(owner, latest.Owner) && !latest.Loading &&
            !latest.Saving && !latest.SubtitleConflict && !latest.ManagedByEnv.Contains(Defaults.Key) &&
            latest.Values.GetValueOrDefault(Defaults.Key) == state.Values.GetValueOrDefault(Defaults.Key))
            EditSubtitles(data => data.WithAlwaysOn(choice));
    }

    private AdminSettingsRow SubtitleToggle(string name, string label, string help, Func<Defaults, SubtitleAppearance, bool> get,
        Func<Defaults, bool, string> change)
    {
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0 };
        AutomationProperties.SetAutomationId(toggle, SubtitleId + name);
        toggle.Toggled += (_, _) => EditSubtitles(data => change(data, toggle.IsOn));
        _subtitleInputs.Add((toggle, name));
        _subtitleBindings.Add((data, appearance) => toggle.IsOn = get(data, appearance));
        return new(label, help, toggle);
    }

    private AdminSettingsRow SubtitleOpacity(string property, string label, int minimum, Func<SubtitleAppearance, int> get)
    {
        var slider = new Slider { Minimum = minimum, Maximum = 100, StepFrequency = 1, MinWidth = 0 };
        var text = U.Text("", 13, true);
        var grid = new Grid { Width = 224, ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = new(48) });
        Grid.SetColumn(text, 1);
        grid.Children.Add(slider);
        grid.Children.Add(text);
        AutomationProperties.SetAutomationId(slider, SubtitleId + property);
        AutomationProperties.SetName(slider, SubtitleText(label));
        AutomationProperties.SetHelpText(slider, SubtitleText(label + "Description"));
        slider.ValueChanged += (_, args) => EditSubtitles(data => data.WithAppearance(property, (int)Math.Round(args.NewValue)));
        _subtitleInputs.Add((slider, property));
        _subtitleBindings.Add((_, appearance) =>
        {
            slider.Value = get(appearance);
            text.Text = $"{get(appearance)}%";
        });
        return new(SubtitleText(label), SubtitleText(label + "Description"), grid, nameEditor: false);
    }

    private static readonly (string Hex, string Name)[] SubtitleFontColors =
    [
        ("#ffffff", "white"), ("#facc15", "yellow"), ("#22c55e", "green"), ("#06b6d4", "cyan"),
        ("#d946ef", "magenta"), ("#ef4444", "red"), ("#3b82f6", "blue"), ("#9ca3af", "gray"), ("#000000", "black"),
    ];
    private static readonly (string Hex, string Name)[] SubtitleBoxColors =
    [
        ("#000000", "black"), ("#374151", "darkGray"), ("#1e3a5f", "navy"), ("#7f1d1d", "darkRed"), ("#14532d", "darkGreen"),
    ];

    private AdminSettingsRow SubtitleColors(string property, string label, Func<SubtitleAppearance, string> get)
    {
        var background = property == "backgroundColor";
        var panel = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var (hex, name) in background ? SubtitleBoxColors : SubtitleFontColors)
        {
            var title = SubtitleOption((background ? "backgroundColor." : "fontColor.") + name);
            var sample = new Border { Background = SubtitleBrush(hex), Width = 22, Height = 22, CornerRadius = new(11) };
            var button = new ToggleButton
            {
                Content = sample, Width = 34, Height = 34, MinWidth = 0, MinHeight = 0,
                CornerRadius = new(17), Padding = new(2), BorderThickness = new(2),
            };
            AutomationProperties.SetName(button, SubtitleText(label) + ", " + title);
            AutomationProperties.SetAutomationId(button, SubtitleId + property + "_" + name);
            ToolTipService.SetToolTip(button, title);
            button.Checked += (_, _) => EditSubtitles(data => data.WithAppearance(property, hex));
            button.Unchecked += (_, _) =>
            {
                if (!_syncing) EditSubtitles(data => data.WithAppearance(property, hex));
            };
            _subtitleInputs.Add((button, property));
            _subtitleBindings.Add((_, appearance) =>
            {
                var selected = string.Equals(get(appearance), hex, StringComparison.OrdinalIgnoreCase);
                button.IsChecked = selected;
                button.BorderBrush = selected ? U.Accent : AdminMonitorUi.Solid(AdminMonitorUi.Border);
            });
            panel.Children.Add(button);
        }
        var help = property == "textOutlineColor" ? SubtitleText("text.outlineColorDescription") : "";
        return new(SubtitleText(label), help, panel, nameEditor: false, stacked: true);
    }

    private static SolidColorBrush SubtitleBrush(string hex, int opacity = 100)
        => new(Color.FromArgb((byte)Math.Round(opacity * 2.55), Convert.ToByte(hex.Substring(1, 2), 16),
            Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16)));

    private Border SubtitleSample()
    {
        var lines = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        var frame = new Border
        {
            CornerRadius = new(20), Child = lines,
            Background = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(1, 1),
                GradientStops = { new GradientStop { Color = Color.FromArgb(255, 15, 15, 26) },
                    new GradientStop { Color = Color.FromArgb(255, 26, 26, 62), Offset = 1 } },
            },
        };
        AutomationProperties.SetAutomationId(frame, SubtitleId + "preview");
        SubtitleAppearance appearance = new();
        void Update()
        {
            var height = frame.Height = Math.Max(116, frame.ActualWidth * 9 / 16);
            var top = appearance.Position == "top";
            var inset = height * (top ? .08 : appearance.Position == "lower-third" ? .12 : .07);
            lines.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            lines.Margin = new Thickness(4, top ? inset : 0, 4, top ? 0 : inset);
            lines.Children.Clear();
            var size = appearance.FontSize switch { "small" => 20, "medium" => 26, "xlarge" => 40, "xxlarge" => 48, _ => 32 };
            foreach (var key in new[] { "preview.sampleLine1", "preview.sampleLine2" })
                lines.Children.Add(SubtitleSampleLine(SubtitleText(key), Math.Min(size, Math.Max(12, height * .16)), appearance));
        }
        frame.SizeChanged += (_, e) => { if (e.NewSize.Width != e.PreviousSize.Width) Update(); };
        _subtitleBindings.Add((_, style) => { appearance = style; Update(); });
        return frame;
    }

    private static Border SubtitleSampleLine(string text, double size, SubtitleAppearance appearance)
    {
        var cue = new Grid();
        var font = new FontFamily(appearance.FontFamily switch { "monospace" => "Consolas", "serif" => "Georgia", _ => "Segoe UI" });
        void Layer(Brush brush, double x, double y, bool effect = true)
        {
            var line = new TextBlock
            {
                Text = text, FontFamily = font, FontSize = size, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, Foreground = brush, RenderTransform = new TranslateTransform { X = x, Y = y },
            };
            if (effect) AutomationProperties.SetAccessibilityView(line, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            cue.Children.Add(line);
        }
        if (appearance.BackgroundStyle == "shadow") Layer(SubtitleBrush("#000000", 90), 2, 2);
        if (appearance.BackgroundStyle == "outline" || appearance.TextOutline)
        {
            var outline = SubtitleBrush(appearance.TextOutlineColor);
            foreach (var (x, y) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) }) Layer(outline, x, y);
            if (appearance.BackgroundStyle == "outline")
                foreach (var (x, y) in new[] { (-2, -2), (-2, 2), (2, -2), (2, 2) }) Layer(outline, x, y);
        }
        Layer(SubtitleBrush(appearance.FontColor, appearance.TextOpacity), 0, 0, effect: false);
        return new Border
        {
            Child = cue, CornerRadius = new(4), Padding = new(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Center,
            Background = appearance.BackgroundStyle == "box" ? SubtitleBrush(appearance.BackgroundColor, appearance.BackgroundOpacity) : null,
        };
    }
}
