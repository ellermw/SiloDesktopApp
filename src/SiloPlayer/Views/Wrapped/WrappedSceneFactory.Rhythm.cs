using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Wrapped;
using Windows.System;
using static SiloPlayer.Views.WrappedStory.WrappedUi;

namespace SiloPlayer.Views.WrappedStory;

// The twelve months (official WrappedHighlights.tsx, Rhythm): where they have titles, a bar chooses the month shown above them.
internal sealed partial class WrappedSceneFactory
{
    private FrameworkElement Rhythm(WrappedRhythmBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.Heading, max: 19 * m.Heading));
        var chosen = body.Interactive ? Math.Clamp(memory.Month ?? body.Peak, 0, body.Months.Count - 1) : body.Peak;
        // Every month stands ready in the same place, so choosing another one moves nothing.
        var months = new List<FrameworkElement>();
        if (body.Interactive)
        {
            var margin = Narrow ? 1.25 * Rem : m.Clamp(.5, 2.4 * m.Tall, 1.7);
            var pages = new Grid { Margin = new(0, margin, 0, margin), MinHeight = m.Clamp(6, 21 * m.Tall, 16) };
            foreach (var month in body.Months)
            {
                var page = MonthPage(month);
                months.Add(page);
                pages.Children.Add(page);
            }
            stack.Children.Add(pages);
        }

        var chart = new Grid
        {
            ColumnSpacing = m.Clamp(.25, m.Unit, 1.2), Height = body.Interactive ? m.Clamp(5.5, 20 * m.Tall, 18) : m.Clamp(9, 32 * m.Tall, 25),
            Margin = body.Interactive ? new(0, m.Clamp(.5, 2 * m.Tall, 1.5), 0, m.Clamp(.5, 2 * m.Tall, 1.5)) : new(0, 2.25 * Rem, 0, 2.25 * Rem),
        };
        AutomationProperties.SetName(chart, body.Heading);
        var plain = Solid(Mix(BlueText, .72, Navy));
        var bars = new List<(Rectangle Bar, TextBlock Letter, Button? Button)>();
        void Choose(int index)
        {
            for (var at = 0; at < bars.Count; at++)
            {
                var (bar, letter, button) = bars[at];
                var picked = at == index;
                bar.Fill = picked ? Ink : plain;
                letter.TextDecorations = picked && button != null ? Windows.UI.Text.TextDecorations.Underline : Windows.UI.Text.TextDecorations.None;
                if (button != null) AutomationProperties.SetItemStatus(button, picked ? body.Months[at].Total : "");
                if (at >= months.Count) continue;
                months[at].Opacity = picked ? 1 : 0;
                AutomationProperties.SetAccessibilityView(months[at], picked ? AccessibilityView.Content : AccessibilityView.Raw);
            }
            chosen = index;
            if (!body.Interactive) return;
            memory.Month = index;
            ShowStill?.Invoke(body.Months[index].Winner?.BackdropUrl);
        }
        for (var index = 0; index < body.Months.Count; index++)
        {
            var month = body.Months[index];
            chart.ColumnDefinitions.Add(new() { Width = Star });
            var grow = new ScaleTransform();
            var bar = new Rectangle { RenderTransformOrigin = new(.5, 1), RenderTransform = grow, RadiusX = .3 * Rem, RadiusY = .3 * Rem, MinHeight = 3 };
            // The foot of the bar is square: its lower corners lie outside the column.
            var column = new Grid();
            column.RowDefinitions.Add(new() { Height = new(Math.Max(0, 1 - month.Share), GridUnitType.Star) });
            column.RowDefinitions.Add(new() { Height = new(Math.Max(.0001, month.Share), GridUnitType.Star), MinHeight = 3 });
            var foot = new Grid { Children = { bar } };
            bar.Margin = new(0, 0, 0, -.3 * Rem);
            foot.SizeChanged += (_, args) => foot.Clip = new() { Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height) };
            Grid.SetRow(foot, 1);
            column.Children.Add(foot);
            if (enter) WrappedMotion.Run(foot, WrappedMotion.Glacial, WrappedMotion.Out, 0, new WrappedMotion.Track(grow, "ScaleY", .02, 1, value => grow.ScaleY = value));
            var letter = Hidden(Text(month.Letter, Rem, 700));
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            letter.TextWrapping = TextWrapping.NoWrap;
            var cell = new Grid { RowSpacing = (Narrow ? .35 : .6) * Rem };
            cell.RowDefinitions.Add(new() { Height = Star });
            cell.RowDefinitions.Add(new() { Height = GridLength.Auto });
            cell.Children.Add(column);
            Grid.SetRow(letter, 1);
            cell.Children.Add(letter);
            Button? button = null;
            FrameworkElement shown = cell;
            if (body.Interactive && month.Seconds > 0)
            {
                button = new Button
                {
                    Content = cell, Padding = new(0), MinWidth = 0, MinHeight = 0, BorderThickness = new(0), CornerRadius = new(.35 * Rem), UseSystemFocusVisuals = true,
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                };
                FocusRing(button);
                var clear = Solid(Microsoft.UI.Colors.Transparent);
                Dress(button, "Button", clear, Theme("SurfaceHoverBrush"), Ink, clear);
                var at = index;
                button.Click += (_, _) => Choose(at);
                button.PointerEntered += (_, _) => bar.Fill = Ink;
                button.PointerExited += (_, _) => bar.Fill = chosen == at ? Ink : plain;
                shown = button;
            }
            else cell.Background = Solid(Microsoft.UI.Colors.Transparent);
            AutomationProperties.SetName(shown, month.Label);
            ToolTipService.SetToolTip(shown, month.Label);
            bars.Add((bar, letter, button));
            chart.Children.Add(At(shown, index));
        }
        Choose(chosen);
        if (body.Interactive) chart.KeyDown += (_, args) => MoveMonth(args, bars.Select(bar => bar.Button).OfType<Button>().ToList(), button => Choose(bars.FindIndex(bar => bar.Button == button)));
        stack.Children.Add(chart);
        for (var index = 0; index < body.Lines.Count; index++)
        {
            var line = Paragraph(body.Lines[index], brush: index == 0 ? Solid(BlueText) : null);
            line.Margin = new(0, index == 0 ? 0 : .4 * Rem, 0, 0);
            stack.Children.Add(line);
        }
        return stack;
    }

    /// <summary>Left, Right, Home and End go through the months that can be chosen, and the scene stays.</summary>
    private static void MoveMonth(KeyRoutedEventArgs args, List<Button> buttons, Action<Button> choose)
    {
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End) || WrappedStoryView.Modified()) return;
        var current = buttons.FindIndex(button => button.FocusState != FocusState.Unfocused);
        if (current < 0) return;
        args.Handled = true;
        var next = args.Key switch
        {
            VirtualKey.Home => 0,
            VirtualKey.End => buttons.Count - 1,
            var key => current + ((key == VirtualKey.Right) != AppStrings.IsRightToLeft ? 1 : -1),
        };
        if (next < 0 || next >= buttons.Count) return;
        buttons[next].Focus(FocusState.Keyboard);
        choose(buttons[next]);
    }

    private FrameworkElement MonthPage(WrappedMonth month)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var small = Narrow ? .95 * Rem : m.Clamp(1, 1.6 * m.Unit, 1.65);
        words.Children.Add(Paragraph(month.Total, small));
        if (month.Winner is not { } winner) return words;
        var size = (Narrow ? m.Clamp(1.45, 6.5 * m.Unit, 2.65) : m.Clamp(2, 4.5 * m.Unit, 5.4)) * WrappedMetrics.Fit(winner.Title);
        var name = Balanced(Name(winner.Title, winner.Year, size, Narrow ? .8 * Rem : Math.Max(.4 * size, Rem), 1.04, Tight));
        name.Margin = new(0, .12 * size, 0, .12 * size);
        words.Children.Add(name);
        if (month.Spent != null) words.Children.Add(Paragraph(month.Spent, small));
        var page = Columns(Narrow ? Rem : m.Clamp(1.3, 3 * m.Unit, 3.5), GridLength.Auto, Star);
        page.Children.Add(Turned(Poster(winner, Narrow ? .24 * m.Frame : m.Clamp(5, 14.65 * m.Tall, 10.65)), -4));
        page.Children.Add(At(words, 1));
        return page;
    }
}
