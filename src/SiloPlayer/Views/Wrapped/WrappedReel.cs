using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls;
using Windows.Foundation;

using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>The film reel (official <c>WrappedReel.tsx</c>), drawn on 600 units: only the spool turns, once, after the scene has settled.</summary>
internal sealed class WrappedReel : Canvas
{
    internal WrappedReel(double size, double tilt, bool turn)
    {
        Width = Height = size;
        WrappedUi.Hidden(this);
        RenderTransformOrigin = new(.5, .5);
        RenderTransform = new RotateTransform { Angle = tilt };
        var board = new Canvas { Width = 600, Height = 600, RenderTransform = new ScaleTransform { ScaleX = size / 600, ScaleY = size / 600 } };
        Children.Add(board);

        const string film = "M300 560 Q440 560 520 395 T910 250";
        board.Children.Add(Film(film, Rim(new(300, 250), 610, 310), 44, null));
        board.Children.Add(Film(film, WrappedUi.Solid(WrappedUi.Night), 10, [1.1, 1.2]));

        var spin = new RotateTransform { CenterX = 300, CenterY = 300 };
        var spool = new Canvas { Width = 600, Height = 600, RenderTransform = spin };
        board.Children.Add(spool);
        var night = WrappedUi.Solid(WrappedUi.Night);
        Disc(spool, 300, 275, night, Rim(), 6);
        Disc(spool, 300, 257, null, Rim(), 16).StrokeDashArray = [4 / 16d, 9 / 16d];
        Disc(spool, 300, 235, WrappedUi.Gradient(new(0, 0), new(.85, .95), (0, WrappedUi.BlueText), (.42, WrappedUi.Navy), (.68, WrappedUi.Night), (1, WrappedUi.Fade(WrappedUi.Red, .5))), Rim(), 4);
        for (var hole = 0; hole < 6; hole++)
        {
            var arm = new Canvas { Width = 600, Height = 600, RenderTransform = new RotateTransform { CenterX = 300, CenterY = 300, Angle = 60 * hole } };
            Disc(arm, 148, 67, null, WrappedUi.Solid(WrappedUi.Fade(WrappedUi.ForegroundColor, .25)), 2);
            Disc(arm, 148, 59, night, Rim(), 3);
            spool.Children.Add(arm);
        }
        Disc(spool, 300, 60, night, Rim(), 9);
        spool.Children.Add(new Polygon { Points = [new(285, 269), new(333, 300), new(285, 331)], Fill = WrappedUi.Ink });
        if (turn) WrappedMotion.Run(this, WrappedMotion.Cinematic, WrappedMotion.Even, WrappedMotion.Slow, new WrappedMotion.Track(spin, "Angle", -85, 0, value => spin.Angle = value));
    }

    private static Ellipse Disc(Canvas board, double y, double radius, Brush? fill, Brush stroke, double thickness)
    {
        // SVG strokes both sides of the edge, XAML inside it.
        var size = 2 * radius + thickness;
        var disc = new Ellipse { Width = size, Height = size, Fill = fill, Stroke = stroke, StrokeThickness = thickness };
        board.Children.Add(WrappedUi.Place(disc, 300 - size / 2, y - size / 2));
        return disc;
    }

    private static Path Film(string data, Brush stroke, double thickness, double[]? dashes)
    {
        var path = WebUiIcon.CreatePath(data);
        (path.Stroke, path.StrokeThickness, path.StrokeStartLineCap, path.StrokeEndLineCap) = (stroke, thickness, PenLineCap.Flat, PenLineCap.Flat);
        if (dashes != null) path.StrokeDashArray = [.. dashes];
        return path;
    }

    private static LinearGradientBrush Rim() => WrappedUi.Gradient(new(0, 0), new(1, .65), (0, WrappedUi.BlueText), (.38, WrappedUi.Blue), (.72, WrappedUi.Red), (1, WrappedUi.Orange));

    private static LinearGradientBrush Rim(Point at, double width, double height)
    {
        var brush = Rim();
        brush.MappingMode = BrushMappingMode.Absolute;
        (brush.StartPoint, brush.EndPoint) = (at, new(at.X + width, at.Y + .65 * height));
        return brush;
    }
}
