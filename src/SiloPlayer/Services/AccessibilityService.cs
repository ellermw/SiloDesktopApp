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
    public void ApplySaved(DependencyObject? root = null, Action<DependencyObject>? visit = null)
    {
        var settings = settingsService.Load();
        root ??= App.MainWindowInstance?.Content;
        if (root == null || !AccessibilityTypographyPolicy.RequiresTreeWalk(
                settings.UiTextScale, settings.UiTextWeight, _typographyModified))
            return;
        ApplyTypography(root, TextScaleFactor, settings.UiTextWeight == "strong", visit);
    }

    /// <summary>
    /// Sizes only the text that has no size from an earlier walk, for what a page draws after it was walked. Text already sized
    /// is left as it is, so a size the page has changed since is not put back. Returns how many elements were sized.
    /// </summary>
    public int ApplySavedToNew(DependencyObject root, Action<DependencyObject>? visit = null)
    {
        if (!ChangesText) return 0;
        var settings = settingsService.Load();
        return ApplyTypographyTree(root, TextScaleFactor, settings.UiTextWeight == "strong", onlyNew: true, visit);
    }

    /// <summary>Whether the saved preferences draw text differently from the design: a larger size or a bolder weight.</summary>
    public bool ChangesText => TextScaleFactor != 1 || settingsService.Load().UiTextWeight == "strong";

    /// <summary>Whether <see cref="ApplySaved"/> has anything to do; false with default text that was never changed.</summary>
    public bool NeedsApplySaved
    {
        get
        {
            var settings = settingsService.Load();
            return AccessibilityTypographyPolicy.RequiresTreeWalk(settings.UiTextScale, settings.UiTextWeight, _typographyModified);
        }
    }

    private void ApplyTypography(DependencyObject node, double scale, bool strong, Action<DependencyObject>? visit = null)
    {
        // Once any element is rewritten, retained pages may hold scaled values
        // that must be restored even after the preference returns to default.
        if (scale != 1 || strong) _typographyModified = true;
        ApplyTypographyTree(node, scale, strong, onlyNew: false, visit);
    }

    private int ApplyTypographyTree(DependencyObject node, double scale, bool strong, bool onlyNew, Action<DependencyObject>? visit)
    {
        // Capture/apply descendants while their inherited font is still unscaled.
        // Changing a parent first made newly realized child baselines compound the scale.
        var sized = 0;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            sized += ApplyTypographyTree(VisualTreeHelper.GetChild(node, i), scale, strong, onlyNew, visit);

        visit?.Invoke(node);
        // Rows are added under panels that were sized long ago, so a later look goes through them all and passes over each sized element.
        if (onlyNew && node is FrameworkElement element && element.GetValue(BaselineProperty) != null) return sized;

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
            sized++;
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
            sized++;
        }
        return sized;
    }

    /// <summary>
    /// The unscaled typography of an element seen for the first time. Content drawn inside something already sized can take its enlarged
    /// size or weight from there, by inheritance or through its template: that is the ancestor's unscaled value, not a new one to enlarge
    /// again. An equal value alone does not say so (a style can set the same number), so the ancestor's is moved to see whether it follows.
    /// </summary>
    private static Baseline NewBaseline(DependencyObject node, DependencyProperty sizeProperty, DependencyProperty weightProperty,
        double size, FontWeight weight, double lineHeight = 0)
    {
        for (var parent = VisualTreeHelper.GetParent(node); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not Control scaled || scaled.GetValue(BaselineProperty) is not Baseline above) continue;
            if (Math.Abs(scaled.FontSize - size) < 0.01)
            {
                var probe = size + 7.25;
                if (Follows(scaled, Control.FontSizeProperty, probe, () => Math.Abs((double)node.GetValue(sizeProperty) - probe) < 0.01))
                    size = above.FontSize;
            }
            if (scaled.FontWeight.Weight == weight.Weight)
            {
                var probe = new FontWeight { Weight = weight.Weight == 100 ? (ushort)900 : (ushort)100 };
                if (Follows(scaled, Control.FontWeightProperty, probe, () => ((FontWeight)node.GetValue(weightProperty)).Weight == probe.Weight))
                    weight = above.FontWeight;
            }
            break;
        }
        return new(size, weight, lineHeight);
    }

    /// <summary>Whether <paramref name="moved"/> becomes true while the sized ancestor briefly holds another value.</summary>
    private static bool Follows(Control ancestor, DependencyProperty property, object probe, Func<bool> moved)
    {
        // A sized ancestor's size and weight are its own local values, so they are put back as they were.
        var own = ancestor.GetValue(property);
        ancestor.SetValue(property, probe);
        var followed = moved();
        ancestor.SetValue(property, own);
        return followed;
    }

    /// <summary>
    /// A size chosen by a page's layout, such as a heading that changes with the window: the text scale applies on top of
    /// it, and stays on it when the typography is applied again.
    /// </summary>
    public void SetLayoutTextSize(TextBlock text, double fontSize, double lineHeight)
    {
        var baseline = (Baseline?)text.GetValue(BaselineProperty);
        var settings = settingsService.Load();
        var scale = AccessibilityTypographyPolicy.ScaleFactor(settings.UiTextScale);
        text.SetValue(BaselineProperty, new Baseline(fontSize, baseline?.FontWeight ?? text.FontWeight, lineHeight));
        text.FontSize = fontSize * scale;
        text.LineHeight = lineHeight * scale;
        // A first layout can precede the incremental walk, which skips elements with a baseline.
        if (baseline == null && settings.UiTextWeight == "strong") text.FontWeight = StrongWeight(text.FontWeight);
    }

    /// <summary>Keep a responsive control's design size for later typography walks, just as for a TextBlock.</summary>
    public void SetLayoutTextSize(Control control, double fontSize)
    {
        var baseline = (Baseline?)control.GetValue(BaselineProperty);
        var settings = settingsService.Load();
        control.SetValue(BaselineProperty, new Baseline(fontSize, baseline?.FontWeight ?? control.FontWeight));
        control.FontSize = fontSize * AccessibilityTypographyPolicy.ScaleFactor(settings.UiTextScale);
        if (baseline == null && settings.UiTextWeight == "strong") control.FontWeight = StrongWeight(control.FontWeight);
    }

    /// <summary>
    /// Text whose size and weight a control has just written again as its design values, such as a card bound to another item: the app's
    /// text size goes on top of them. The caller writes both for every element it passes, so nothing is enlarged twice.
    /// </summary>
    public void ApplyToRewritten(params TextBlock[] texts)
    {
        var changes = ChangesText;
        var strong = settingsService.Load().UiTextWeight == "strong";
        foreach (var text in texts)
        {
            // The kept values are the ones just replaced.
            text.ClearValue(BaselineProperty);
            if (changes) ApplyTypography(text, TextScaleFactor, strong);
        }
    }

    private static string NormalizeScale(string? value) => value is "large" or "x-large" ? value : "default";
    private static FontWeight StrongWeight(FontWeight baseline) => new()
    {
        Weight = baseline.Weight switch { < 500 => 520, < 600 => 600, < 700 => 700, _ => 800 }
    };
}
