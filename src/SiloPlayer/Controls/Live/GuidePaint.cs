using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Controls.Live;

/// <summary>What a cell of the guide is painted with.</summary>
/// <param name="Stripe">The color of its kind along its start; null for none.</param>
internal readonly record struct GuideCellPaint(Brush Fill, Brush Edge, Brush Ink, Brush? Stripe = null, bool Dashed = false, bool Hatched = false);

/// <summary>
/// How the guide's cells look (WebUI <c>guideCellClass.ts</c>): by what is in them, what kind of program it is, and whether it is
/// on now. Each look is worked out once, with one brush for each color, however many cells have it.
/// </summary>
internal sealed class GuidePaint
{
    private readonly record struct Look(GuideCellKind Cell, string? Kind, string? Channel, bool OnNow, bool Past, bool Hovered, bool Aside);

    private readonly Dictionary<Look, GuideCellPaint> _made = [];
    private readonly GuideColorBy _by;
    private readonly string? _only;
    private readonly uint _card = Rgb("CardBackgroundBrush"), _surface = Rgb("SurfaceBrush"), _border = Rgb("BorderBrush"), _muted = Rgb("SecondaryTextBrush");

    /// <param name="only">The kind of program the list is narrowed to: programs of any other step back until pointed at.</param>
    internal GuidePaint(GuideColorBy by, string? only)
    {
        _by = by;
        _only = only;
    }

    internal bool IsFor(GuideColorBy by, string? only) => _by == by && _only == only;
    /// <summary>The same looks from the theme as it is now.</summary>
    internal GuidePaint Again() => new(_by, _only);

    /// <summary>The color of what has played of a program on now.</summary>
    internal Brush Played(TvChannel channel) => OfChannel(channel) is { } color ? LiveUi.Solid(color.Accent) : LiveUi.Resource("AccentBrush");

    /// <summary>The mark of a run of short programs.</summary>
    internal (Brush Ground, Brush Mark) Stack(TvChannel channel)
        => OfChannel(channel) is { } color ? (LiveUi.Solid(color.Tile, 77), LiveUi.Solid(color.Accent)) : (LiveUi.Solid(_muted, 77), LiveUi.Resource("SecondaryTextBrush"));

    internal GuideCellPaint Of(GuideCell cell, TvChannel channel, bool onNow, bool past, bool selected, bool hovered)
    {
        var kind = LiveProgramText.KnownKind(cell.Program?.Kind);
        var look = new Look(cell.Kind, kind, _by == GuideColorBy.Channel ? channel.Color : null, onNow, past, hovered, _only != null && kind != _only && !hovered && !selected);
        return _made.TryGetValue(look, out var paint) ? paint : _made[look] = Make(look, OfChannel(channel));
    }

    // Tinted by type or not at all, a cell takes nothing from its channel's color.
    private ChannelColors.Shade? OfChannel(TvChannel channel) => _by == GuideColorBy.Channel ? ChannelColors.Of(channel.Color) : null;

    private GuideCellPaint Make(Look look, ChannelColors.Shade? channel)
    {
        var (muted, ink) = (LiveUi.Resource("SecondaryTextBrush"), LiveUi.Resource("PrimaryTextBrush"));
        var paint = look.Cell switch
        {
            GuideCellKind.Program => OfProgram(look, channel, look.Past ? muted : ink),
            // A run of short programs: the channel's color, faintly, inside a dashed edge.
            GuideCellKind.Block => new(LiveUi.Solid(Mix(channel?.Tile ?? _muted, _card, look.Hovered ? .20 : .13)), LiveUi.Solid(Mix(channel?.Accent ?? _muted, _border, .6)), look.Past ? muted : ink, Dashed: true),
            // The channel plays; there is only nothing to say of what.
            GuideCellKind.Unlisted => new(LiveUi.Clear, LiveUi.Solid(_border, 128), muted),
            _ => new(LiveUi.Resource("CardBackgroundBrush"), LiveUi.Solid(_border, 153), muted, Hatched: true),
        };
        return look.Aside ? paint with { Fill = LiveUi.Clear, Edge = LiveUi.Solid(_border, 153), Ink = muted, Stripe = null } : paint;
    }

    private GuideCellPaint OfProgram(Look look, ChannelColors.Shade? channel, Brush ink)
    {
        var edge = look.OnNow ? LiveUi.Solid(channel?.Accent ?? Rgb("AccentBrush"), 153) : LiveUi.Resource("BorderBrush");
        if (_by == GuideColorBy.Type && ChannelColors.OfKind(look.Kind) is { } kind)
            // A wash of the kind's color, more of it on now, so that the program on is the brightest of its row.
            return new(LiveUi.Solid(Mix(kind.Tile, _surface, (look.OnNow ? .28 : .16) + (!look.Hovered ? 0 : look.OnNow ? .06 : .08))), edge, ink, LiveUi.Solid(kind.Accent));
        return new(LiveUi.Resource(look.OnNow ? "SurfaceRaisedBrush" : look.Hovered ? "SurfaceHoverBrush" : "SurfaceBrush"), edge, ink);
    }

    internal static uint Rgb(string resource)
    {
        var color = ((SolidColorBrush)Application.Current.Resources[resource]).Color;
        return (uint)(color.R << 16 | color.G << 8 | color.B);
    }

    /// <summary><c>color-mix(in srgb, a share, b)</c>.</summary>
    internal static uint Mix(uint a, uint b, double share)
    {
        uint Part(int shift) => (uint)Math.Round((a >> shift & 255) * share + (b >> shift & 255) * (1 - share)) << shift;
        return Part(16) | Part(8) | Part(0);
    }
}

/// <summary>
/// Keeps things in place while the guide scrolls, as <c>position: sticky</c> does: the compositor moves them against the scroll in
/// the same frame, so nothing trembles and nothing is done for each frame here.
/// </summary>
internal sealed class GuideSticky
{
    private readonly Compositor _compositor;
    private readonly ExpressionAnimation _start, _across, _down, _still, _pill;

    internal GuideSticky(ScrollViewer scroller)
    {
        var scroll = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(scroller);
        var compositor = _compositor = scroll.Compositor;
        ExpressionAnimation Expression(string text)
        {
            var expression = compositor.CreateExpressionAnimation(text);
            expression.SetReferenceParameter("scroll", scroll);
            return expression;
        }
        _start = Expression("Clamp(-scroll.Translation.X - place.Left, 0, place.Most)");
        _across = Expression("Vector3(-scroll.Translation.X, 0, 0)");
        _down = Expression("Vector3(0, -scroll.Translation.Y, 0)");
        _still = Expression("Vector3(-scroll.Translation.X, -scroll.Translation.Y, 0)");
        _pill = Expression("Max(-scroll.Translation.X + gap, Min(center - width / 2, -scroll.Translation.X + lanes - width - gap)) - center");
    }

    /// <summary>
    /// Text of a program that began before the view stays at the view's start, as far as its program goes. The text is hung on the
    /// scroll once, and told where its program is each time it is taken for another one: hanging it anew costs fifty times that.
    /// </summary>
    internal CompositionPropertySet ToStart(UIElement element, double left, double most)
    {
        var place = _compositor.CreatePropertySet();
        Place(place, left, most);
        _start.SetReferenceParameter("place", place);
        Of(element).StartAnimation("Translation.X", _start);
        return place;
    }

    internal static void Place(CompositionPropertySet place, double left, double most)
    {
        place.InsertScalar("Left", (float)left);
        place.InsertScalar("Most", (float)most);
    }

    /// <summary>The now mark is centered on now, as far as it fits in the view.</summary>
    internal void Pill(UIElement element, double center, double width, double lanes)
    {
        _pill.SetScalarParameter("center", (float)center);
        _pill.SetScalarParameter("width", (float)width);
        _pill.SetScalarParameter("lanes", (float)lanes);
        _pill.SetScalarParameter("gap", 4);
        Of(element).StartAnimation("Translation.X", _pill);
    }

    /// <summary>A layer that does not scroll across, or down, or at all.</summary>
    internal void Layer(UIElement layer, bool across, bool down)
        => Of(layer).StartAnimation("Translation", across && down ? _still : across ? _across : _down);

    private static Visual Of(UIElement element)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        return ElementCompositionPreview.GetElementVisual(element);
    }
}
