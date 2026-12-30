using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Wrapped;
using Windows.System;
using static SiloPlayer.Views.WrappedStory.WrappedUi;

using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>What the story keeps for a scene while it is open: a resize or another language draws it again as it was.</summary>
internal sealed class WrappedSceneMemory
{
    internal int? Month { get; set; }
}

/// <summary>Draws one scene for a window's size, by the official layouts and sizes (<c>wrapped.css</c> and the scenes' own sheets).</summary>
internal sealed partial class WrappedSceneFactory(WrappedMetrics m, WrappedArtwork artwork, bool enter, WrappedSceneMemory memory)
{
    private const double Tight = -.055;
    private double Rem => m.Rem;
    private bool Narrow => m.Narrow;

    /// <summary>The scene names another still, for the month that was chosen.</summary>
    internal Action<string?>? ShowStill { get; init; }
    /// <summary>The finale's picture and what can be done with it.</summary>
    internal Func<WrappedCard, WrappedMetrics, FrameworkElement>? Finale { get; init; }

    /// <summary>What stands in the scene, across the frame.</summary>
    internal FrameworkElement Build(WrappedScene scene, bool still) => scene.Body switch
    {
        WrappedTimeBody body => Time(body, still),
        WrappedOriginsBody body => Origins(body),
        WrappedFeatureBody body => scene.Id switch { "rewatch" => Rewatch(body), "episodeRun" => EpisodeRun(body), "latestTitle" => Latest(body), _ => First(body) },
        WrappedPairBody body => Pair(body),
        WrappedRankingBody body => scene.Id == "topMovies" ? Podium(body) : Ranking(body),
        WrappedActorBody body => Actor(body),
        WrappedStreakBody body => Streak(body),
        WrappedRhythmBody body => Rhythm(body),
        WrappedHabitsBody body => Habits(body),
        WrappedStyleBody body => Style(body),
        WrappedAudienceBody body => Audience(body),
        WrappedStatementBody body => Statement(body),
        WrappedFinaleBody body => Finale?.Invoke(body.Card, m) ?? new Grid(),
        _ => Heading(scene.Body.Heading, m.Heading),
    };

    /// <summary>The art that stands in where a scene has no still.</summary>
    internal void Draw(WrappedScene scene, Canvas canvas, double width, double height)
    {
        canvas.Children.Clear();
        switch (scene.Body)
        {
            case WrappedTimeBody when !Narrow:
            {
                var size = Math.Min(50 * m.Unit, 76 * m.Tall);
                canvas.Children.Add(Place(new WrappedReel(size, -18, enter), width + 6 * m.Unit - size, (height - size) / 2));
                break;
            }
            case WrappedOriginsBody:
            {
                var size = Narrow ? 44 * m.Unit : Math.Min(50 * m.Unit, 72 * m.Tall);
                canvas.Children.Add(Place(Sun(size), width + (Narrow ? 24 : 4) * m.Unit - size, height / 2 - size * (Narrow ? .5 : .48)));
                break;
            }
            case WrappedActorBody { PhotoUrl: null }:
            {
                var (left, wide) = (-.2 * m.Width, width + .4 * m.Width);
                var (top, tall) = (-m.Height, height + 2 * m.Height);
                canvas.Children.Add(Beam(left + .61 * wide, top + .17 * tall, 146.1, 180, .10));
                canvas.Children.Add(Beam(left + .86 * wide, top + .17 * tall, 185.1, 212, .09));
                break;
            }
        }
    }

    // ----- Text ----------------------------------------------------------------------------------------------------------

    private FrameworkElement Heading(string text, double size, bool centered = false, double max = double.PositiveInfinity)
    {
        var block = Text(text, size, 650, line: 1.12, spacing: -.025);
        AutomationProperties.SetHeadingLevel(block, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return Balanced(block, centered, max);
    }

    private static BalancedText Balanced(TextBlock block, bool centered = false, double max = double.PositiveInfinity)
    {
        if (centered) block.TextAlignment = TextAlignment.Center;
        return new(block, max) { HorizontalAlignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left };
    }

    private TextBlock Paragraph(string text, double? size = null, Brush? brush = null, int weight = 550)
        => Text(text, size ?? m.Paragraph, weight, brush ?? Soft, spacing: -.025);

    private FrameworkElement Note(string text, double top)
        => new BalancedText(Text(text, m.Note, 400, Quiet, line: 1.5), 44 * Ch * m.Note, pretty: true) { HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, top, 0, 0) };

    /// <summary>The large name of a scene; the title's year goes below it.</summary>
    private StackPanel Stat(string text, double size, int? year = null, bool centered = false, double margin = .25)
    {
        var stack = new StackPanel { Margin = new(0, size * margin, 0, size * margin), HorizontalAlignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left };
        stack.Children.Add(Balanced(Text(text, size, 800, line: 1.04, spacing: Tight), centered));
        if (year is > 0)
        {
            var release = Text(WrappedFormat.Number(year.Value), m.Clamp(1, 1.9 * m.Unit, 2), 600, Quiet, line: 1.2, spacing: -.02);
            release.Margin = new(0, .5 * Rem, 0, 0);
            if (centered) release.TextAlignment = TextAlignment.Center;
            stack.Children.Add(release);
        }
        return stack;
    }

    private WrappedPoster Poster(WrappedTitle title, double width, double radius = 8, bool outlined = false) => new(artwork.Get(title.PosterUrl, width), width, enter, radius, outlined);
    /// <summary>A poster only where there is one to show.</summary>
    private WrappedPoster? PosterIfAny(string? url, double width, double radius = 8) => artwork.Get(url, width) is { } picture ? new(picture, width, enter, radius) : null;

    private static T Turned<T>(T element, double degrees, double y = .5) where T : UIElement
    {
        element.RenderTransformOrigin = new(.5, y);
        element.RenderTransform = new RotateTransform { Angle = degrees };
        return element;
    }

    private static Grid Columns(double gap, params GridLength[] widths)
    {
        var grid = new Grid { ColumnSpacing = gap };
        foreach (var width in widths) grid.ColumnDefinitions.Add(new() { Width = width });
        return grid;
    }

    private static T At<T>(T element, int column) where T : FrameworkElement
    {
        Grid.SetColumn(element, column);
        return element;
    }

    private static readonly GridLength Star = new(1, GridUnitType.Star);

    // ----- The scenes ----------------------------------------------------------------------------------------------------

    private FrameworkElement Time(WrappedTimeBody body, bool still)
    {
        var lead = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
        if (Narrow && !still)
        {
            var size = Math.Min(62 * m.Unit, 26 * m.Tall);
            lead.Children.Add(new Grid { Width = m.Frame, Height = size, Margin = new(0, -Rem, 0, 1.5 * Rem), Children = { new WrappedReel(size, -18, enter) { HorizontalAlignment = HorizontalAlignment.Center } } });
        }
        if (!Narrow) lead.MaxWidth = .57 * m.Frame;
        lead.Children.Add(Heading(body.Heading, m.Clamp(1.6, 3.3 * m.Unit, 3.6), max: 19 * m.Clamp(1.6, 3.3 * m.Unit, 3.6)));
        if (body.Runtime == null) return lead;
        var runtime = Text(body.Runtime, m.Runtime, 800, line: 1.07, spacing: Tight);
        runtime.Margin = new(0, .1 * m.Runtime, 0, .2 * m.Runtime);
        lead.Children.Add(runtime);
        if (body.Line != null) lead.Children.Add(Paragraph(body.Line));
        for (var index = 0; index < body.Notes.Count; index++) lead.Children.Add(Note(body.Notes[index], (index == 0 ? 1.15 : .3) * Rem));
        return lead;
    }

    private FrameworkElement Origins(WrappedOriginsBody body)
    {
        var share = Narrow ? .77 : .5;
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.Heading, max: (Narrow ? .77 : .54) * m.Frame));
        var events = new StackPanel { MaxWidth = share * m.Frame, HorizontalAlignment = HorizontalAlignment.Left, Spacing = m.Clamp(.5, 2.4 * m.Tall, 1.5) };
        var inset = m.Clamp(1.5, 3 * m.Unit, 3);
        var size = m.Clamp(.95, 1.35 * m.Unit, 1.5);
        foreach (var item in body.Events)
        {
            var row = new Grid();
            var dot = Hidden(new Ellipse { Width = .96 * Rem, Height = .96 * Rem, Fill = Solid(Orange), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new(-.48 * Rem - 1, .23 * Rem, 0, 0) });
            var words = new StackPanel { Margin = new(inset, 0, 0, 0) };
            words.Children.Add(Text(item.Label, size, 650));
            words.Children.Add(Text(item.Date, m.Clamp(1.25, 3.7 * m.Unit, 4.8), 800, spacing: -.05));
            if (!string.IsNullOrEmpty(item.Title)) words.Children.Add(Text(item.Title, size, 650, Soft, lines: Narrow ? 2 : 1));
            row.Children.Add(words);
            row.Children.Add(dot);
            events.Children.Add(row);
        }
        stack.Children.Add(new Border { Child = events, BorderBrush = Solid(Hairline), BorderThickness = new(2, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Margin = new(1, m.Clamp(.75, 3 * m.Tall, 2), 0, 0) });
        return stack;
    }

    private double FeatureStat(string title) => (Narrow ? m.Clamp(2, 10 * m.Unit, 4) : m.Stat) * WrappedMetrics.Fit(title);

    private FrameworkElement First(WrappedFeatureBody body)
    {
        var column = Narrow ? m.Frame : .35 * m.Frame;
        var width = Narrow ? Math.Min(40 * m.Unit, 19 * m.Tall) : Math.Min(.9 * column, 34 * m.Tall);
        var art = Artwork(width);
        // Three ribbons run in from the edge behind the poster, fading out as they leave it.
        var (left, reach) = (-.5 * m.Width, .5 * m.Width + .88 * width);
        var ribbons = new Canvas { Width = reach, Height = 1.2 * width, RenderTransformOrigin = new(.5, .5), RenderTransform = new SkewTransform { AngleY = -8 } };
        foreach (var (from, to, color) in new[] { (0d, .31, Blue), (.34, .65, Red), (.68, 1d, Orange) })
            ribbons.Children.Add(Place(Box(reach, (to - from) * 1.2 * width, Gradient(new(0, 0), new(1, 0), (.56, Fade(color, 0)), (1, color))), 0, from * 1.2 * width));
        Back(art).Children.Add(Place(ribbons, left, .15 * width));
        art.Children.Add(Turned(Poster(body.Item, width, outlined: true), -7));
        return Feature(body, art, column, width, pill: false, first: true);
    }

    private FrameworkElement Rewatch(WrappedFeatureBody body)
    {
        var column = Narrow ? m.Frame : .38 * m.Frame;
        var width = Narrow ? Math.Min(40 * m.Unit, 19 * m.Tall) : Math.Min(.75 * column, 32 * m.Tall);
        var art = Artwork(width);
        foreach (var (color, angle) in new[] { (Blue, -25d), (Red, -13d) })
            art.Children.Add(Turned(new Border { Width = width, Height = 1.5 * width, CornerRadius = new(8), Background = Solid(color) }, angle, .9));
        art.Children.Add(Poster(body.Item, width));
        return Feature(body, Turned(art, 9), column, width, pill: true, first: false);
    }

    private FrameworkElement Feature(WrappedFeatureBody body, Grid art, double column, double width, bool pill, bool first)
    {
        var words = new List<UIElement> { Heading(body.Heading, m.SmallHeading), Stat(body.Item.Title, FeatureStat(body.Item.Title), body.Item.Year) };
        foreach (var line in body.Lines)
        {
            var text = Paragraph(line, brush: pill ? Ink : null);
            words.Add(pill ? new Border { Child = text, Padding = new(.95 * m.Paragraph, .5 * m.Paragraph, .95 * m.Paragraph, .5 * m.Paragraph), Background = Solid(Hairline), CornerRadius = new(m.Paragraph * 1.2), HorizontalAlignment = HorizontalAlignment.Left } : text);
        }
        if (Narrow)
        {
            var stack = new StackPanel();
            art.HorizontalAlignment = HorizontalAlignment.Center;
            art.Margin = new(0, 0, 0, 1.6 * Rem);
            stack.Children.Add(art);
            foreach (var word in words) stack.Children.Add(word);
            return stack;
        }
        var rows = new SpreadRows { Reach = 1.5 * width, VerticalAlignment = VerticalAlignment.Center };
        foreach (var word in words) rows.Children.Add(word);
        art.HorizontalAlignment = HorizontalAlignment.Center;
        var grid = first ? Columns(.08 * m.Frame, new(column), Star) : Columns(.08 * m.Frame, Star, new(column));
        grid.Children.Add(At(art, first ? 0 : 1));
        grid.Children.Add(At(rows, first ? 1 : 0));
        return grid;
    }

    /// <summary>A poster's place, with room behind it for what its scene draws there.</summary>
    private static Grid Artwork(double width)
    {
        var art = Hidden(new Grid { Width = width, Height = 1.5 * width, VerticalAlignment = VerticalAlignment.Center });
        art.Children.Add(new Canvas());
        return art;
    }

    private static Canvas Back(Grid art) => (Canvas)art.Children[0];

    private FrameworkElement EpisodeRun(WrappedFeatureBody body)
    {
        var stack = new StackPanel { Spacing = m.Clamp(.6, 1.7 * m.Tall, 1.5) };
        stack.Children.Add(Heading(body.Heading, m.SmallHeading, centered: true));
        var width = Math.Min(28 * m.Unit, 17 * m.Tall);
        var art = Artwork(width);
        art.HorizontalAlignment = HorizontalAlignment.Center;
        art.Margin = new(0, m.Tall, 0, m.Tall);
        // The strip of film the poster lies on, from edge to edge.
        var tall = .66 * 1.5 * width;
        var edge = Math.Max(3, Math.Min(m.Tall, 10));
        var film = new Canvas { Width = m.Width, Height = tall, RenderTransformOrigin = new(.5, .5), RenderTransform = new SkewTransform { AngleY = -3 } };
        var line = Solid(Hairline);
        foreach (var y in new[] { edge / 2, tall - edge / 2 })
            film.Children.Add(new Line { X1 = 0, X2 = m.Width, Y1 = y, Y2 = y, Stroke = line, StrokeThickness = edge, StrokeDashArray = [2, 1] });
        var (frame, step) = (13 * m.Tall, 14.5 * m.Tall);
        for (var x = 0d; x < m.Width; x += step)
            film.Children.Add(Place(Box(Math.Min(frame, m.Width - x), Math.Max(0, tall - 2 * edge - 2 * m.Tall), line), x, edge + m.Tall));
        Back(art).Children.Add(Place(film, (width - m.Width) / 2, .17 * 1.5 * width));
        art.Children.Add(Poster(body.Item, width));
        stack.Children.Add(art);
        var big = m.Clamp(2.4, Math.Min(10 * m.Unit, 10 * m.Tall), 9);
        if (body.Lines.Count > 0) stack.Children.Add(Balanced(Text(body.Lines[0], big, 800, Solid(BlueText), line: 1.05, spacing: -.05), centered: true));
        stack.Children.Add(Stat(body.Item.Title, m.Clamp(1.35, 2.75 * m.Unit, 3) * WrappedMetrics.Fit(body.Item.Title), body.Item.Year, centered: true, margin: 0));
        foreach (var more in body.Lines.Skip(1)) stack.Children.Add(Centered(Paragraph(more)));
        return stack;
    }

    private static TextBlock Centered(TextBlock text)
    {
        text.TextAlignment = TextAlignment.Center;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        return text;
    }

    private FrameworkElement Latest(WrappedFeatureBody body)
    {
        var stack = new StackPanel { Spacing = m.Clamp(.6, 1.7 * m.Tall, 1.5) };
        var width = Math.Min(36 * m.Unit, 20 * m.Tall);
        var art = Artwork(width);
        art.HorizontalAlignment = HorizontalAlignment.Center;
        art.Margin = new(0, 0, 0, 2 * m.Tall);
        var (rx, ry) = (1.1 * width, .56 * 1.5 * width);
        var rings = new Canvas { Width = 2 * rx, Height = 2 * ry, RenderTransformOrigin = new(.5, .5), RenderTransform = new RotateTransform { Angle = -20 } };
        var line = Solid(Hairline);
        for (var share = .08; share <= 1; share += .08)
            rings.Children.Add(Place(new Ellipse { Width = 2 * rx * share, Height = 2 * ry * share, Stroke = line, StrokeThickness = Math.Max(1, .006 * rx) }, rx * (1 - share), ry * (1 - share)));
        Back(art).Children.Add(Place(rings, width / 2 - rx, .75 * width - ry));
        art.Children.Add(Turned(Poster(body.Item, width), -4));
        stack.Children.Add(art);
        stack.Children.Add(Heading(body.Heading, m.SmallHeading, centered: true));
        var size = (Narrow ? m.Clamp(2, 10 * m.Unit, 4) : m.Clamp(2, Math.Min(6.5 * m.Unit, 8 * m.Tall), 7)) * WrappedMetrics.Fit(body.Item.Title);
        stack.Children.Add(Stat(body.Item.Title, size, body.Item.Year, centered: true, margin: 0));
        foreach (var more in body.Lines) stack.Children.Add(Centered(Paragraph(more)));
        return stack;
    }

    private FrameworkElement Pair(WrappedPairBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.Clamp(1.6, 3.8 * m.Unit, 4.5), max: 19 * m.Clamp(1.6, 3.8 * m.Unit, 4.5)));
        Panel pair = Narrow ? new StackPanel { Spacing = Rem } : new SiloPlayer.Controls.WrapPanel { HorizontalSpacing = Rem, VerticalSpacing = Rem };
        pair.Margin = new(0, m.Clamp(.75, 4 * m.Tall, 4), 0, m.Clamp(.75, 4 * m.Tall, 4));
        var size = m.Clamp(1.85, 4.3 * m.Unit, 5);
        for (var index = 0; index < body.Tickets.Count; index++)
        {
            var (ticket, light) = (body.Tickets[index], index > 0);
            var column = new StackPanel { HorizontalAlignment = Narrow && light ? HorizontalAlignment.Right : HorizontalAlignment.Left, MaxWidth = m.Frame };
            var label = Text(ticket.Text, size, 800, light ? Solid(Night) : Solid(Microsoft.UI.Colors.White), spacing: -.05);
            column.Children.Add(new TicketShape(new Border { Padding = new(.9 * size, .75 * size, .9 * size, .75 * size), Child = label }, light ? Ink : Solid(Blue), .235 * size, .75 * Rem));
            if (!string.IsNullOrWhiteSpace(ticket.Item?.PosterUrl))
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = .75 * Rem, Margin = new(0, Rem, 0, 0) };
                if (PosterIfAny(ticket.Item.PosterUrl, Math.Max(3 * Rem, Math.Min(6.5 * m.Unit, 11 * m.Tall))) is { } poster) row.Children.Add(poster);
                var name = Text(ticket.Item.Title, Rem, 650);
                name.MaxWidth = 14 * Ch * Rem;
                name.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(name);
                column.Children.Add(row);
            }
            pair.Children.Add(column);
        }
        stack.Children.Add(pair);
        if (body.Note != null) stack.Children.Add(Note(body.Note, 1.15 * Rem));
        return stack;
    }

    private FrameworkElement Ranking(WrappedRankingBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.SmallHeading));
        var list = new StackPanel { Spacing = Narrow ? 1.35 * Rem : m.Clamp(1, 3.2 * m.Tall, 3), Margin = new(0, Narrow ? 1.5 * Rem : m.Clamp(1.5, 5 * m.Tall, 3.5), 0, 0) };
        var gap = m.Clamp(.8, 2.6 * m.Unit, 3);
        var (name, detail) = (m.Clamp(1.25, Math.Min(3.3 * m.Unit, 5 * m.Tall), 4.5), m.Clamp(.95, 1.5 * m.Unit, 1.6));
        foreach (var item in body.Items)
        {
            var row = Columns(gap, GridLength.Auto, Star);
            var place = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap, VerticalAlignment = VerticalAlignment.Center };
            var number = Hidden(Text(item.Rank, m.Clamp(2.5, 6 * m.Unit, 7), 800, line: 1));
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(number, FontNumeralAlignment.Tabular);
            number.VerticalAlignment = VerticalAlignment.Center;
            place.Children.Add(number);
            if (PosterIfAny(item.Item.PosterUrl, Math.Min(14 * m.Unit, 9.5 * m.Tall), 5) is { } poster) place.Children.Add(poster);
            row.Children.Add(place);

            var words = new Grid { RowSpacing = .4 * Rem, VerticalAlignment = VerticalAlignment.Center };
            words.RowDefinitions.Add(new() { Height = GridLength.Auto });
            words.RowDefinitions.Add(new() { Height = GridLength.Auto });
            words.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var title = Name(item.Item.Title, item.Item.Year, name, Math.Max(.55 * name, .88 * Rem), 1.15, -.035, Narrow ? 4 : 2);
            var time = Text(item.Detail, detail, 550, Solid(BlueText), line: 1.15, spacing: -.025);
            if (Narrow) { Grid.SetRow(time, 1); words.Children.Add(title); words.Children.Add(time); }
            else
            {
                // On one line with the name's own first line.
                var line = Columns(Rem, Star, GridLength.Auto);
                time.TextWrapping = TextWrapping.NoWrap;
                time.Margin = new(0, .983 * (name - detail), 0, 0);
                time.VerticalAlignment = VerticalAlignment.Top;
                line.Children.Add(title);
                line.Children.Add(At(time, 1));
                words.Children.Add(line);
            }
            if (item.Share is { } share)
            {
                var tall = Narrow ? .3 * Rem : m.Clamp(.35, 1.5 * m.Tall, 1);
                var track = Columns(0, new(Math.Max(share, .0001), GridUnitType.Star), new(Math.Max(0, 1 - share), GridUnitType.Star));
                track.Children.Add(new Border { Height = tall, CornerRadius = new(tall / 2), Background = Gradient(new(0, 0), new(1, 0), (0, Blue), (1, BlueText)) });
                track.Margin = new(0, .25 * Rem, 0, 0);
                Grid.SetRow(Hidden(track), 2);
                words.Children.Add(track);
            }
            row.Children.Add(At(words, 1));
            list.Children.Add(row);
        }
        stack.Children.Add(list);
        return stack;
    }

    private FrameworkElement Podium(WrappedRankingBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.SmallHeading, centered: true));
        var width = Math.Min(21 * m.Unit, 22 * m.Tall);
        var pictures = body.Items.Select(item => artwork.Get(item.Item.PosterUrl, width)).ToList();
        var any = pictures.Any(picture => picture != null);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 * m.Unit, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, Narrow ? 1.5 * Rem : m.Clamp(1.5, 5 * m.Tall, 3.5), 0, 0) };
        var (name, detail) = (m.Clamp(.94, 2.4 * m.Unit, 3), m.Clamp(.95, 1.5 * m.Unit, 1.6));
        for (var index = 0; index < body.Items.Count; index++)
        {
            var item = body.Items[index];
            var column = new StackPanel { Width = .3 * m.Frame, Spacing = m.Clamp(.75, 2.5 * m.Tall, 1.5) };
            var place = Hidden(new Grid { HorizontalAlignment = HorizontalAlignment.Center });
            if (any) (place.Width, place.Height) = (width, 1.5 * width);
            if (pictures[index] is { } picture)
            {
                place.Children.Add(new WrappedPoster(picture, width, enter));
                var size = Math.Min(9 * m.Unit, 12 * m.Tall);
                var number = Outlined(item.Rank, size);
                number.HorizontalAlignment = HorizontalAlignment.Left;
                number.VerticalAlignment = VerticalAlignment.Bottom;
                number.Margin = new(-.27 * size, 0, 0, -.1 * size);
                place.Children.Add(number);
            }
            else
            {
                var number = Text(item.Rank, Math.Min(12 * m.Unit, 15 * m.Tall), 800, line: 1);
                number.HorizontalAlignment = HorizontalAlignment.Center;
                number.VerticalAlignment = VerticalAlignment.Center;
                place.Children.Add(number);
            }
            column.Children.Add(place);
            var words = new StackPanel();
            if (Narrow)
            {
                words.Children.Add(Balanced(Text(item.Item.Title, name, 800, line: 1.15, spacing: -.035, lines: 4), centered: true));
                if (item.Item.Year is > 0 and var year)
                {
                    var release = Centered(Text(WrappedFormat.Number(year), Math.Max(.55 * name, .88 * Rem), 600, Quiet, line: 1.15, spacing: -.02));
                    release.Margin = new(0, .35 * .88 * Rem, 0, 0);
                    words.Children.Add(release);
                }
            }
            else words.Children.Add(Balanced(Name(item.Item.Title, item.Item.Year, name, Math.Max(.55 * name, .88 * Rem), 1.15, -.035, 2), centered: true));
            var time = Centered(Text(item.Detail, detail, 550, Solid(BlueText), line: 1.15, spacing: -.025));
            time.Margin = new(0, .5 * Rem, 0, 0);
            words.Children.Add(time);
            if (!any && item.Share is { } share)
            {
                var tall = Narrow ? .3 * Rem : m.Clamp(.35, 1.5 * m.Tall, 1);
                words.Children.Add(Hidden(new Border { Width = share * .3 * m.Frame, Height = tall, CornerRadius = new(tall / 2), Background = Gradient(new(0, 0), new(1, 0), (0, Blue), (1, BlueText)), Margin = new(0, Rem, 0, 0), HorizontalAlignment = HorizontalAlignment.Center }));
            }
            column.Children.Add(words);
            row.Children.Add(column);
        }
        stack.Children.Add(row);
        return stack;
    }

    /// <summary>A number with a dark edge, so it stays readable over any poster.</summary>
    private static Grid Outlined(string text, double size)
    {
        var grid = new Grid();
        var (edge, night) = (.04 * size, Solid(Night));
        for (var step = 0; step < 16; step++)
        {
            var (sin, cos) = Math.SinCos(step * Math.PI / 8);
            var copy = Text(text, size, 800, night, line: 1);
            copy.RenderTransform = new TranslateTransform { X = edge * cos, Y = edge * sin };
            grid.Children.Add(copy);
        }
        grid.Children.Add(Text(text, size, 800, line: 1));
        return grid;
    }

    private FrameworkElement Actor(WrappedActorBody body)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(Heading(body.Heading, m.SmallHeading));
        words.Children.Add(Stat(body.Name, m.Clamp(2.35, 6 * m.Unit, 7) * WrappedMetrics.Fit(body.Name)));
        words.Children.Add(Paragraph(body.Line));
        if (body.Works.Count > 0)
        {
            var width = Narrow ? Math.Min(20 * m.Unit, 10 * m.Tall) : Math.Max(4 * Rem, Math.Min(8 * m.Unit, 13 * m.Tall));
            var works = new StackPanel { Orientation = Orientation.Horizontal, Spacing = Narrow ? .75 * Rem : m.Clamp(.75, 1.6 * m.Unit, 2), Margin = new(0, (Narrow ? 1 : 1.5) * Rem, 0, 0) };
            if (Narrow) width = Math.Min(width, (m.Frame - .75 * Rem * (body.Works.Count - 1)) / body.Works.Count);
            foreach (var work in body.Works)
            {
                var item = new StackPanel { Width = width };
                if (PosterIfAny(work.PosterUrl, width) is { } poster) item.Children.Add(poster);
                var name = Text(work.Title, m.Clamp(.75, .95 * m.Unit, 1.1), 650, line: 1.25);
                name.Margin = new(0, .5 * Rem, 0, 0);
                item.Children.Add(name);
                works.Children.Add(item);
            }
            words.Children.Add(works);
        }
        if (body.PhotoUrl == null || PosterIfAny(body.PhotoUrl, Narrow ? Math.Min(42 * m.Unit, 24 * m.Tall) : Math.Min(26 * m.Unit, 40 * m.Tall)) is not { } photo) return words;
        if (Narrow) return new StackPanel { Spacing = 1.25 * Rem, Children = { photo, words } };
        var grid = Columns(m.Clamp(1.5, 5 * m.Unit, 6), GridLength.Auto, Star);
        grid.Children.Add(photo);
        grid.Children.Add(At(words, 1));
        return grid;
    }

    private FrameworkElement Streak(WrappedStreakBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.SmallHeading));
        stack.Children.Add(Stat(body.Stat, m.Stat));
        if (body.Range != null) stack.Children.Add(Paragraph(body.Range));
        var gap = m.Clamp(.25, .85 * m.Unit, 1.2);
        var width = Math.Min(8 * Rem, (m.Frame - gap * (body.Cells - 1)) / Math.Max(1, body.Cells));
        var (tall, edge) = (width / 1.4, Math.Max(3, Math.Min(.65 * m.Unit, 10)));
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap };
        for (var cell = 0; cell < body.Cells; cell++)
        {
            var frame = new Canvas { Width = width, Height = tall };
            foreach (var y in new[] { edge / 2, tall - edge / 2 })
                frame.Children.Add(new Line { X1 = 0, X2 = width, Y1 = y, Y2 = y, Stroke = Solid(BlueText), StrokeThickness = edge, StrokeDashArray = [2, 1] });
            frame.Children.Add(Place(Box(width, Math.Max(0, tall - 4 * edge), Solid(cell % 2 == 1 ? Blue : Hairline)), 0, 2 * edge));
            strip.Children.Add(frame);
        }
        var slide = new TranslateTransform();
        strip.RenderTransform = slide;
        var margin = m.Clamp(1, 4 * m.Tall, 3);
        var host = Hidden(Turned(new Grid { Children = { strip }, Width = m.Frame, Margin = new(0, margin, 0, margin) }, -2));
        if (enter) WrappedMotion.Run(host, WrappedMotion.Glacial, WrappedMotion.Out, 0, WrappedMotion.Opacity(strip), new WrappedMotion.Track(slide, "X", .1 * m.Frame, 0, value => slide.X = value));
        stack.Children.Add(host);
        foreach (var line in body.Lines) stack.Children.Add(Paragraph(line));
        return stack;
    }

    private FrameworkElement Habits(WrappedHabitsBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.Clamp(1.5, 3.4 * m.Unit, 4)));
        var gap = Narrow ? .6 * Rem : m.Clamp(.75, 1.4 * m.Unit, 1.5);
        var cards = Narrow ? Columns(gap, Star) : Columns(gap, Star, Star);
        cards.RowSpacing = gap;
        cards.Margin = new(0, Narrow ? Rem : m.Clamp(1.25, 4 * m.Tall, 3), 0, 0);
        for (var index = 0; index < body.Habits.Count; index++)
        {
            var habit = body.Habits[index];
            var (row, column) = Narrow ? (index, 0) : (index / 2, index % 2);
            if (row >= cards.RowDefinitions.Count) cards.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var inside = Columns(m.Clamp(1, 1.8 * m.Unit, 2), GridLength.Auto, Star);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(Text(habit.Label, m.Clamp(.85, m.Unit, 1.15), 700, Solid(BlueText)));
            if (habit.Figure != null) words.Children.Add(Hidden(Text(habit.Figure, Narrow ? 1.6 * Rem : m.Clamp(2, 4 * m.Unit, 4.75), 800, line: 1.1, spacing: -.045)));
            var line = Text(habit.Line, Narrow ? .95 * Rem : m.Clamp(1, 1.45 * m.Unit, 1.6), 550, line: Narrow ? 1.3 : 1.35, spacing: -.025);
            words.Children.Add(new BalancedText(line, pretty: true) { HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, .35 * Rem, 0, 0) });
            if (habit.Item != null && PosterIfAny(habit.Item.PosterUrl, Math.Max(3.75 * Rem, Math.Min(8 * m.Unit, 14 * m.Tall))) is { } poster) { inside.Children.Add(poster); inside.Children.Add(At(words, 1)); }
            else { Grid.SetColumnSpan(words, 2); inside.Children.Add(words); }
            var card = new Border
            {
                Child = inside, MinHeight = Narrow ? 0 : Math.Min(23 * m.Tall, 16 * Rem), Padding = new(Narrow ? .75 * Rem : m.Clamp(.9, 1.5 * m.Unit, 1.75)),
                Background = Solid(Fade(Night, .72)), BorderBrush = Solid(Hairline), BorderThickness = new(1), CornerRadius = new(1.125 * Rem),
            };
            Grid.SetRow(card, row);
            cards.Children.Add(At(card, column));
        }
        stack.Children.Add(cards);
        return stack;
    }

    private FrameworkElement Style(WrappedStyleBody body)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(Heading(body.Heading, m.Clamp(1.4, 2.6 * m.Unit, 3)));
        words.Children.Add(Stat(body.Name, m.Clamp(2.6, Math.Min(6.4 * m.Unit, 11 * m.Tall), 7.5)));
        var proof = Paragraph(body.Proof, brush: Ink, weight: 700);
        proof.Margin = new(0, 0, 0, .6 * Rem);
        words.Children.Add(proof);
        words.Children.Add(Paragraph(body.Tease));
        if (body.Wall.Count < 3) return words;
        var width = Narrow ? Math.Min(22 * m.Unit, 12 * m.Tall) : Math.Min(9.5 * m.Unit, 17 * m.Tall);
        var gap = m.Clamp(.5, m.Unit, 1);
        var wall = new Canvas { Width = 3 * width + 2 * gap };
        var rows = (body.Wall.Count + 2) / 3;
        wall.Height = rows * 1.5 * width + (rows - 1) * gap;
        for (var index = 0; index < body.Wall.Count; index++)
            wall.Children.Add(Place(Poster(body.Wall[index], width), index % 3 * (width + gap), index / 3 * (1.5 * width + gap) + (index % 3 == 1 ? (Narrow ? .75 : 1.5) * Rem : 0)));
        Hidden(Turned(wall, 5));
        if (Narrow)
        {
            wall.HorizontalAlignment = HorizontalAlignment.Center;
            wall.Margin = new(0, 0, 0, 1.25 * Rem);
            return new StackPanel { Spacing = m.Clamp(1.5, 5 * m.Unit, 6), Children = { wall, words } };
        }
        wall.VerticalAlignment = VerticalAlignment.Center;
        var grid = Columns(m.Clamp(1.5, 5 * m.Unit, 6), Star, GridLength.Auto);
        grid.Children.Add(words);
        grid.Children.Add(At(wall, 1));
        return grid;
    }

    // ----- Drawn art -----------------------------------------------------------------------------------------------------

    /// <summary>A disc in the mark's colours, whole at the top and cut into bands below.</summary>
    private Path Sun(double size)
    {
        var (r, solid, period) = (size / 2, 2.3 * m.Unit, 3 * m.Unit);
        double Half(double y) => Math.Sqrt(Math.Max(0, r * r - (y - r) * (y - r)));
        var shape = new PathGeometry();
        void Band(double top, double foot)
        {
            foot = Math.Min(foot, size);
            if (foot - top < .5) return;
            var (upper, lower) = (Half(top), Half(foot));
            var figure = new PathFigure { StartPoint = new(r - upper, top), IsClosed = true };
            figure.Segments.Add(new LineSegment { Point = new(r + upper, top) });
            figure.Segments.Add(new ArcSegment { Point = new(r + lower, foot), Size = new(r, r), SweepDirection = SweepDirection.Clockwise });
            figure.Segments.Add(new LineSegment { Point = new(r - lower, foot) });
            figure.Segments.Add(new ArcSegment { Point = new(r - upper, top), Size = new(r, r), SweepDirection = SweepDirection.Clockwise });
            shape.Figures.Add(figure);
        }
        var start = 0d;
        for (var line = 0; line * period < size; line++)
        {
            // The gap after each line opens only below the whole part.
            var (gap, next) = (Math.Max(line * period + solid, .38 * size), (line + 1) * period);
            if (next <= gap) continue;
            Band(start, gap);
            start = next;
        }
        Band(start, size);
        return Hidden(new Path { Width = size, Height = size, Data = shape, Fill = CssGradient(155, size, size, (0, Orange), (.54, Red), (1, Blue)) });
    }

    private Polygon Beam(double x, double y, double from, double to, double strength)
    {
        var reach = 3 * (m.Width + m.Height);
        Windows.Foundation.Point Far(double degrees) => new(x + reach * Math.Sin(degrees * Math.PI / 180), y - reach * Math.Cos(degrees * Math.PI / 180));
        return Hidden(new Polygon { Points = [new(x, y), Far(from), Far(to)], Fill = Solid(Fade(Orange, strength)) });
    }
}
