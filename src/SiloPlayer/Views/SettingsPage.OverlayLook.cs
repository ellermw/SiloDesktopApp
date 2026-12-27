using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class SettingsPage
{
    private void BuildAdvancedOverlayLook()
    {
        AdvancedOverlayLookHost.Children.Clear();
        if (!_cardOverlayService.AdvancedAvailable || _cardOverlayDraft is null || !IsCurrentCardOverlayDraft()) return;
        var current = _cardOverlayDraft.Style ?? new OverlayStyle();
        var owner = _cardOverlayService.CaptureImageOwner();
        void Set(Func<OverlayStyle, OverlayStyle> change)
        {
            if (_cardOverlayDraft is null || !IsCurrentCardOverlayDraft() || !_cardOverlayService.AdvancedAvailable || !_cardOverlayService.IsCurrentImageOwner(owner)) return;
            var style = _cardOverlayDraft.Style ?? new();
            var next = change(style);
            // WinUI raises TextChanged for a colour box's initial text. An unchanged
            // look must not save and turn server defaults into a profile override.
            if (next == style) return;
            _cardOverlayDraft = _cardOverlayDraft with { Style = next };
            UpdateCardOverlayPreview(); ScheduleCardOverlaySave();
        }
        AdvancedOverlayLookHost.Children.Add(new TextBlock { Text = "Customize look", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        void Number(string label, double? value, double minimum, double maximum, Action<double?> changed, bool integral = false)
        {
            var box = new NumberBox { Header = label, Minimum = minimum, Maximum = maximum, Value = value ?? double.NaN, SmallChange = integral ? 1 : .25, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            var normalizing = false;
            box.ValueChanged += (_, args) =>
            {
                if (normalizing) return;
                double? next = double.IsFinite(args.NewValue) ? args.NewValue : null;
                if (integral && next.HasValue)
                {
                    next = Math.Clamp(Math.Round(next.Value, MidpointRounding.AwayFromZero), minimum, maximum);
                    // Normalize typed fractions as well as spinner input before scheduling a save.
                    if (box.Value != next.Value)
                    {
                        normalizing = true;
                        try { box.Value = next.Value; }
                        finally { normalizing = false; }
                    }
                }
                changed(next);
            };
            AdvancedOverlayLookHost.Children.Add(box);
        }
        Number("Size (0.75–2)", current.Size, .75, 2, value => Set(style => style with { Size = value }));
        Number("Border width (0–3)", current.BorderWidth, 0, 3, value => Set(style => style with { BorderWidth = value }), integral: true);
        void Choice(string label, string? selected, string[] options, Action<string?> changed)
        {
            var box = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch };
            box.Items.Add(new ComboBoxItem { Content = "Preset default", Tag = "" });
            foreach (var option in options) box.Items.Add(new ComboBoxItem { Content = option, Tag = option });
            box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == (selected ?? "")) ?? box.Items[0];
            box.SelectionChanged += (_, _) => changed((box.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } value ? value : null);
            AdvancedOverlayLookHost.Children.Add(box);
        }
        Choice(L("web.settings.overlays.look.shape", "Shape"), current.Shape, ["pill", "rounded", "square"], value => Set(style => style with { Shape = value }));
        Choice("Font weight", current.FontWeight, ["regular", "semibold", "extrabold"], value => Set(style => style with { FontWeight = value }));
        void Color(string label, string? selected, bool alpha, Action<string?> changed)
        {
            var box = new TextBox { Header = label, Text = selected ?? "", PlaceholderText = alpha ? "#RRGGBBAA (blank uses preset)" : "#RRGGBB (blank uses preset)", MaxLength = alpha ? 9 : 7 };
            box.TextChanged += (_, _) =>
            {
                var text = box.Text.Trim();
                if (text.Length == 0) changed(null);
                else if (text.Length == (alpha ? 9 : 7) && OverlayColor.Parse(text) is not null) changed(text);
            };
            AdvancedOverlayLookHost.Children.Add(box);
        }
        Color("Background", current.Background, true, value => Set(style => style with { Background = value }));
        Color("Text color", current.TextColor, false, value => Set(style => style with { TextColor = value }));
        Color("Border color", current.BorderColor, true, value => Set(style => style with { BorderColor = value }));
        Choice("Uppercase", current.Uppercase?.ToString().ToLowerInvariant(), ["true", "false"], value => Set(style => style with { Uppercase = value is null ? null : value == "true" }));
        Choice(L("web.settings.overlays.look.shadow", "Shadow"), current.Shadow?.ToString().ToLowerInvariant(), ["true", "false"], value => Set(style => style with { Shadow = value is null ? null : value == "true" }));
        var reset = new Button { Content = "Use preset look" };
        reset.Click += (_, _) => { Set(_ => new OverlayStyle()); BuildAdvancedOverlayLook(); };
        AdvancedOverlayLookHost.Children.Add(reset);
    }

    private StackPanel BuildBadgeImageControls(BadgeEdit edit, OverlayItemConfig config, ApiIdentityContext owner)
    {
        var contents = new StackPanel { Spacing = 8 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(contents, "BadgeAdjustImages");
        ComboBox Picker(string label, string none, string? selected, Action<string?> changed)
        {
            var picker = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
            picker.Items.Add(new ComboBoxItem { Content = none, Tag = "" });
            foreach (var image in _cardOverlayService.Images)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(PosterCard.BuildAdvancedBadge("Sample", "resolution", new(true, OverlayPosition.TopLeft) { Image = image.Ref }, "minimal", images: _cardOverlayService));
                row.Children.Add(new TextBlock { Text = image.Name, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                picker.Items.Add(new ComboBoxItem { Content = row, Tag = image.Ref });
            }
            if (selected is not null && !picker.Items.Cast<ComboBoxItem>().Any(item => (string)item.Tag == selected))
                picker.Items.Add(new ComboBoxItem { Content = L("web.settings.overlays.images.removed", "Removed image"), Tag = selected });
            picker.SelectedItem = picker.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == (selected ?? "")) ?? picker.Items[0];
            picker.SelectionChanged += (_, _) => changed((picker.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } value ? value : null);
            return picker;
        }
        contents.Children.Add(Picker(L("web.settings.overlays.images.iconImage", "Icon image"), L("web.settings.overlays.images.builtInIcon", "Built-in icon"), config.Image, reference =>
        {
            if (_cardOverlayService.IsCurrentImageOwner(owner) && edit.Read() is { } current) edit.Write(current with { Image = reference });
        }));
        var supportsValueImages = edit.HasValueImages;
        var values = config.ValueImages ?? new Dictionary<string, string>();
        if (supportsValueImages || values.Count > 0)
        {
            contents.Children.Add(new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    BadgeAdjustText(L("web.settings.overlays.images.valueImages", "Images for values"), heading: true),
                    BadgeAdjustText(L("web.settings.overlays.images.valueImagesHelp", "Replaces the whole badge while it shows that value.")),
                },
            });
        }
        foreach (var pair in values.Take(32))
        {
            var key = pair.Key;
            contents.Children.Add(Picker(L("web.settings.overlays.images.imageFor", "Image for " + key, Args(("value", key))), L("web.settings.overlays.images.noImage", "No image"), pair.Value, reference => Assign(key, reference)));
        }
        if (supportsValueImages)
        {
            // Custom keys match raw title values. MaxLength counts UTF-16 units, not Unicode scalars.
            var custom = CustomCardOverlays.IsId(edit.Id);
            var keyBox = new TextBox { Header = L("web.settings.overlays.images.value", "Value"), MaxLength = custom ? 0 : 64 };
            contents.Children.Add(keyBox);
            string? selectedImage = null;
            var add = new Button { Content = L("web.settings.overlays.images.addValueImage", "Add the value image"), IsEnabled = false };
            string? NewKey()
            {
                var key = custom ? keyBox.Text : keyBox.Text.Trim();
                if (key.Length == 0 || key.EnumerateRunes().Count() > 64 || edit.Read() is not { } current
                    || current.ValueImages?.Count >= 32 || current.ValueImages?.ContainsKey(key) == true) return null;
                return key;
            }
            void UpdateAdd() => add.IsEnabled = selectedImage is not null && NewKey() is not null;
            var picker = Picker(L("web.settings.overlays.images.newValueImage", "Image for the new value"), L("web.settings.overlays.images.pickImage", "Pick an image"), null, reference => { selectedImage = reference; UpdateAdd(); });
            keyBox.TextChanged += (_, _) => UpdateAdd();
            add.Click += (_, _) =>
            {
                if (!add.IsEnabled || selectedImage is null || !_cardOverlayService.IsCurrentImageOwner(owner) || NewKey() is not { } key) return;
                Assign(key, selectedImage);
                contents.Children.Insert(contents.Children.IndexOf(keyBox), Picker(L("web.settings.overlays.images.imageFor", "Image for " + key, Args(("value", key))), L("web.settings.overlays.images.noImage", "No image"), selectedImage, reference => Assign(key, reference)));
                keyBox.Text = ""; picker.SelectedIndex = 0;
            };
            contents.Children.Add(picker); contents.Children.Add(add);
        }
        void Assign(string key, string? reference)
        {
            if (!_cardOverlayService.IsCurrentImageOwner(owner) || edit.Read() is not { } current) return;
            var map = current.ValueImages?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
            if (reference is null) map.Remove(key); else if (map.Count < 32 || map.ContainsKey(key)) map[key] = reference;
            edit.Write(current with { ValueImages = map });
        }
        return contents;
    }
}
