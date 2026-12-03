using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Text;
using Windows.System;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Controls;

public sealed class MetadataTagsInput : UserControl
{
    private readonly WrapPanel _chips = new() { HorizontalSpacing = 6, VerticalSpacing = 6 };
    private readonly TextBox _input = new() { MinWidth = 80, Width = 140, MinHeight = 22,
        Padding = new Thickness(0), FontSize = 14, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly List<string> _values;
    private readonly string _placeholderKey;
    public event EventHandler? Changed;
    public event EventHandler? DraftChanged;
    public string[] Values => _values.ToArray();
    public bool HasPending => !string.IsNullOrWhiteSpace(_input.Text);
    public MetadataTagsInput(IEnumerable<string> values, string placeholderKey)
    {
        _placeholderKey = placeholderKey;
        _values = values.ToList(); MinHeight = 36;
        Content = new Border { Child = _chips, Padding = new Thickness(12, 6, 12, 6), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), MinHeight = 36,
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" })
            _input.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var key in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            _input.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Tapped += (_, _) => _input.Focus(FocusState.Programmatic);
        Render();
        // Official #4287: IME candidate Enter, Backspace and commas are not tag edits.
        var composition = SiloPlayer.Helpers.ImeCompositionGuard.Attach(_input);
        _input.KeyDown += (_, e) =>
        {
            if (SiloPlayer.Helpers.ImeCompositionGuard.ShouldIgnore(composition, e)) return;
            if (e.Key == VirtualKey.Enter) { Commit(); e.Handled = true; }
            if (e.Key == VirtualKey.Back && _input.Text.Length == 0 && _values.Count > 0)
            { _values.RemoveAt(_values.Count - 1); Render(); Changed?.Invoke(this, EventArgs.Empty); e.Handled = true; }
        };
        _input.LostFocus += (_, _) => Commit();
        _input.TextChanged += (_, _) =>
        {
            if (!composition.IsComposing && _input.Text.Contains(',')) Commit();
            DraftChanged?.Invoke(this, EventArgs.Empty);
        };
    }
    public void CommitPending() => Commit();
    public void DiscardPending() => _input.Text = "";
    /// <summary>The visible label that names the text field where tags are typed for assistive technology (official #5118).</summary>
    public void LabelBy(FrameworkElement label) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(_input, label);
    public void SetValues(IEnumerable<string> values)
    {
        _values.Clear(); _values.AddRange(values); Render();
    }
    private void Commit()
    {
        var additions = _input.Text.Split(',').Select(value => value.Trim()).Where(value => value.Length > 0).ToArray();
        _input.Text = "";
        foreach (var value in additions) if (!_values.Contains(value)) _values.Add(value);
        if (additions.Length > 0) { Render(); Changed?.Invoke(this, EventArgs.Empty); }
    }
    private void Render()
    {
        _chips.Children.Clear();
        foreach (var value in _values)
        {
            var label = new TextBlock { Text = value, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            var remove = new Button { Content = WebUiIcon.Create("x", 12, (Brush)Application.Current.Resources["PrimaryTextBrush"]),
                Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(2), CornerRadius = new CornerRadius(8),
                Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "Remove " + value);
            remove.Click += (_, _) => { _values.Remove(value); Render(); Changed?.Invoke(this, EventArgs.Empty); };
            var contents = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { label, remove } };
            var accent = (SolidColorBrush)Application.Current.Resources["AccentBrush"];
            var chip = new Border { Child = contents, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(accent.Color) { Opacity = .15 } };
            _chips.Children.Add(chip);
        }
        RefreshPlaceholder();
        _chips.Children.Add(_input);
    }

    internal void RefreshPlaceholder() => _input.PlaceholderText = _values.Count == 0 ? AppStrings.Get(_placeholderKey) : "";
}
