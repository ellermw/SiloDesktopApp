using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using Windows.Foundation;

namespace SiloPlayer.Controls;

/// <summary>
/// Makes one top-left badge give way to the watch-status mark sharing its edge (official <c>TopFittedBadge</c>,
/// #6456), following <see cref="TopBadgeFit"/>. The badge's other forms (the combined format on two pills, a
/// rating's source over its score) are built once, when first needed, and swapped into the badge's place.
/// </summary>
internal sealed class TopBadgeFitter(CardBadge badge, Border original, Action partChanged)
{
    /// <summary>Fits that measured, for the native count of work per bound card.</summary>
    internal static int Fits;

    private StackPanel? _split;
    private BadgeLifetime? _splitLifetime;
    private StackedRating? _stacked;
    private int _content;
    private (double Available, int Content, double TextFactor, bool Beside, string? Words)? _fitted;
    private FrameworkElement? _placed;

    private sealed record StackedRating(Border Pill, TextBlock Score, TextBlock? Mark, Image? Picture, Image? Source, Border? Chip, Thickness ChipPadding);

    /// <summary>The badge changed under the fitter. A new whole badge also retires the other forms built from the old one.</summary>
    internal void Invalidate(bool part)
    {
        _content++;
        if (part) return;
        _split = null;
        _splitLifetime?.Clear();
        _stacked = null;
    }

    // The same room, content and typography give the same result, so the badge is left as it is.
    private bool Unchanged(Panel host, int index, (double, int, double, bool, string?) inputs)
        => _fitted == inputs && ReferenceEquals(host.Children[index], _placed);

    private (double, int, double, bool, string?) Inputs(double available, bool beside)
        => (available, _content, App.Services?.GetService<AccessibilityService>()?.TextScaleFactor ?? 1, beside,
            (original.Child as StackPanel)?.Children.LastOrDefault() is TextBlock words ? words.Text : null);

    /// <summary>Puts the badge back as built, held to the room offered, with no watch mark to give way to.</summary>
    internal void Restore(Panel host, int index, double available)
    {
        var inputs = Inputs(available, beside: false);
        if (Unchanged(host, index, inputs)) return;
        Swap(host, index, original);
        Reset(original, badge);
        OverlayBadgeMeasure.Limit(original, available);
        (_fitted, _placed) = (inputs, original);
    }

    internal void Fit(Panel host, int index, double available, BadgeLifetime lifetime)
    {
        if (Unchanged(host, index, Inputs(available, beside: true))) return;
        Fits++;
        Measure(host, index, available, lifetime);
        // Read again: building another form may itself have counted as a change.
        (_fitted, _placed) = (Inputs(available, beside: true), (FrameworkElement)host.Children[index]);
    }

    private void Measure(Panel host, int index, double available, BadgeLifetime lifetime)
    {
        Reset(original, badge);
        // A picture of the whole value keeps its shape and only shrinks.
        if (original.Child is not StackPanel content || content.Children.LastOrDefault() is not TextBlock label)
        {
            Swap(host, index, original);
            OverlayBadgeMeasure.Limit(original, available);
            return;
        }
        var lines = badge.Lines?.Split('\n') ?? [];
        var decision = ApplyWithin(original, content, label, badge, available, canSplit: lines.Length > 1, canStack: Source() is not null);
        switch (decision.Form)
        {
            case TopBadgeForm.Split:
                _split ??= BuildSplit(lines, lifetime);
                Swap(host, index, _split);
                var line = 0;
                foreach (var part in _split.Children.OfType<Border>())
                    FitSingle(part, line++ == 0 ? badge : badge with { Images = null }, available);
                return;
            case TopBadgeForm.StackRating:
                if (Stack(available, content) is { } stacked) { Swap(host, index, stacked); return; }
                Swap(host, index, original);
                original.Visibility = Visibility.Collapsed;
                return;
            default:
                Swap(host, index, original);
                return;
        }
    }

    private static void FitSingle(Border border, CardBadge badge, double available)
    {
        Reset(border, badge);
        if (border.Child is not StackPanel content || content.Children.LastOrDefault() is not TextBlock label)
        {
            OverlayBadgeMeasure.Limit(border, available);
            return;
        }
        ApplyWithin(border, content, label, badge, available, canSplit: false, canStack: false);
    }

    // Draws the badge in the form chosen for one pill. Layout rounding can draw it a pixel wider than the sum of
    // its parts, so a badge that comes out too wide is asked again for that much less.
    private static TopBadgeDecision ApplyWithin(Border border, StackPanel content, TextBlock label, CardBadge badge, double available, bool canSplit, bool canStack)
    {
        // The badge and the mark both land on whole pixels, so the room is judged in whole pixels too.
        var room = available;
        for (var attempt = 0; ; attempt++)
        {
            var decision = Decide(border, content, label, badge, room, canSplit, canStack);
            if (decision.Form is not (TopBadgeForm.Single or TopBadgeForm.Hidden)) return decision;
            Apply(border, content, label, badge, decision, room);
            border.Measure(Unbounded);
            var over = border.DesiredSize.Width - Math.Floor(available);
            if (over <= 0 || attempt == 2 || decision.Form == TopBadgeForm.Hidden) return decision;
            room -= Math.Ceiling(over);
            Reset(border, badge);
        }
    }

    private static OverlayAppearance Look(CardBadge badge) => OverlayAppearance.Resolve(badge.Preset, badge.Style, null);
    private static double Scale(CardBadge badge) => double.IsFinite(badge.Scale) && badge.Scale > 0 ? Math.Clamp(badge.Scale, .1, 8) : 1;

    private static void Reset(Border border, CardBadge badge)
    {
        border.Visibility = Visibility.Visible;
        border.MaxWidth = double.PositiveInfinity;
        if (border.Child is not StackPanel content) return;
        var look = Look(badge);
        var scale = Scale(badge);
        border.Padding = new Thickness(look.PaddingInline * scale, look.PaddingBlock * scale, look.PaddingInline * scale, look.PaddingBlock * scale);
        content.Spacing = look.IconGap * scale;
        // A cached alternative can miss the accessibility tree walk while another form is shown.
        var accessibility = App.Services?.GetService<AccessibilityService>();
        var size = look.FontSize * scale;
        var scaled = size * (accessibility?.TextScaleFactor ?? 1);
        foreach (var text in Texts(content))
        {
            if (Math.Abs(text.FontSize - scaled) > .001) accessibility?.SetLayoutTextSize(text, size, size);
            text.Margin = default;
            text.RenderTransform = null;
            text.MaxWidth = double.PositiveInfinity;
        }
    }

    // The label, and the text of a source chip before it: both are glyphs that may condense.
    private static IEnumerable<TextBlock> Texts(StackPanel content)
    {
        foreach (var child in content.Children)
            if (child is TextBlock text) yield return text;
            else if (child is Border { Child: TextBlock chip }) yield return chip;
    }

    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    private static (double Padding, double Gap) Compact(CardBadge badge)
    {
        var look = Look(badge);
        return TopBadgeFit.Compact(look.PaddingInline, look.IconGap, Scale(badge));
    }

    private static TopBadgeDecision Decide(Border border, StackPanel content, TextBlock label, CardBadge badge, double available, bool canSplit, bool canStack)
    {
        var trimming = label.TextTrimming;
        label.TextTrimming = TextTrimming.None;
        double media = 0;
        var hasChip = false;
        foreach (var child in content.Children.OfType<FrameworkElement>().Where(child => child != label))
        {
            child.MaxWidth = double.PositiveInfinity;
            child.Measure(Unbounded);
            media += child.DesiredSize.Width;
            hasChip |= child is Border { Child: TextBlock };
        }
        label.Measure(Unbounded);
        var text = label.DesiredSize.Width;
        label.TextTrimming = trimming;
        var both = media > 0 && text > 0;
        var (compactPadding, compactGap) = Compact(badge);
        return TopBadgeFit.Select(new TopBadgeMeasure(available,
            border.BorderThickness.Left + border.BorderThickness.Right, border.Padding.Left + border.Padding.Right, 2 * compactPadding,
            media, text, both ? content.Spacing : 0, both ? compactGap : 0, hasChip, canSplit, canStack));
    }

    private static void Apply(Border border, StackPanel content, TextBlock label, CardBadge badge, TopBadgeDecision decision, double available)
    {
        if (decision.Form == TopBadgeForm.Hidden) { border.Visibility = Visibility.Collapsed; return; }
        var scale = Scale(badge);
        if (decision.Compact)
        {
            var (inline, gap) = Compact(badge);
            border.Padding = new Thickness(inline, border.Padding.Top, inline, border.Padding.Bottom);
            content.Spacing = gap;
        }
        if (decision.Truncate)
        {
            // What is left for the words once the pill, its picture and the gap are drawn, at the condensed width.
            var others = content.Children.OfType<FrameworkElement>().Where(child => child != label).ToArray();
            var room = available - border.BorderThickness.Left - border.BorderThickness.Right - border.Padding.Left - border.Padding.Right
                - others.Sum(child => child.DesiredSize.Width) - others.Length * content.Spacing;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.MaxWidth = Math.Max(0, room / decision.ScaleX);
        }
        if (decision.ScaleX < 1)
            foreach (var text in Texts(content))
            {
                text.Measure(Unbounded);
                var natural = Math.Min(text.DesiredSize.Width, text.MaxWidth);
                text.RenderTransform = new ScaleTransform { ScaleX = decision.ScaleX };
                // The narrower drawing gives back the room the natural width took.
                text.Margin = new Thickness(0, 0, -natural * (1 - decision.ScaleX), 0);
            }
    }

    // The rating's mark and bare score, when the badge has both.
    private (string Mark, string Score)? Source()
        => OverlayBadgeRenderer.SourceMark(badge.OverlayId) is { } mark
            ? (mark, badge.Text.StartsWith(mark + " ", StringComparison.OrdinalIgnoreCase) ? badge.Text[(mark.Length + 1)..] : badge.Text)
            : null;

    private StackPanel BuildSplit(string[] lines, BadgeLifetime lifetime)
    {
        // Register once per fitter. Retiring a split can happen inside the parent's detach loop.
        if (_splitLifetime is null)
        {
            var parts = _splitLifetime = new BadgeLifetime();
            lifetime.Add(() => parts.SetAttached(true), () => parts.SetAttached(false));
        }
        var panel = new StackPanel { Spacing = Look(badge).StackGap * Scale(badge), HorizontalAlignment = HorizontalAlignment.Left };
        void Changed() { if (ReferenceEquals(panel, _split)) partChanged(); }
        for (var index = 0; index < lines.Length; index++)
        {
            var text = lines[index];
            var config = badge.Config with { Position = OverlayPosition.TopLeft, ShowIcon = index == 0 ? badge.Config.ShowIcon : false, Image = index == 0 ? badge.Config.Image : null };
            var part = OverlayBadgeRenderer.Build(text, badge.OverlayId, config, badge.Preset, badge.Scale, badge.Style, null,
                index == 0 ? badge.Images : null, () => text, _splitLifetime, Changed);
            panel.Children.Add(part);
        }
        return panel;
    }

    // Source over the whole score, both shrinking together down to half size.
    private Border? Stack(double available, StackPanel content)
    {
        if (Source() is not { } rating) return null;
        var look = Look(badge);
        var scale = Scale(badge);
        var inline = Compact(badge).Padding;
        var chrome = 2 * inline + original.BorderThickness.Left + original.BorderThickness.Right;
        var parts = _stacked ??= BuildStack(rating, content, look, inline, scale);
        var accessibility = App.Services?.GetService<AccessibilityService>();
        void Size(TextBlock line, double ratio)
        {
            var size = look.FontSize * scale * ratio;
            if (accessibility is null) line.FontSize = line.LineHeight = size;
            else accessibility.SetLayoutTextSize(line, size, size);
        }

        Size(parts.Score, 1);
        if (parts.Mark is not null) Size(parts.Mark, 1);
        parts.Score.Measure(Unbounded);
        double markWidth;
        if (parts.Source is { } source) { source.Measure(Unbounded); markWidth = source.DesiredSize.Width; }
        else
        {
            parts.Mark!.Measure(Unbounded);
            markWidth = parts.Mark.DesiredSize.Width + (parts.Chip is null ? 0 : parts.ChipPadding.Left + parts.ChipPadding.Right);
        }
        if (TopBadgeFit.StackedRatingScale(available, chrome, Math.Max(markWidth, parts.Score.DesiredSize.Width)) is not { } fit) return null;
        Size(parts.Score, fit);
        if (parts.Mark is not null) Size(parts.Mark, fit);
        if (parts.Picture is not null) parts.Picture.Height = parts.Source!.Height * fit;
        if (parts.Chip is not null)
            parts.Chip.Padding = new Thickness(parts.ChipPadding.Left * fit, parts.ChipPadding.Top * fit, parts.ChipPadding.Right * fit, parts.ChipPadding.Bottom * fit);
        return parts.Pill;
    }

    private StackedRating BuildStack((string Mark, string Score) rating, StackPanel content, OverlayAppearance look, double inline, double scale)
    {
        var label = (TextBlock)content.Children[^1];
        var chip = content.Children.OfType<Border>().FirstOrDefault(child => child.Child is TextBlock);
        var source = content.Children.OfType<Image>().FirstOrDefault();
        TextBlock Line(string value) => new()
        {
            Text = look.Uppercase ? value.ToUpperInvariant() : value, FontFamily = label.FontFamily, FontWeight = label.FontWeight, CharacterSpacing = label.CharacterSpacing,
            Foreground = label.Foreground, HorizontalAlignment = HorizontalAlignment.Center, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };

        var score = Line(rating.Score);
        var mark = source is null ? Line(rating.Mark) : null;
        if (mark is not null && chip?.Child is TextBlock chipText) mark.Foreground = chipText.Foreground;
        var lines = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        Image? picture = null;
        Border? marked = null;
        if (source is not null)
            lines.Children.Add(picture = new Image { FlowDirection = FlowDirection.LeftToRight, Source = source.Source, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center });
        else if (chip is not null)
            lines.Children.Add(marked = new Border { Background = chip.Background, CornerRadius = chip.CornerRadius, HorizontalAlignment = HorizontalAlignment.Center, Child = mark });
        else lines.Children.Add(mark!);
        lines.Children.Add(score);

        var pill = new Border
        {
            Tag = badge.OverlayId, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false,
            Background = original.Background, BorderBrush = original.BorderBrush, BorderThickness = original.BorderThickness, CornerRadius = original.CornerRadius,
            Padding = new Thickness(inline, look.PaddingBlock * scale, inline, look.PaddingBlock * scale), Child = lines,
        };
        AutomationProperties.SetName(pill, rating.Mark + " " + rating.Score);
        return new(pill, score, mark, picture, source, marked, chip?.Padding ?? default);
    }

    private static void Swap(Panel host, int index, FrameworkElement element)
    {
        if (!ReferenceEquals(host.Children[index], element)) host.Children[index] = element;
    }
}
