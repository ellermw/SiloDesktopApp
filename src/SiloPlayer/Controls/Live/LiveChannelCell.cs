using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// What every channel on the page is drawn with: the times, the moment, and what its controls do. One for the page, handed to
/// each card and row, so none of them reads a setting or a service.
/// </summary>
internal sealed class LiveContext
{
    internal required LiveTimeText Time { get; set; }
    internal required TvServerClock Clock { get; init; }
    internal string? ProfileId { get; set; }
    /// <summary>The moment the page shows: the server's time at the page's last tick.</summary>
    internal DateTimeOffset Now { get; set; }
    internal double TextScale { get; set; } = 1;
    /// <summary>The list answers a search: each place has room to say why it found the channel.</summary>
    internal bool Searching { get; set; }
    /// <summary>The list's channels are numbered: a row without a number keeps the column.</summary>
    internal bool Numbered { get; set; }
    /// <summary>Raised by one whenever something every card draws changed: the language, the zone, what a channel was found to do.</summary>
    internal int Version { get; set; }

    internal required Action<TvChannel> Watch { get; init; }
    internal required Action<TvOnNowItem> Details { get; init; }
    internal required Action<TvChannel> ToggleFavorite { get; init; }
    /// <summary>Opens the Full Guide at a program of a channel.</summary>
    internal required Action<TvChannel, DateTimeOffset> ShowInGuide { get; init; }

    internal bool IsUnplayable(TvChannel channel) => LiveChannelFindings.IsUnplayable(ProfileId, channel.Id, !string.IsNullOrEmpty(channel.Unplayable));
}

/// <summary>
/// One channel's place on On Now, as a card or a row: a skeleton of its exact size until the channel is known, then the channel.
/// It is reused for others as the page scrolls, and touches only what differs from what it shows.
/// </summary>
internal abstract class LiveChannelCell : UserControl
{
    private readonly Grid _root = new();
    private FrameworkElement? _content, _skeleton;
    private int _version = -1;
    private bool _active = true;

    protected LiveChannelCell(LiveContext context)
    {
        Context = context;
        Content = _root;
        IsTabStop = false;
        TabFocusNavigation = KeyboardNavigationMode.Local;
        // Text drawn after the page was sized takes the viewer's size here.
        Loaded += (_, _) => { if (App.Services.GetService<AccessibilityService>() is { ChangesText: true } readability) readability.ApplySavedToNew(this); };
    }

    protected LiveContext Context { get; }
    internal TvOnNowItem? Item { get; private set; }
    /// <summary>What the page says of the channel, as of the last tick.</summary>
    protected OnNowText Said { get; private set; } = new();
    protected bool Unplayable { get; private set; }
    /// <summary>The channel plays: a program is on, or its guide lists none and it plays like any other.</summary>
    protected bool Plays => Said.Program != null || Said.Unlisted;

    protected abstract FrameworkElement BuildContent();
    protected abstract FrameworkElement BuildSkeleton();
    /// <summary>The channel, its program or the way things are said changed.</summary>
    protected abstract void Draw();
    /// <summary>Only the time moved on.</summary>
    protected abstract void DrawTime();
    protected virtual void DrawActive(bool active) { }

    internal void Show(TvOnNowItem? item)
    {
        if (item == null)
        {
            Item = null;
            _content?.Show(false);
            if (_skeleton == null) _root.Children.Add(_skeleton = BuildSkeleton());
            else if (!_root.Children.Contains(_skeleton)) _root.Children.Add(_skeleton);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "");
            return;
        }
        if (ReferenceEquals(item, Item) && _version == Context.Version)
        {
            Tick();
            return;
        }
        (Item, _version) = (item, Context.Version);
        if (_content == null)
        {
            _root.Children.Add(_content = BuildContent());
            if (IsLoaded && App.Services.GetService<AccessibilityService>() is { ChangesText: true } readability) readability.ApplySavedToNew(_content);
        }
        // Taken out rather than hidden: its pulse stops.
        if (_skeleton != null) _root.Children.Remove(_skeleton);
        _content.Show(true);
        Said = LiveProgramText.Describe(item, Context.Now);
        Unplayable = Context.IsUnplayable(item.Channel);
        this.Named(LiveProgramText.ChannelName(item.Channel) + LiveProgramText.Separator + Said.Heading);
        Draw();
        DrawTime();
        DrawActive(_active);
    }

    /// <summary>The page's clock moved on.</summary>
    internal void Tick()
    {
        if (Item == null) return;
        var said = LiveProgramText.Describe(Item, Context.Now);
        var ended = said.Ended != Said.Ended;
        Said = said;
        if (ended) Draw();
        DrawTime();
    }

    /// <summary>Lets the pictures go while the place is far from the screen.</summary>
    internal void SetActive(bool active)
    {
        _active = active;
        if (Item != null) DrawActive(active);
    }

    // ---- what a card and a row share ---------------------------------------------------------------------------

    protected Button Star(double size, Microsoft.UI.Xaml.Media.Brush background, out Canvas icon)
    {
        icon = LiveIcon.Create("star");
        var star = new Button
        {
            Style = LiveUi.StyleOf("GhostButtonStyle"), Width = size, Height = size, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(size / 2),
            Background = background, Content = icon,
        };
        star.Click += (_, _) => { if (Item is { } item) Context.ToggleFavorite(item.Channel); };
        return star;
    }

    internal static void DrawStar(Button star, Canvas icon, TvChannel channel, Microsoft.UI.Xaml.Media.Brush off)
    {
        LiveIcon.Paint(icon, channel.Favorite ? LiveUi.Resource("WarningLabelBrush") : off, channel.Favorite);
        var name = LiveProgramText.ChannelName(channel);
        star.Named(channel.Favorite ? LiveStrings.Get("web.tv.channel.removeFavorite", $"Remove {name} from favorites", ("channel", name))
            : LiveStrings.Get("web.tv.channel.addFavorite", $"Add {name} to favorites", ("channel", name)), tip: true);
    }

    protected string DetailsName => LiveStrings.Get("web.tv.onNow.detailsOf", $"Details of {Said.Heading}", ("title", Said.Heading));

    /// <summary>Why a channel's way in leads to nothing that plays now.</summary>
    protected string? NothingPlaying => !Plays && Item is { Reason: "no_program" } item && item.Channel.Mode != "live"
        ? LiveStrings.Get("web.tv.player.nothingPlaying.body", "This channel has nothing scheduled. It starts by itself when something comes on.") : null;

    /// <summary>The program a search found the channel by, when it has not begun: what is on now does not say why it is listed.</summary>
    protected (string Title, DateTimeOffset Start)? UpcomingMatch
        => Item?.Channel.Matched is { By: "upcoming", ProgramTitle: { Length: > 0 } title, ProgramStartAt: { } start } && start > Context.Now ? (title, start) : null;

    /// <summary>The program a search found further on, as the way to it in the Full Guide.</summary>
    protected (Button Chip, TextBlock Label) MatchChip()
    {
        var label = LiveUi.Text(13, FontWeights.SemiBold, "SecondaryForegroundBrush", 18, 2).Foreign();
        var icon = LiveIcon.Create("calendar-clock", 16, LiveUi.Resource("SecondaryForegroundBrush"));
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new(0, 1, 0, 0);
        var content = LiveUi.Columns(8, LiveUi.Auto, LiveUi.Star);
        content.Children.Add(icon);
        content.Children.Add(label.At(column: 1));
        var chip = new Button
        {
            Style = LiveUi.StyleOf("SecondaryButtonStyle"), MinWidth = 0, MinHeight = 0, CornerRadius = new(12), Padding = new(10, 8, 10, 8), Content = content,
            HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        chip.Click += (_, _) => { if (UpcomingMatch is { } match && Item is { } item) Context.ShowInGuide(item.Channel, match.Start); };
        return (chip, label);
    }

    protected void ShowMatch(Button chip, TextBlock label, (string Title, DateTimeOffset Start) match)
    {
        label.Set(MatchText(match));
        var time = Context.Time.Upcoming(match.Start, Context.Now);
        chip.Named(LiveStrings.Get("web.tv.search.showInGuide", $"Show {match.Title} in the guide, {time}", ("title", match.Title), ("time", time)));
    }

    protected string MatchText((string Title, DateTimeOffset Start) match)
    {
        var time = Context.Time.Upcoming(match.Start, Context.Now);
        return LiveStrings.Get("tv.search.upcoming", $"{match.Title}, {time}", ("title", match.Title), ("time", time));
    }

    /// <summary>"Up next 9:00 PM Title", or that nothing is.</summary>
    protected sealed class NextLine
    {
        private readonly Run _said = new(), _title = new() { FontWeight = FontWeights.SemiBold, Foreground = LiveUi.Resource("PrimaryTextBrush") };

        internal NextLine(double size, double lineHeight)
        {
            Text = LiveUi.Text(size, brush: "SecondaryForegroundBrush", lineHeight: lineHeight).Tabular();
            Text.Inlines.Add(_said);
            Text.Inlines.Add(_title);
        }

        internal TextBlock Text { get; }

        internal void Show(OnNowText said, TvOnNowItem item, LiveTimeText time)
        {
            Text.Show(!said.Unlisted);
            var next = item.Next != null && said.NextHeading != null;
            var words = next ? LiveStrings.Get("web.tv.onNow.upNext", "Up next") + "  " + time.Time(item.Next!.Program.StartAt) + "  "
                : LiveStrings.Get("web.tv.onNow.nothingNext", "Nothing scheduled next");
            if (_said.Text != words) _said.Text = words;
            var title = next ? said.NextHeading! : "";
            if (_title.Text != title) _title.Text = title;
        }
    }
}

/// <summary>A placeholder of several blocks that pulse together.</summary>
internal sealed class LiveSkeleton : SkeletonBox
{
    internal LiveSkeleton() : base(filled: false) => this.Decorative();

    internal static Border Block(double height, double radius = 4) => new()
    {
        Height = height, Background = LiveUi.Resource("SurfaceRaisedBrush"), CornerRadius = new(radius), VerticalAlignment = VerticalAlignment.Top,
    };
}
