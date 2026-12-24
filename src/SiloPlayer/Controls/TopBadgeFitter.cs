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
internal sealed class TopBadgeFitter(CardBadge badge, Border original)
{
    private StackPanel? _split;
    private Border? _stacked;

    /// <summary>The element this badge was built as.</summary>
    internal Border Original => original;

    /// <summary>Puts the badge back as built, with nothing beside it to give way to.</summary>
    internal void Restore(Panel host, int index)
    {
        Swap(host, index, original);
        Reset(original, badge);
    }

    internal void Fit(Panel host, int index, double available, BadgeLifetime lifetime)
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
        var decision = Decide(border, content, label, available, canSplit, canStack);
        if (decision.Form is not (TopBadgeForm.Single or TopBadgeForm.Hidden)) return decision;
        Apply(border, content, label, badge, decision, available);
        border.Measure(Unbounded);
        var over = border.DesiredSize.Width - available;
        if (over <= 0) return decision;
        var room = available - Math.Ceiling(over);
        Reset(border, badge);
        decision = Decide(border, content, label, room, canSplit, canStack);
        if (decision.Form is TopBadgeForm.Single or TopBadgeForm.Hidden) Apply(border, content, label, badge, decision, room);
        return decision;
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
        foreach (var text in Texts(content))
        {
            text.Margin = default;
            text.RenderTransform = null;
            text.MaxWidth = double.PositiveInfinity;
            text.Width = double.NaN;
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

    private static TopBadgeDecision Decide(Border border, StackPanel content, TextBlock label, double available, bool canSplit, bool canStack)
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
        var compactGap = Math.Min(content.Spacing, TopBadgeFit.CompactIconGap * (content.Spacing > 0 ? 1 : 0));
        var compactPadding = Math.Min(TopBadgeFit.CompactPadding, border.Padding.Left);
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
            var inline = Math.Min(TopBadgeFit.CompactPadding * scale, border.Padding.Left);
            border.Padding = new Thickness(inline, border.Padding.Top, inline, border.Padding.Bottom);
            content.Spacing = Math.Min(content.Spacing, TopBadgeFit.CompactIconGap * scale);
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
                // Stated outright: rounding the narrowed slot would otherwise arrange the words short and cut them.
                var natural = Math.Ceiling(Math.Min(text.DesiredSize.Width, text.MaxWidth));
                text.Width = natural;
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
        var panel = new StackPanel { Spacing = Look(badge).StackGap * Scale(badge), HorizontalAlignment = HorizontalAlignment.Left };
        for (var index = 0; index < lines.Length; index++)
        {
            var text = lines[index];
            var config = badge.Config with { Position = OverlayPosition.TopLeft, ShowIcon = index == 0 ? badge.Config.ShowIcon : false, Image = index == 0 ? badge.Config.Image : null };
            var part = OverlayBadgeRenderer.Build(text, badge.OverlayId, config, badge.Preset, badge.Scale, badge.Style, null,
                index == 0 ? badge.Images : null, () => text, lifetime);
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
        var inline = Math.Min(TopBadgeFit.CompactPadding * scale, look.PaddingInline * scale);
        var chrome = 2 * inline + original.BorderThickness.Left + original.BorderThickness.Right;
        var label = (TextBlock)content.Children[^1];
        var chip = content.Children.OfType<Border>().FirstOrDefault(child => child.Child is TextBlock);
        var picture = content.Children.OfType<Image>().FirstOrDefault();
        var accessibility = App.Services?.GetService<AccessibilityService>();
        var textFactor = accessibility?.TextScaleFactor ?? 1;

        TextBlock Line(string value) => new()
        {
            Text = look.Uppercase ? value.ToUpperInvariant() : value, FontWeight = label.FontWeight, CharacterSpacing = label.CharacterSpacing,
            Foreground = label.Foreground, HorizontalAlignment = HorizontalAlignment.Center, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        void Size(TextBlock line, double ratio)
        {
            var size = look.FontSize * scale * ratio;
            if (accessibility is null || textFactor == 1) line.FontSize = line.LineHeight = size;
            else accessibility.SetLayoutTextSize(line, size, size);
        }

        var score = Line(rating.Score);
        var mark = picture is null ? Line(rating.Mark) : null;
        if (mark is not null && chip?.Child is TextBlock chipText) mark.Foreground = chipText.Foreground;
        Size(score, 1);
        if (mark is not null) Size(mark, 1);
        score.Measure(Unbounded);
        double markWidth;
        if (picture is not null) { picture.Measure(Unbounded); markWidth = picture.DesiredSize.Width; }
        else
        {
            mark!.Measure(Unbounded);
            markWidth = mark.DesiredSize.Width + (chip is null ? 0 : chip.Padding.Left + chip.Padding.Right);
        }
        if (TopBadgeFit.StackedRatingScale(available, chrome, Math.Max(markWidth, score.DesiredSize.Width)) is not { } fit) return null;
        Size(score, fit);
        if (mark is not null) Size(mark, fit);

        var lines = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        if (picture is not null)
            lines.Children.Add(new Image { FlowDirection = FlowDirection.LeftToRight, Source = picture.Source, Height = picture.Height * fit, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center });
        else if (chip is not null)
            lines.Children.Add(new Border { Background = chip.Background, CornerRadius = chip.CornerRadius, HorizontalAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(chip.Padding.Left * fit, chip.Padding.Top * fit, chip.Padding.Right * fit, chip.Padding.Bottom * fit), Child = mark });
        else lines.Children.Add(mark!);
        lines.Children.Add(score);

        _stacked ??= new Border { Tag = badge.OverlayId, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
        _stacked.Background = original.Background;
        _stacked.BorderBrush = original.BorderBrush;
        _stacked.BorderThickness = original.BorderThickness;
        _stacked.CornerRadius = original.CornerRadius;
        _stacked.Padding = new Thickness(inline, look.PaddingBlock * scale, inline, look.PaddingBlock * scale);
        _stacked.Child = lines;
        AutomationProperties.SetName(_stacked, rating.Mark + " " + rating.Score);
        return _stacked;
    }

    private static void Swap(Panel host, int index, FrameworkElement element)
    {
        if (!ReferenceEquals(host.Children[index], element)) host.Children[index] = element;
    }
}
