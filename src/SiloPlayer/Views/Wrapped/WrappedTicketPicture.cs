using System.Numerics;
using System.Text.RegularExpressions;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Svg;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Text;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Wrapped;
using Windows.Foundation;
using Windows.UI;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>
/// The ticket (official <c>wrappedCard.ts</c>, whose coordinates these are): 2000 by 1125, or 1080 by 1350 for a narrow window. The
/// palette is Silo's own whatever the server's theme, the only picture is the bundled mark, and right to left the places are
/// mirrored but never the writing.
/// </summary>
public static class WrappedTicketPicture
{
    private static readonly Color Paper = WrappedUi.Navy, Backing = WrappedUi.Night, Stock = WrappedUi.BlueText, Blue = WrappedUi.Blue, Red = WrappedUi.Red, Orange = WrappedUi.Orange;
    private static readonly Color Ink = WrappedUi.Rgb(0xF1F4F8), Quiet = WrappedUi.Rgb(0xBFC8D3), Dim = WrappedUi.Rgb(0x394A60);
    private const float MarkWidth = 266.2084f, MarkHeight = 855.3524f;

    /// <summary>The picture as PNG bytes, drawn away from the UI thread.</summary>
    public static Task<byte[]> RenderAsync(WrappedCard card, bool portrait)
    {
        // The words are chosen here: the drawing thread has no interface language of its own.
        var rtl = AppStrings.IsRightToLeft;
        var text = new Words(card.Brand, card.YearLabel, card.Heading, card.Runtime, card.Estimate, card.StyleLine, card.Peak, card.Stats, [.. Enumerable.Range(0, 12).Select(WrappedFormat.MonthShort)], card.Months);
        return Task.Run(() => RenderAsync(text, portrait, rtl));
    }

    private sealed record Words(string Brand, string Year, string Heading, string Runtime, string? Estimate, string? Style, string Peak, IReadOnlyList<WrappedStat> Stats, string[] MonthNames, IReadOnlyList<double> Months);

    private static async Task<byte[]> RenderAsync(Words card, bool portrait, bool rtl)
    {
        var (width, height) = portrait ? (1080f, 1350f) : (2000f, 1125f);
        var device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, width, height, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Backing);
            ds.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
            var edge = portrait ? 30f : 48f;
            using var shape = CanvasGeometry.CreateRoundedRectangle(device, edge, edge, width - 2 * edge, height - 2 * edge, 38, 38);
            using (ds.CreateLayer(1, shape)) Draw(device, ds, card, portrait, rtl, width, height, edge);
        }
        using var output = new MemoryStream();
        await target.SaveAsync(output.AsRandomAccessStream(), CanvasBitmapFileFormat.Png);
        return output.ToArray();
    }

    private static void Draw(CanvasDevice device, CanvasDrawingSession ds, Words card, bool portrait, bool rtl, float width, float height, float edge)
    {
        // The stub that tears off runs down the outside edge, or across the foot of the tall one.
        var body = portrait ? width - 2 * edge : 1440;
        var seam = portrait ? 1040 : edge + body;
        var center = edge + body / 2;
        float Start(float x) => rtl ? width - x : x;
        void Block(float x, float y, float w, float h, Color color) => ds.FillRectangle(rtl ? Start(x) - w : x, y, w, h, color);
        void Fill(float x, float y, float w, float h, ICanvasBrush brush) => ds.FillRectangle(rtl ? Start(x) - w : x, y, w, h, brush);
        CanvasTextLayout Lay(string text, float size)
        {
            using var format = new CanvasTextFormat { FontFamily = Font.Value, FontSize = size, FontWeight = new(800), WordWrapping = CanvasWordWrapping.NoWrap, HorizontalAlignment = CanvasHorizontalAlignment.Center, Direction = rtl ? CanvasTextDirection.RightToLeftThenTopToBottom : CanvasTextDirection.LeftToRightThenTopToBottom };
            return new(device, text, format, 0, 0);
        }
        float Measure(string text, float size) { using var layout = Lay(text, size); return (float)layout.LayoutBounds.Width; }
        void Write(string text, float x, float y, float w, float size, Color? color = null)
        {
            var layout = Lay(text, size);
            if (layout.LayoutBounds.Width > w) { var fitted = size * w / (float)layout.LayoutBounds.Width; layout.Dispose(); layout = Lay(text, fitted); }
            using (layout) ds.DrawTextLayout(layout, Start(x) - (float)(layout.LayoutBounds.X + layout.LayoutBounds.Width / 2), y - (float)(layout.LayoutBounds.Y + layout.LayoutBounds.Height / 2), color ?? Ink);
        }

        Block(edge, edge, body, height - 2 * edge, Paper);
        var mast = portrait ? 100f : 138f;
        var markHeight = portrait ? 88f : 102f;
        using var mark = LoadMark(device);
        var markWidth = mark == null ? 0 : markHeight * MarkWidth / MarkHeight;
        var gap = mark == null ? 0 : markWidth + 24;
        var titleSize = portrait ? 70f : 78f;
        var titleWidth = Math.Min(body * .72f, Measure(card.Brand, titleSize));
        if (mark != null)
        {
            var x = center - (titleWidth + gap) / 2;
            var scale = markHeight / MarkHeight;
            var kept = ds.Transform;
            ds.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(Start(x) - (rtl ? markWidth : 0), mast - markHeight / 2);
            ds.DrawSvg(mark, new Size(MarkWidth, MarkHeight));
            ds.Transform = kept;
        }
        Write(card.Brand, center + gap / 2, mast, titleWidth, titleSize);
        using (var stripe = new CanvasLinearGradientBrush(device, [new(0, Paper), new(.25f, Blue), new(.55f, Red), new(.8f, Orange), new(1, Paper)]) { StartPoint = new(Start(edge), 0), EndPoint = new(Start(edge + body), 0) })
            Fill(edge, portrait ? 153 : 198, body, 4, stripe);
        var estimated = card.Estimate != null;
        Write(card.Heading, center, portrait ? 191 : 241, body - 110, 42, Quiet);
        Write(card.Runtime, center, (portrait ? 299 : 369) + (estimated ? 0 : 18), body - 100, (portrait ? 132 : 184) * (estimated ? .78f : 1));
        if (estimated) Write(card.Estimate!, center, portrait ? 390 : 489, body - 132, 32, Quiet);

        var stats = card.Stats;
        var columns = portrait ? 2 : stats.Count;
        var column = (body - 64) / columns;
        for (var index = 0; index < stats.Count; index++)
        {
            var (value, label) = (stats[index].Value, stats[index].Label);
            var row = portrait ? (index < 2 ? 450f : 580f) : 559f;
            var x = portrait && index == 2 && stats.Count == 3 ? center : edge + 32 + column * (index % columns + .5f);
            if (index % columns != 0) Block(x - column / 2, row - 32, 3, portrait ? 96 : 130, WrappedUi.Rgb(0x2A3745));
            var size = portrait ? 34f : 38f;
            var y = row + (portrait ? 62 : 86);
            // A longer label goes on two even lines before its letters get smaller.
            string[] lines = [label];
            var widest = Measure(label, size);
            if (widest > column * 1.15f)
                foreach (Match space in Regex.Matches(label, " "))
                {
                    string[] pair = [label[..space.Index], label[(space.Index + 1)..]];
                    var longest = pair.Max(part => Measure(part, size));
                    if (longest < widest) (widest, lines) = (longest, pair);
                }
            var stacked = lines.Length > 1;
            var valueSize = portrait ? 62f : 84f;
            Write(value, x, row - (stacked ? 5 : 0), column - 30, stacked ? valueSize - 12 : valueSize);
            var fitted = Math.Min(stacked ? size - 6 : size, size * (column - 24) / Math.Max(1, widest));
            for (var line = 0; line < lines.Length; line++) Write(lines[line], x, y + (line - (lines.Length - 1) / 2f) * (fitted + 3), column - 24, fitted, Quiet);
        }

        // A strip of film: each frame is a month's own watch time.
        var top = portrait ? 681f : 705f;
        var bottom = portrait ? seam : height - edge;
        Block(edge, top, body, bottom - top, WrappedUi.Rgb(0x0B0E17));
        var step = body / (portrait ? 24 : 34);
        for (var hole = 0; hole < (int)Math.Round(body / step); hole++)
        {
            var x = edge + step * (hole + .5f) - 10;
            Block(x, top + 14, 20, 13, Dim);
            Block(x, bottom - 27, 20, 13, Dim);
        }
        if (card.Style != null) Write(card.Style, center, top + 78, body - 110, 50, Stock);
        else if (card.Peak.Length > 0) Write(card.Peak, center, top + 78, body - 110, 42);
        var max = card.Months.Max();
        var baseline = bottom - 94;
        var chart = portrait ? 152f : 162f;
        var slot = (body - 104) / 12;
        for (var month = 0; month < 12; month++)
        {
            var seconds = card.Months[month];
            var x = edge + 52 + (month + .5f) * slot;
            var h = max > 0 ? Math.Max(6, (float)(seconds / max) * chart) : 6;
            ds.FillRoundedRectangle(Start(x) - slot * .36f, baseline - h, slot * .72f, h, Math.Min(7, h / 2), Math.Min(7, h / 2), seconds <= 0 ? Dim : seconds == max ? Orange : Stock);
            Write(card.MonthNames[month], x, baseline + 35, slot - 5, 32, Quiet);
        }

        var stub = portrait ? height - edge - seam : width - edge - seam;
        var length = portrait ? body : height - edge * 2;
        using (var field = new CanvasLinearGradientBrush(device, Blue, WrappedUi.Rgb(0x070B82))
        {
            StartPoint = portrait ? new(Start(edge), seam) : new(Start(seam), edge), EndPoint = new(Start(width - edge), height - edge),
        })
        {
            if (portrait) Fill(edge, seam, body, stub, field);
            else Fill(seam, edge, stub, length, field);
        }
        var middle = seam + stub / 2;
        if (portrait)
        {
            Reel(device, ds, Start(edge + 161), middle, 106);
            Write(card.Year, center, middle, 421, 156);
        }
        else
        {
            Reel(device, ds, Start(middle), 305, 168);
            Write(card.Year, middle, 615, stub - 65, 155);
        }
        // The stripes are the same for every profile and server.
        for (var x = 0; x < 320; x += 16)
        {
            var w = x % 48 == 0 ? 12 : 6;
            if (portrait) Block(width - edge - 123 - x / 2f, middle - 76, w / 2f, 152, Ink);
            else Block(middle - 160 + x, 803, w, 156, Ink);
        }
        void Punch(float offset, float radius)
        {
            if (portrait) ds.FillCircle(Start(edge + offset), seam, radius, Backing);
            else ds.FillCircle(Start(seam), edge + offset, radius, Backing);
        }
        Punch(0, 38);
        Punch(length, 38);
        for (var hole = 2; hole < 30; hole++) Punch(length * hole / 31, 7);
    }

    private static void Reel(CanvasDevice device, CanvasDrawingSession ds, float x, float y, float radius)
    {
        CanvasGeometry Hole(float left, float top, float size) => CanvasGeometry.CreateCircle(device, x + left * radius, y + top * radius, size * radius);
        var holes = new List<CanvasGeometry> { Hole(0, 0, 1), Hole(0, 0, .15f) };
        for (var hole = 0; hole < 6; hole++)
        {
            var (sin, cos) = MathF.SinCos(hole / 3f * MathF.PI);
            holes.Add(Hole(.64f * cos, .64f * sin, .25f));
        }
        using var reel = CanvasGeometry.CreateGroup(device, [.. holes], CanvasFilledRegionDetermination.Alternate);
        ds.FillGeometry(reel, Ink);
        foreach (var hole in holes) hole.Dispose();
    }

    /// <summary>The mark, or null when it cannot be read: the ticket is still a ticket without it.</summary>
    private static CanvasSvgDocument? LoadMark(CanvasDevice device)
    {
        foreach (var name in new[] { "silo-mark.svg", "silo-mark-flat.svg" })
        {
            try
            {
                var svg = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", name));
                // Direct2D reads the drawing alone: no declaration of an encoding a string no longer has, no words about it.
                svg = Regex.Replace(svg[svg.IndexOf("<svg", StringComparison.Ordinal)..], "<title>.*?</title>| role=\"[^\"]*\"| aria-label=\"[^\"]*\"", "", RegexOptions.Singleline).TrimEnd();
                return CanvasSvgDocument.LoadFromXml(device, svg);
            }
            catch (Exception error)
            {
                LocalLog.AppendLine("errors.txt", $"wrapped_mark_unavailable | mark={name} | type={error.GetType().Name} | hresult=0x{error.HResult:X8}");
            }
        }
        return null;
    }

    // Win2D takes a font file by its path; without the bundled file Windows' own font stands in.
    private static readonly Lazy<string> Font = new(() =>
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "PlusJakartaSans-VariableFont_wght.ttf");
        return File.Exists(file) ? file + "#Plus Jakarta Sans" : "Segoe UI";
    });
}
