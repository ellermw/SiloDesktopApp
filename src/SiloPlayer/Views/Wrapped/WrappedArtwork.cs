using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>
/// The story's pictures, read as the cards read theirs and kept while the story is open, so a scene seen again, or resized, has
/// them at once. The scene after the shown one is read ahead.
/// </summary>
internal sealed class WrappedArtwork(SiloApiClient client)
{
    private readonly UrlToImageSourceConverter _converter = new();
    private readonly Dictionary<(string Url, int Width), Picture> _pictures = [];

    internal sealed record Picture(ImageSource Source, Task<bool> Loaded)
    {
        internal bool Failed => Loaded.IsCompletedSuccessfully && !Loaded.Result;
        internal bool Ready => Loaded.IsCompletedSuccessfully && Loaded.Result;
    }

    /// <summary>The picture, or null without a usable address or once it has failed.</summary>
    internal Picture? Get(string? url, double width)
    {
        if (client.ResolveServerUrl(url) is not { } address) return null;
        // Steps, so that a small resize decodes nothing again.
        var step = (int)(Math.Ceiling(Math.Max(1, width) / 80) * 80);
        if (!_pictures.TryGetValue((address, step), out var picture))
        {
            if (_converter.Convert(address, typeof(ImageSource), (double)step, "") is not ImageSource source) return null;
            _pictures[(address, step)] = picture = new(source, UrlToImageSourceConverter.GetLoadOutcome(source) ?? Task.FromResult(true));
        }
        return picture.Failed ? null : picture;
    }

    internal void Clear() => _pictures.Clear();

    /// <summary>Lets go of the large stills no scene near the shown one uses.</summary>
    internal void Keep(IReadOnlySet<string> stills, double from)
    {
        var addresses = stills.Select(url => client.ResolveServerUrl(url)).ToHashSet();
        foreach (var key in _pictures.Keys.Where(key => key.Width >= from && !addresses.Contains(key.Url)).ToList()) _pictures.Remove(key);
    }
}

/// <summary>A 2:3 poster in its box: the box is there from the start, the picture fades in, and without one it shows the clapperboard.</summary>
internal sealed class WrappedPoster : Grid
{
    internal WrappedPoster(WrappedArtwork.Picture? picture, double width, bool enter, double radius = 8, bool outlined = false)
    {
        Width = width;
        Height = width * 1.5;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(this, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        // The way in turns and rises on its own, under whatever slant the scene gives the poster.
        var move = new CompositeTransform();
        var body = new Grid { RenderTransformOrigin = new(.5, .5), RenderTransform = move };
        body.Children.Add(Shadow(width, width * 1.5));
        var paper = new Border
        {
            CornerRadius = new(radius), Background = WrappedUi.Gradient(new(.13, 0), new(.87, 1), (0, WrappedUi.Mix(WrappedUi.ForegroundColor, .16, WrappedUi.Navy)), (1, WrappedUi.Navy)),
            Child = WrappedUi.Icon("clapper", width * .4, WrappedUi.Quiet, stroke: 1.25),
        };
        body.Children.Add(paper);
        if (picture != null)
        {
            paper.Child.Opacity = 0;
            // A brush turns over with a right-to-left element; a picture must not.
            var image = new Border { CornerRadius = new(radius), Background = new ImageBrush { ImageSource = picture.Source, Stretch = Stretch.UniformToFill }, Opacity = picture.Ready ? 1 : 0, FlowDirection = FlowDirection.LeftToRight };
            body.Children.Add(image);
            if (!picture.Ready) _ = RevealAsync(picture, image, paper.Child);
        }
        if (outlined) body.Children.Add(new Border { CornerRadius = new(radius + 1), Margin = new(-1), BorderThickness = new(1), BorderBrush = WrappedUi.Solid(WrappedUi.Hairline) });
        Children.Add(body);
        if (enter) WrappedMotion.Run(this, WrappedMotion.Slow, WrappedMotion.Out, 0, WrappedMotion.Opacity(body),
            new(move, "Rotation", -8, 0, value => move.Rotation = value), new(move, "TranslateY", 24, 0, value => move.TranslateY = value));
    }

    private static async Task RevealAsync(WrappedArtwork.Picture picture, Border image, UIElement placeholder)
    {
        var loaded = await picture.Loaded;
        var shown = loaded ? image : placeholder;
        if (WrappedMotion.Enabled) shown.OpacityTransition = new ScalarTransition { Duration = ArtworkReveal.RevealDuration };
        shown.Opacity = 1;
    }

    /// <summary>CSS <c>0 20px 25px -5px rgb(0 0 0 / .5)</c>.</summary>
    internal static FrameworkElement Shadow(double width, double height)
    {
        var host = new Border { Width = width, Height = height, IsHitTestVisible = false };
        var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        var shadow = compositor.CreateDropShadow();
        (shadow.BlurRadius, shadow.Color, shadow.Offset) = (25, WrappedUi.Rgb(0, 128), new Vector3(0, 20, 0));
        var caster = compositor.CreateSpriteVisual();
        (caster.Size, caster.Offset, caster.Shadow) = (new Vector2((float)Math.Max(0, width - 10), (float)Math.Max(0, height - 10)), new Vector3(5, 5, 0), shadow);
        ElementCompositionPreview.SetElementChildVisual(host, caster);
        return host;
    }
}
