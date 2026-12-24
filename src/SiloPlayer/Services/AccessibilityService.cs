using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using Windows.UI.Text;

namespace SiloPlayer.Services;

/// <summary>Applies the WebUI readability preferences to native WinUI content.</summary>
public sealed class AccessibilityService(SettingsService settingsService, ThemeService themeService)
{
    private sealed record Baseline(double FontSize, FontWeight FontWeight, double LineHeight = 0);
    // XAML can recreate a managed wrapper while the native element remains in the tree.
    // Store the original typography on the element so another layout pass sees the same baseline.
    private static readonly DependencyProperty BaselineProperty = DependencyProperty.RegisterAttached(
        "TypographyBaseline", typeof(object), typeof(AccessibilityService), new PropertyMetadata(null));
    private bool _typographyModified;

    public double TextScaleFactor => AccessibilityTypographyPolicy.ScaleFactor(settingsService.Load().UiTextScale);
    public event Action? TextScaleChanged;

    public void Apply(string textScale, string textWeight, bool highContrast, DependencyObject? root = null)
    {
        var settings = settingsService.Load();
        var previousFactor = TextScaleFactor;
        settings.UiTextScale = NormalizeScale(textScale);
        settings.UiTextWeight = textWeight == "strong" ? "strong" : "default";
        settings.UiHighContrast = highContrast;
        settingsService.Save(settings);

        // ApplyTheme reads the just-saved preference and applies the in-app high-contrast
        // palette itself, then a Windows contrast theme over it; writing brushes here
        // afterwards would cover the system palette. Turning high contrast off stays exact.
        themeService.ApplyTheme(themeService.CurrentTheme);

        var factor = TextScaleFactor;
        if (factor != previousFactor) TextScaleChanged?.Invoke();
        root ??= App.MainWindowInstance?.Content;
        if (root != null) ApplyTypography(root, factor, settings.UiTextWeight == "strong");
    }

    /// <summary>
    /// Applies saved typography to newly shown content. Brushes are application
    /// resources already set by <see cref="Apply"/> and ThemeService, so route
    /// navigation must not persist settings or reapply the theme.
    /// </summary>
    public void ApplySaved(DependencyObject? root = null)
    {
        var settings = settingsService.Load();
        root ??= App.MainWindowInstance?.Content;
        if (root == null || !AccessibilityTypographyPolicy.RequiresTreeWalk(
                settings.UiTextScale, settings.UiTextWeight, _typographyModified))
            return;
        ApplyTypography(root, TextScaleFactor, settings.UiTextWeight == "strong");
    }

    /// <summary>
    /// Sizes only the text that has no size from an earlier walk, for what a page draws after it was walked. Text already sized
    /// is left as it is, so a size the page has changed since is not put back.
    /// </summary>
    public void ApplySavedToNew(DependencyObject root)
    {
        var settings = settingsService.Load();
        var scale = TextScaleFactor;
        var strong = settings.UiTextWeight == "strong";
        if (scale == 1 && !strong) return;
        ApplyTypographyTree(root, scale, strong, onlyNew: true);
    }

    /// <summary>Whether <see cref="ApplySaved"/> has anything to do; false with default text that was never changed.</summary>
    public bool NeedsApplySaved
    {
        get
        {
            var settings = settingsService.Load();
            return AccessibilityTypographyPolicy.RequiresTreeWalk(settings.UiTextScale, settings.UiTextWeight, _typographyModified);
        }
    }

    private void ApplyTypography(DependencyObject node, double scale, bool strong)
    {
        // Once any element is rewritten, retained pages may hold scaled values
        // that must be restored even after the preference returns to default.
        if (scale != 1 || strong) _typographyModified = true;
        ApplyTypographyTree(node, scale, strong);
    }

    private void ApplyTypographyTree(DependencyObject node, double scale, bool strong, bool onlyNew = false)
    {
        // Capture/apply descendants while their inherited font is still unscaled.
        // Changing a parent first made newly realized child baselines compound the scale.
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            ApplyTypographyTree(VisualTreeHelper.GetChild(node, i), scale, strong, onlyNew);

        if (onlyNew && node is FrameworkElement element && element.GetValue(BaselineProperty) != null) return;

        if (node is TextBlock text)
        {
            var baseline = (Baseline?)text.GetValue(BaselineProperty);
            if (baseline == null)
            {
                baseline = NewBaseline(text, TextBlock.FontSizeProperty, TextBlock.FontWeightProperty, text.FontSize, text.FontWeight, text.LineHeight);
                text.SetValue(BaselineProperty, baseline);
            }
            text.FontSize = baseline.FontSize * scale;
            text.LineHeight = baseline.LineHeight * scale;
            text.FontWeight = strong ? StrongWeight(baseline.FontWeight) : baseline.FontWeight;
        }
        else if (node is Control control)
        {
            var baseline = (Baseline?)control.GetValue(BaselineProperty);
            if (baseline == null)
            {
                baseline = NewBaseline(control, Control.FontSizeProperty, Control.FontWeightProperty, control.FontSize, control.FontWeight);
                control.SetValue(BaselineProperty, baseline);
            }
            control.FontSize = baseline.FontSize * scale;
            control.FontWeight = strong ? StrongWeight(baseline.FontWeight) : baseline.FontWeight;
        }
    }

    /// <summary>
    /// The unscaled typography of an element seen for the first time. A page shown inside a shell that was already walked inherits the
    /// shell's enlarged size and weight: those are the ancestor's unscaled values, not a new baseline to scale again.
    /// </summary>
    private static Baseline NewBaseline(DependencyObject node, DependencyProperty sizeProperty, DependencyProperty weightProperty,
        double size, FontWeight weight, double lineHeight = 0)
    {
        for (var parent = VisualTreeHelper.GetParent(node); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not Control scaled || scaled.GetValue(BaselineProperty) is not Baseline above) continue;
            if (node.ReadLocalValue(sizeProperty) == DependencyProperty.UnsetValue && Math.Abs(scaled.FontSize - size) < 0.01) size = above.FontSize;
            if (node.ReadLocalValue(weightProperty) == DependencyProperty.UnsetValue && scaled.FontWeight.Weight == weight.Weight) weight = above.FontWeight;
            break;
        }
        return new(size, weight, lineHeight);
    }

    /// <summary>
    /// A size chosen by a page's layout, such as a heading that changes with the window: the text scale applies on top of
    /// it, and stays on it when the typography is applied again.
    /// </summary>
    public void SetLayoutTextSize(TextBlock text, double fontSize, double lineHeight)
    {
        var baseline = (Baseline?)text.GetValue(BaselineProperty);
        var scale = TextScaleFactor;
        text.SetValue(BaselineProperty, new Baseline(fontSize, baseline?.FontWeight ?? text.FontWeight, lineHeight));
        text.FontSize = fontSize * scale;
        text.LineHeight = lineHeight * scale;
    }

    private static string NormalizeScale(string? value) => value is "large" or "x-large" ? value : "default";
    private static FontWeight StrongWeight(FontWeight baseline) => new()
    {
        Weight = baseline.Weight switch { < 500 => 520, < 600 => 600, < 700 => 700, _ => 800 }
    };
}
