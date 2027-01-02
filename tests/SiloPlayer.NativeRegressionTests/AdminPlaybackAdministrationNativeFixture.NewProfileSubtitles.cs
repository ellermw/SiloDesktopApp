using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin;

internal static partial class AdminPlaybackAdministrationNativeFixture
{
    private static async Task NewProfileSubtitleDefaultsAsync(Window window, Frame outer, Server server)
    {
        const string key = NewProfileSubtitles.Key;
        const string prefix = "PlaybackNewProfileSubtitles_";
        server.Values["playback.watched_threshold"] = "90";
        server.Values["playback.min_resume_threshold"] = "5";
        server.Values[key] = """{"playback.subtitle_language":"pt-BR","playback.subtitle_appearance":{"fontSize":"medium"}}""";
        server.FailSubtitleCaps = true;
        AdminShellPage.TryOpenHref("/admin/settings/playback");
        await Until(() => outer.Content is AdminShellPage, "Playback defaults enter the production shell");
        var inner = (Frame)Field(outer.Content, "_frame")!;
        await Until(() => inner.Content is AdminPlaybackSettingsPage && All(inner).OfType<ComboBox>()
            .Any(c => AutomationProperties.GetAutomationId(c) == prefix + "language" && c.SelectedItem != null), "subtitle choices loaded");
        var page = (FrameworkElement)inner.Content;
        var controller = (AdminPlaybackSettingsController)Field(page, "_controller")!;
        var group = Find<FrameworkElement>(page, prefix + "group");
        var reset = Find<Button>(group, prefix + "reset");
        ComboBox Pick(string name) => Find<ComboBox>(group, prefix + name);
        void Choose(string name, string value)
        {
            var combo = Pick(name);
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, value));
        }
        var forced = Find<ToggleSwitch>(group, prefix + "forced");
        var refresh = Find<Button>(page, "PlaybackSupportReload");
        await Until(() => server.SubtitleCapsReads > 0 && refresh.IsEnabled && !Shown(Pick("fallback")) &&
            controller.State.SubtitleFallbackSupported == null, "failed contract read leaves the original form usable");
        server.FailSubtitleCaps = false;
        Invoke(refresh);
        await Until(() => Shown(Pick("fallback")), "revision 40 offers a fallback language");
        Check(server.SubtitleCapsReads >= 2 && controller.State.SubtitleFallbackSupported == true, "Refresh retries subtitle support");
        var disclosure = Find<Expander>(group, prefix + "appearance");
        Check(AutomationProperties.GetName(group) == "Subtitles for new profiles" &&
            All(group).OfType<TextBlock>().Any(text => text.Text.Contains("Existing profiles keep their settings.")),
            "new-profile group has the official title and scope");
        Check(Pick("language").IsEditable && Pick("language").SelectedItem is ComboBoxItem { Tag: "pt-BR" } &&
            Pick("mode").SelectedItem is ComboBoxItem { Tag: "auto" } && forced.IsOn && !disclosure.IsExpanded &&
            Shown(reset) && server.Writes == 0, "saved language and default behavior mount without a write");
        group.StartBringIntoView();
        await Task.Delay(350);
        await Capture(outer, "new-profile-subtitles-1440.png");
        Choose("language", "");
        var panel = Field(page, "_panel")!;
        var before = controller.State.Values[key];
        // Do not yield to the pending language render before selecting Always.
        Choose("mode", "always");
        await Until(() => Field(panel, "_dialog") is ContentDialog { IsLoaded: true }, "Always asks for a language");
        ((ContentDialog)Field(panel, "_dialog")!).Hide();
        await Until(() => Field(panel, "_dialog") == null && Pick("mode").SelectedItem is ComboBoxItem { Tag: "auto" },
            "cancel restores the previous choice");
        Check(server.Writes == 0 && controller.State.Values[key] == before, "cancel leaves both the draft and server unchanged");
        await Until(() => NewProfileSubtitles.Read(controller.State.Values[key]).Language == "" &&
            !Pick("fallback").IsEnabled, "clearing the preferred language disables the fallback");
        Choose("mode", "always");
        await Until(() => Field(panel, "_dialog") is ContentDialog { IsLoaded: true }, "Always can be retried");
        var prompt = (ContentDialog)Field(panel, "_dialog")!;
        Invoke(Find<Button>(prompt, prefix + "choice_en"));
        await Until(() => Field(panel, "_dialog") == null && Pick("fallback").IsEnabled &&
            NewProfileSubtitles.Read(controller.State.Values[key]) is { Mode: "always", Language: "en" },
            "a listed language and Always on are staged together");
        Choose("mode", "auto");
        Choose("language", "");
        await Until(() => !Pick("fallback").IsEnabled, "clearing a listed language returns to no preference");
        Choose("mode", "always");
        await Until(() => Field(panel, "_dialog") is ContentDialog { IsLoaded: true }, "Always accepts a custom language");
        prompt = (ContentDialog)Field(panel, "_dialog")!;
        Invoke(Find<Button>(prompt, prefix + "other"));
        await Until(() => All(prompt).OfType<TextBox>().Any(Shown), "custom language entry is available");
        All(prompt).OfType<TextBox>().First(Shown).Text = "zh-Hant";
        Invoke(DialogButton(prompt, "Use"));
        await Until(() => Field(panel, "_dialog") == null && NewProfileSubtitles.Read(controller.State.Values[key]) is
            { Mode: "always", Language: "zh-Hant" }, "language and mode are staged together");
        Choose("fallback", "fr");
        Choose("language", "");
        forced.IsOn = false;
        disclosure.IsExpanded = true;
        await Until(() => All(group).OfType<Border>().Any(item => AutomationProperties.GetAutomationId(item) == prefix + "preview" &&
            item.ActualHeight > 0), "appearance preview mounted");
        var outlineColor = Find<ToggleButton>(group, prefix + "textOutlineColor_yellow");
        var boxColor = Find<ToggleButton>(group, prefix + "backgroundColor_black");
        var boxOpacity = Find<Slider>(group, prefix + "backgroundOpacity");
        Check(!outlineColor.IsEnabled && outlineColor.Opacity < .5 && boxOpacity.IsEnabled && boxColor.IsEnabled,
            "only the default box color and opacity are available without a text outline");
        Choose("backgroundStyle", "outline");
        await Until(() => outlineColor.IsEnabled && !boxOpacity.IsEnabled && !boxColor.IsEnabled && boxColor.Opacity < .5,
            "the outline style enables outline colors and dims the inactive box controls");
        Choose("backgroundStyle", "box");
        var outline = Find<ToggleSwitch>(group, prefix + "textOutline");
        outline.IsOn = true;
        await Until(() => outlineColor.IsEnabled && boxOpacity.IsEnabled && boxColor.IsEnabled,
            "an independent text outline also enables outline colors");
        Choose("position", "top");
        var opacity = Find<Slider>(group, prefix + "textOpacity");
        opacity.Value = 65;
        var color = Find<ToggleButton>(group, prefix + "fontColor_yellow");
        ((IToggleProvider)new ToggleButtonAutomationPeer(color).GetPattern(PatternInterface.Toggle)).Toggle();
        await Until(() => controller.State.DirtyKeys.SequenceEqual(new[] { key }) && Find<Button>(outer, "PlaybackSave").IsEnabled &&
            NewProfileSubtitles.Read(controller.State.Values[key]).Appearance.FontColor == "#facc15", "appearance edits stage in one unsaved group");
        Check(server.Writes == 0 && color.IsChecked == true && Shown(reset), "the live preview is local until Save");
        var preview = Find<Border>(group, prefix + "preview");
        preview.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .2 });
        await Task.Delay(400);
        await Capture(outer, "new-profile-subtitles-preview.png");
        await ResizeTo(window, outer, 800);
        preview.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .2 });
        await Task.Delay(400);
        Check(Math.Abs(preview.ActualHeight - preview.ActualWidth * 9 / 16) < 2 && opacity.ActualWidth > 0 &&
            ((StackPanel)preview.Child).VerticalAlignment == VerticalAlignment.Top, "narrow preview stays 16:9 with the edited top position");
        await Capture(outer, "new-profile-subtitles-800.png");
        outlineColor.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5 });
        await Task.Delay(300);
        await Capture(outer, "new-profile-subtitles-colors-800.png");
        await ResizeTo(window, outer, 1440);
        Invoke(Find<Button>(outer, "PlaybackSave"));
        await Until(() => server.Writes == 1 && controller.State.DirtyKeys.Count == 0, "one acknowledged settings save");
        using var body = JsonDocument.Parse(server.LastBody!);
        var setting = body.RootElement.GetProperty("values").EnumerateObject().Single();
        using var stored = JsonDocument.Parse(setting.Value.GetString()!);
        var root = stored.RootElement;
        var style = root.GetProperty(NewProfileSubtitles.StyleKey);
        Check(setting.Name == key && server.IfMatch == "\"node-1\"" &&
            root.GetProperty(NewProfileSubtitles.LanguageKey).ValueKind == JsonValueKind.Null &&
            root.GetProperty(NewProfileSubtitles.FallbackKey).GetString() == "fr" &&
            root.GetProperty(NewProfileSubtitles.ModeKey).GetString() == "always" &&
            !root.GetProperty(NewProfileSubtitles.ForcedKey).GetBoolean() &&
            style.EnumerateObject().Count() == 6 && style.GetProperty("textOutline").GetBoolean() &&
            style.GetProperty("backgroundStyle").GetString() == "box" && style.GetProperty("fontSize").GetString() == "medium" &&
            style.GetProperty("position").GetString() == "top" && style.GetProperty("textOpacity").GetInt32() == 65,
            "the conditional settings write preserves sparse fields and explicit None");

        server.Values[key] = """{"playback.subtitle_mode":"always","playback.show_forced_subtitles":false,"playback.subtitle_appearance":{"fontFamily":"Hiragino Sans","position":"center","fontSize":"huge"}}""";
        await controller.ReloadAsync(false);
        await Until(() => Pick("fontFamily").SelectedItem is ComboBoxItem { Tag: "Hiragino Sans" } &&
            Pick("position").SelectedItem is ComboBoxItem { Tag: "center" } && Pick("fontSize").SelectedItem is ComboBoxItem { Tag: "huge" },
            "unlisted appearance choices show stored values rather than preview fallbacks");
        Choose("fontFamily", "sans-serif");
        await Until(() => NewProfileSubtitles.Read(controller.State.Values[key]).Style("fontFamily") == "sans-serif",
            "choosing the preview default explicitly replaces the stored font");
        server.Values[key] = NewProfileSubtitles.Read(server.Values[key]).WithAppearance("fontFamily", "serif");
        await controller.ReloadAsync(true);
        await Until(() => Shown(Find<Button>(group, prefix + "useServer")) && !Find<Button>(outer, "PlaybackSave").IsEnabled,
            "overlapping edits require a decision before saving");
        Invoke(Find<Button>(group, prefix + "useServer"));
        await Until(() => Pick("fontFamily").SelectedItem is ComboBoxItem { Tag: "serif" } && !controller.State.DirtyKeys.Contains(key),
            "using the server version retires the conflicting subtitle draft");

        server.Values[key] = "malformed old value";
        await controller.ReloadAsync(false);
        await Until(() => Pick("mode").SelectedItem is ComboBoxItem { Tag: "auto" } && forced.IsOn && Shown(reset) && reset.IsEnabled,
            "invalid legacy values can be reset");
        Invoke(reset);
        await Until(() => controller.State.Values[key] == "{}" && !Shown(reset) && Find<Button>(outer, "PlaybackSave").IsEnabled,
            "Reset stages the exact empty snapshot");
        Invoke(Find<Button>(outer, "PlaybackSave"));
        await Until(() => server.Writes == 2 && server.Values[key] == "{}" && !controller.State.Saving, "Reset saved once");

        var save = Find<Button>(outer, "PlaybackSave");
        server.Values[key] = """{"playback.subtitle_language":"German","playback.subtitle_mode":"off"}""";
        await controller.ReloadAsync(false);
        await Until(() => Pick("mode").SelectedItem is ComboBoxItem { Tag: "off" } && forced.IsOn, "legacy preference loaded in Off mode");
        forced.IsOn = false;
        await Until(() => controller.State.Errors.ContainsKey(key) && !save.IsEnabled && Pick("language").IsEnabled,
            "Off still allows an invalid preferred language to be corrected");
        Choose("language", "");
        await Until(() => save.IsEnabled, "clearing the invalid preference enables Save");
        Invoke(save);
        await Until(() => server.Writes == 3 && !controller.State.Saving && NewProfileSubtitles.Read(server.Values[key]) is
            { Mode: "off", Language: "", Forced: false }, "the correction saves without changing Off or losing the forced edit");

        server.Values[key] = """{"playback.subtitle_fallback_language":"not a tag","playback.subtitle_mode":"off"}""";
        server.FailSubtitleCaps = true;
        await controller.ReloadAsync(false);
        var removeFallback = Find<Button>(group, prefix + "removeFallback");
        await Until(() => forced.IsOn && Shown(removeFallback) && removeFallback.IsEnabled && refresh.IsEnabled,
            "a failed reload of capabilities offers targeted removal of an invalid fallback");
        forced.IsOn = false;
        await Until(() => controller.State.Errors.GetValueOrDefault(key)?.Contains("fallback") == true && !save.IsEnabled,
            "validation identifies the invalid fallback");
        server.FailSubtitleCaps = false;
        Invoke(refresh);
        await Until(() => Shown(Pick("fallback")) && Pick("fallback").IsEnabled && !Pick("language").IsEnabled,
            "an invalid fallback can be cleared in Off mode without a preferred language");
        Choose("fallback", "");
        await Until(() => save.IsEnabled, "clearing the invalid fallback enables Save");
        Invoke(save);
        await Until(() => server.Writes == 4 && !controller.State.Saving, "fallback correction saved");
        using var corrected = JsonDocument.Parse(server.Values[key]);
        Check(!corrected.RootElement.TryGetProperty(NewProfileSubtitles.LanguageKey, out _) &&
            corrected.RootElement.GetProperty(NewProfileSubtitles.FallbackKey).ValueKind == JsonValueKind.Null &&
            NewProfileSubtitles.Read(server.Values[key]) is { Mode: "off", Forced: false }, "clearing only the fallback preserves the omitted preference");

        server.Values[key] = """{"playback.subtitle_language":"en"}""";
        await controller.ReloadAsync(false);
        await Until(() => Pick("fallback").IsEnabled && forced.IsOn && refresh.IsEnabled, "fallback offered on the new snapshot");
        Choose("fallback", "fr");
        forced.IsOn = false;
        await Until(() => save.IsEnabled && NewProfileSubtitles.Read(controller.State.Values[key]).Fallback == "fr", "fallback edit staged");
        var hold = server.HoldSubtitleCaps = new TaskCompletionSource();
        var staleRead = controller.RefreshSubtitleSupportAsync();
        await Until(() => server.HoldSubtitleCaps == null, "previous revision 40 read is pending");
        server.SubtitleRevision = 39;
        Invoke(refresh);
        await Until(() => controller.State.SubtitleFallbackSupported == false && !save.IsEnabled && Shown(removeFallback),
            "a confirmed downgrade blocks the unsupported draft and offers removal");
        hold.SetResult();
        await staleRead;
        Check(controller.State.SubtitleFallbackSupported == false, "a late revision 40 response cannot undo the downgrade");
        await controller.SaveAsync();
        Check(server.Writes == 4, "the controller also refuses the unsupported fallback write");
        Invoke(removeFallback);
        await Until(() => save.IsEnabled && !Shown(Pick("fallback")), "removing just the unsupported edit releases Save");
        Invoke(save);
        await Until(() => server.Writes == 5 && !controller.State.Saving, "remaining edits saved on the older server");
        Check(!server.Values[key].Contains(NewProfileSubtitles.FallbackKey) && NewProfileSubtitles.Read(server.Values[key]) is
            { Language: "en", Forced: false }, "no unsupported field is sent and other subtitle edits survive");
        Choose("mode", "off");
        server.Values.Remove(key);
        await controller.ReloadAsync(true);
        await Until(() => !Shown(group) && !controller.State.DirtyKeys.Contains(key), "a server without the key removes the group and its pending draft");
    }
}
