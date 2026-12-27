using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// More about one program (WebUI <c>ProgramPanel</c>): its picture, when and where it is on, what it is, and what follows it on the
/// channel. It opens with what the page already holds; the guide's own description and credits are added under it when they come.
/// The guide stands it beside the grid; both views show it in a sheet; and in a card at the mouse the picture is beside the title.
/// </summary>
internal sealed class ProgramPanelView : UserControl
{
    private readonly LiveContext _context;
    private readonly Action<string> _openTitle;
    private readonly ProgramArtworkView _art = new();
    // The sheet's own width; another is followed as it is laid out.
    private readonly Grid _picture = new() { Height = 252 };
    private readonly Border _onAir;
    private readonly TextBlock _onAirText = LiveUi.Text(11, FontWeights.Bold, "DestructiveForegroundBrush", 14);
    private readonly ChannelTile _tile = new(28, 6, 10) { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = LiveUi.Text(14, FontWeights.SemiBold).Foreign();
    private readonly Button _star;
    private readonly Canvas _starIcon = LiveIcon.Create("star");
    private readonly TextBlock _when = LiveUi.Text(14, brush: "SecondaryTextBrush").Tabular();
    private readonly TextBlock _title = LiveUi.Text(20, FontWeights.Bold, lineHeight: 28, lines: 6).Foreign();
    private readonly TextBlock _episode = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20, lines: 3).Foreign();
    private readonly Button _watch, _open;
    private readonly Canvas _watchPlay = LiveIcon.Create("play", filled: true), _watchClock = LiveIcon.Create("clock");
    private readonly TextBlock _watchText = LiveUi.Text(14, FontWeights.Medium), _openText = LiveUi.Text(14, FontWeights.Medium);
    private readonly WrapPanel _facts = new() { HorizontalSpacing = 6, VerticalSpacing = 6 };
    private readonly Border _block;
    private readonly TextBlock _blockFacts = LiveUi.Text(12, brush: "SecondaryForegroundBrush"), _blockPlaying = LiveUi.Text(14, FontWeights.SemiBold, lines: 2);
    private readonly Grid _progress = LiveUi.Columns(12, LiveUi.Star, LiveUi.Auto);
    private readonly LiveProgressBar _bar = new(LiveUi.Solid(0xA4A4AE, 64)) { VerticalAlignment = VerticalAlignment.Center };
    private readonly LiveTimeLeft _left;
    private readonly TextBlock _about = LiveUi.Text(14, brush: "SecondaryForegroundBrush", lineHeight: 22, lines: 4).Foreign();
    private readonly Button _more = Quiet();
    private readonly Button _credits = Quiet();
    private readonly Canvas _creditsMark = LiveIcon.Create("chevron-right", 14, LiveUi.Resource("SecondaryTextBrush"));
    private readonly TextBlock _creditsText = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryTextBrush");
    private readonly Grid _people = LiveUi.Columns(12, LiveUi.Auto, LiveUi.Star);
    private readonly Border _following;
    private readonly TextBlock _followingTitle = LiveUi.Text(11, FontWeights.SemiBold, "SecondaryTextBrush", lines: 2);
    private readonly Grid _followingList = LiveUi.Columns(12, new(76), LiveUi.Star);
    private LiveProgramPanel? _panel;
    private TvProgram? _own;
    private string? _programId;
    private bool _aboutOpen;
    // Whether what depends on it was drawn as on now; null when it has to be drawn again.
    private bool? _onNow;
    private int _version = -1;
    private readonly bool _card;
    private readonly TextBlock? _hint;

    /// <param name="openTitle">Opens a title of the library.</param>
    internal ProgramPanelView(LiveContext context, Action<string> openTitle, ProgramPanelLayout layout = ProgramPanelLayout.Sheet)
    {
        _context = context;
        _card = layout == ProgramPanelLayout.Card;
        _openTitle = openTitle;
        IsTabStop = false;
        _left = new(context.Clock, 12);

        _picture.Children.Add(_art);
        if (_card) (_picture.Width, _picture.Height, _picture.VerticalAlignment) = (176, 99, VerticalAlignment.Top);
        else
        {
            if (layout == ProgramPanelLayout.Beside) _picture.Height = 195;
            _picture.SizeChanged += (_, args) => _picture.Height = Math.Round(args.NewSize.Width * 9 / 16);
        }

        var dot = new Border { Width = 6, Height = 6, CornerRadius = new(3), Background = LiveUi.Resource("DestructiveForegroundBrush"), VerticalAlignment = VerticalAlignment.Center };
        _onAir = new Border
        {
            Background = LiveUi.Resource("DestructiveFillBrush"), CornerRadius = new(11), Padding = new(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, _onAirText } },
        };
        _star = new Button { Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(16), Content = _starIcon };
        _star.Click += (_, _) => { if (_panel is { } panel) _context.ToggleFavorite(panel.Channel); };
        _name.VerticalAlignment = _when.VerticalAlignment = VerticalAlignment.Center;
        _name.MaxWidth = 260;
        // The star is the channel's, not the program's: it goes where its name does.
        var channel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _tile, _name, _star } };
        var line = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6, Children = { _onAir, channel, _when } };

        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level2);
        _watch = LiveUi.Pill("AccentButtonStyle", 36, new(16, 0, 16, 0), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _watchPlay, _watchClock, _watchText } });
        _watch.Click += (_, _) => { if (_panel is { } panel) _context.Watch(panel.Channel); };
        _open = LiveUi.Pill("GhostButtonStyle", 36, new(16, 0, 16, 0), LiveUi.IconLabel(LiveIcon.Create("external-link"), _openText, 8));
        _open.Click += (_, _) => { if (_panel?.Program?.MediaItemId is { Length: > 0 } id) _openTitle(id); };

        _block = new Border
        {
            CornerRadius = new(12), BorderThickness = new(1), Padding = new(12, 10, 12, 10), Child = new StackPanel { Spacing = 8, Children = { _blockFacts, _blockPlaying } },
        };
        _progress.Children.Add(_bar);
        _progress.Children.Add(_left.Text.At(column: 1));
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.Click += (_, _) => { _aboutOpen = !_aboutOpen; DrawAbout(); };
        // Whether there is more is read from the text as it is laid out: its width and its script decide, not its length.
        _about.IsTextTrimmedChanged += (_, _) => DrawMore();
        _credits.Content = LiveUi.IconLabel(_creditsMark, _creditsText, 4);
        _credits.HorizontalAlignment = HorizontalAlignment.Left;
        _credits.Click += (_, _) => { _people.Show(_people.Visibility != Visibility.Visible); DrawCreditsMark(); };
        (_people.RowSpacing, _people.Margin) = (4, new(0, 8, 0, 0));
        _people.Show(false);
        _followingList.RowSpacing = 6;
        _following = new Border
        {
            BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(0, 1, 0, 0), Padding = new(0, 14, 0, 0), Child = new StackPanel { Spacing = 8, Children = { _followingTitle, _followingList } },
        };
        var titles = new StackPanel { Spacing = 2, Children = { _title, _episode } };
        FrameworkElement head = new StackPanel { Spacing = _card ? 8 : 14, Children = { line, titles } };
        if (_card)
        {
            // Low enough to stand over a row of the guide.
            _name.MaxWidth = 160;
            var beside = LiveUi.Columns(16, LiveUi.Auto, LiveUi.Star);
            beside.Children.Add(new Border { CornerRadius = new(8), Child = _picture, VerticalAlignment = VerticalAlignment.Top });
            beside.Children.Add(head.At(column: 1));
            head = beside;
        }
        var words = new StackPanel
        {
            Spacing = _card ? 12 : 14, Padding = new(_card ? 16 : 20),
            Children =
            {
                head,
                new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8, Children = { _watch, _open } },
                _facts, _block, _progress, new StackPanel { Spacing = 4, Children = { _about, _more } }, new StackPanel { Children = { _credits, _people } }, _following,
            },
        };
        if (layout == ProgramPanelLayout.Beside)
        {
            _name.MaxWidth = 224;
            _hint = LiveUi.Text(12, brush: "SecondaryTextBrush", lineHeight: 20, lines: 4);
            words.Children.Add(new Border { BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(0, 1, 0, 0), Padding = new(0, 12, 0, 0), Child = _hint });
        }
        Content = _card ? words : new StackPanel { Children = { _picture, words } };
        NamePanel();
        // Inside buttons that are not shown yet, where no walk of the page finds them.
        foreach (var text in new[] { _openText, _creditsText, _watchText }) LiveUi.Read(text);
    }

    /// <summary>The panel's first button: what the focus goes to as it opens.</summary>
    internal Button WatchButton => _watch;

    /// <summary>A control over the picture's corner, such as the one that closes the panel.</summary>
    internal void SetCorner(Button button)
    {
        (button.HorizontalAlignment, button.VerticalAlignment, button.Margin) = (HorizontalAlignment.Right, VerticalAlignment.Top, new(0, 12, 12, 0));
        _picture.Children.Add(button);
    }

    /// <param name="about">What the program is about: the library's overview, or its guide's description once it is read.</param>
    /// <param name="own">The program's own read, for its credits.</param>
    internal void Show(LiveProgramPanel panel, string about, TvProgram? own)
    {
        var (before, asBefore) = (_panel, _version == _context.Version);
        (_panel, _own, _version) = (panel, own, _context.Version);
        if (!ReferenceEquals(panel, before) || !asBefore)
        {
            if (_programId != panel.Program?.Id)
            {
                // Closed again for each program.
                _programId = panel.Program?.Id;
                _aboutOpen = false;
                _people.Show(false);
            }
            DrawPanel(panel);
        }
        DrawTime();
        var text = panel.Program != null ? about : Unscheduled(panel);
        _about.Set(text);
        _about.Show(text.Length > 0);
        DrawAbout();
        DrawCredits();
    }

    /// <summary>The page's clock moved on.</summary>
    internal void Tick() { if (_panel != null) DrawTime(); }

    private void NamePanel() => this.Named(LiveStrings.Get("web.tv.detail.title", "Program details"));

    private void DrawPanel(LiveProgramPanel panel)
    {
        var channel = panel.Channel;
        var name = LiveProgramText.ChannelName(channel);
        NamePanel();
        _hint?.Set(LiveStrings.Get("web.tv.guide.keyboardHint", "Arrow keys move through the guide. Enter watches the channel. Space shows details."));
        _art.Show(panel.Summary, panel.Program, channel, _card ? 176 : ActualWidth > 0 ? ActualWidth : 448);
        _onAirText.Set(AppStrings.Uppercase(LiveStrings.Get("web.tv.detail.onNow", "On now")));
        _tile.Show(channel);
        _name.Set(name);
        LiveChannelCell.DrawStar(_star, _starIcon, channel, LiveUi.Resource("SecondaryTextBrush"));
        _title.Set(panel.Heading);
        var episode = panel.Program is { } program ? LiveProgramText.EpisodeLine(program, panel.Summary) : "";
        _episode.Set(episode);
        _episode.Show(episode.Length > 0);
        _open.Show(!string.IsNullOrEmpty(panel.Program?.MediaItemId));
        _openText.Set(LiveStrings.Get("web.tv.detail.openInLibrary", "Open in library"));
        _watch.Named(LiveProgramText.WatchLabel(name, false));

        _followingList.Children.Clear();
        _followingList.RowDefinitions.Clear();
        var times = panel.UpNextTimes(_context.Time);
        for (var at = 0; at < panel.UpNext.Count; at++)
        {
            _followingList.RowDefinitions.Add(new() { Height = LiveUi.Auto });
            var time = LiveUi.Text(12, brush: "SecondaryTextBrush").Tabular();
            time.VerticalAlignment = VerticalAlignment.Center;
            time.Text = times[at];
            var title = LiveUi.Text(14, FontWeights.SemiBold).Foreign();
            title.Text = panel.UpNext[at].Heading;
            _followingList.Children.Add(time.At(at));
            _followingList.Children.Add(title.At(at, 1));
        }
        _following.Show(panel.UpNext.Count > 0);
        if (IsLoaded) LiveUi.Read(_followingList);
        _onNow = null;
    }

    private void DrawTime()
    {
        var panel = _panel!;
        var now = _context.Now;
        var onNow = panel.IsOnNow(now);
        if (onNow)
        {
            _bar.Show(OnNowSchedule.Progress(panel.StartAt, panel.EndAt, now), ChannelColors.Of(panel.Channel.Color));
            _left.Show(panel.EndAt);
        }
        DrawBlock(panel, onNow);
        if (onNow == _onNow) return;
        _onNow = onNow;
        _onAir.Show(onNow);
        _progress.Show(onNow);
        if (!onNow) _left.Stop();
        var (start, end) = _context.Time.Span(panel.StartAt, panel.EndAt);
        // The day too, for what is not on now.
        _when.Set((onNow ? "" : _context.Time.Day(panel.StartAt, brief: true) + LiveProgramText.Separator)
            + LiveStrings.Get("web.tv.cell.timeRange", $"{start} \u2013 {end}", ("start", start), ("end", end)));
        _when.Show(panel.Scheduled);

        // A program that is not on now cannot be watched: its channel can, as it is now.
        var later = panel.Scheduled && !onNow;
        _watch.Style = LiveUi.StyleOf(later ? "OutlineButtonStyle" : "AccentButtonStyle");
        var ink = LiveUi.Resource(later ? "PrimaryTextBrush" : "AccentForegroundBrush");
        _watchText.Foreground = ink;
        LiveIcon.Paint(_watchPlay, ink, filled: true);
        LiveIcon.Paint(_watchClock, ink, filled: false);
        _watchPlay.Show(panel.Scheduled);
        _watchClock.Show(!panel.Scheduled);
        _watchText.Set(onNow ? LiveStrings.Get("web.tv.detail.watch", "Watch")
            : panel.Scheduled ? LiveStrings.Get("web.tv.detail.watchNow", "Watch what\u2019s on now") : LiveStrings.Get("web.tv.detail.watchChannel", "Watch channel"));
        _followingTitle.Set(AppStrings.Uppercase(later
            ? LiveStrings.Get("web.tv.detail.afterThis", $"After this on {LiveProgramText.ChannelName(panel.Channel)}", ("channel", LiveProgramText.ChannelName(panel.Channel)))
            : LiveStrings.Get("web.tv.detail.upNext", $"Up next on {LiveProgramText.ChannelName(panel.Channel)}", ("channel", LiveProgramText.ChannelName(panel.Channel)))));
        DrawFacts(panel, now);
    }

    private void DrawFacts(LiveProgramPanel panel, DateTimeOffset now)
    {
        _facts.Children.Clear();
        foreach (var fact in panel.Facts(now))
        {
            var text = LiveUi.Text(12, FontWeights.SemiBold, fact.Kind switch
            {
                LiveFactKind.Kind or LiveFactKind.Rating => "PrimaryTextBrush",
                LiveFactKind.Live => "ErrorLabelBrush",
                LiveFactKind.First => "InfoLabelBrush",
                _ => "SecondaryTextBrush",
            }, 16).Foreign();
            text.Text = fact.Kind is LiveFactKind.Live or LiveFactKind.First ? AppStrings.Uppercase(fact.Text) : fact.Text;
            var chip = new Border { BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(8), Padding = new(6, 2, 6, 2), Child = text };
            if (fact.Kind == LiveFactKind.Live) (chip.Background, chip.BorderBrush) = (LiveUi.Resource("ErrorTintBrush"), LiveUi.Solid(0xEF4444, 77));
            if (fact.Kind == LiveFactKind.First) (chip.Background, chip.BorderBrush) = (LiveUi.Solid(0x4BA3F7, 26), LiveUi.Solid(0x4BA3F7, 77));
            if (fact.Kind == LiveFactKind.Kind && ChannelColors.OfKind(panel.Program!.Kind) is { } color)
            {
                chip.Child = null;
                chip.Child = LiveUi.IconLabel(new Border { Width = 10, Height = 10, CornerRadius = new(3), Background = LiveUi.Solid(color.Accent) }, text);
            }
            if (fact.Kind == LiveFactKind.Stars)
            {
                chip.Child = null;
                chip.Child = LiveUi.IconLabel(LiveIcon.Create("star", 12, LiveUi.Resource("SecondaryTextBrush"), filled: true), text, 4);
                AutomationProperties.SetName(text, LiveStrings.Get("web.tv.detail.starRating", $"Rated {fact.Text}", ("rating", fact.Text)));
            }
            _facts.Children.Add(chip);
        }
        _facts.Show(_facts.Children.Count > 0);
        if (IsLoaded) LiveUi.Read(_facts);
    }

    private void DrawBlock(LiveProgramPanel panel, bool onNow)
    {
        _block.Show(panel.BlockCount != null);
        if (panel.BlockCount is not { } count) return;
        var color = ChannelColors.Of(panel.Channel.Color);
        _block.BorderBrush = color is { } edge ? LiveUi.Solid(edge.Accent, 90) : LiveUi.Resource("BorderBrush");
        _block.Background = LiveUi.Solid(color?.Tile ?? 0xA4A4AE, 26);
        var each = LiveProgramText.AverageLength(panel.StartAt, panel.EndAt, count);
        _blockFacts.Set(LiveProgramText.Length(panel.StartAt, panel.EndAt) + "    " + LiveStrings.Get("web.tv.block.average", $"About {each} each", ("time", each)));
        var playing = NamesPlaying(panel, onNow);
        _blockPlaying.Show(playing);
        if (playing) _blockPlaying.Set(LiveStrings.Get("web.tv.block.playingNow", "Playing now") + "  " + LiveProgramText.Heading(panel.Playing!.Program, panel.Playing.Summary));
    }

    private bool NamesPlaying(LiveProgramPanel panel, bool onNow) => panel.BlockCount != null && onNow && panel.Playing != null && _context.Now < panel.Playing.Program.EndAt;

    // Watching is how to see what plays, unless the panel names it.
    private string Unscheduled(LiveProgramPanel panel)
        => panel.Unlisted ? LiveStrings.Get("tv.detail.noListingsBody", "There are no listings for this channel at this time.")
            : panel.BlockCount == null
                ? panel.OnNow && panel.Channel.Mode != "live"
                    ? LiveStrings.Get("web.tv.player.nothingPlaying.body", "This channel has nothing scheduled. It starts by itself when something comes on.")
                    : LiveStrings.Get("web.tv.detail.nothingScheduled", "Nothing is scheduled on this channel at this time.")
            : NamesPlaying(panel, panel.IsOnNow(_context.Now))
                ? LiveStrings.Get("web.tv.block.aboutNamed", "Short programs in this time are shown as one entry in the guide.")
                : LiveStrings.Get("web.tv.block.about", "Short programs in this time are shown as one entry in the guide. Watch the channel to see what is playing.");

    private void DrawAbout()
    {
        _about.MaxLines = _aboutOpen ? 0 : 4;
        DrawMore();
    }

    private void DrawMore()
    {
        _more.Show(_about.Visibility == Visibility.Visible && (_aboutOpen || _about.IsTextTrimmed));
        _more.Content = _aboutOpen ? LiveStrings.Get("web.tv.detail.less", "Less") : LiveStrings.Get("web.tv.detail.more", "More");
    }

    private void DrawCredits()
    {
        var credits = _panel?.Program == null ? null : _own?.Credits;
        _credits.Show(credits?.Count > 0);
        if (credits is not { Count: > 0 })
        {
            _people.Show(false);
            return;
        }
        _creditsText.Set(LiveStrings.Get("web.tv.detail.credits", "Cast and crew"));
        DrawCreditsMark();
        if (ReferenceEquals(_people.Tag, credits)) return;
        _people.Tag = credits;
        _people.Children.Clear();
        _people.RowDefinitions.Clear();
        // Each role once, in the order the guide first names it, with its names in the guide's order.
        foreach (var role in credits.GroupBy(credit => credit.Role, StringComparer.Ordinal))
        {
            if (Role(role.Key) is not { } label) continue;
            var said = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20);
            said.Text = label;
            var names = LiveUi.Text(14, lineHeight: 20, lines: 12).Foreign();
            names.Text = AppStrings.JoinList([.. role.Select(credit => credit.Name)]);
            _people.RowDefinitions.Add(new() { Height = LiveUi.Auto });
            _people.Children.Add(said.At(_people.RowDefinitions.Count - 1));
            _people.Children.Add(names.At(_people.RowDefinitions.Count - 1, 1));
        }
        if (IsLoaded) LiveUi.Read(_people);
    }

    private void DrawCreditsMark()
    {
        var open = _people.Visibility == Visibility.Visible;
        _creditsMark.RenderTransformOrigin = new(.5, .5);
        _creditsMark.RenderTransform = new Microsoft.UI.Xaml.Media.RotateTransform { Angle = open ? 90 : 0 };
        AutomationProperties.SetItemStatus(_credits, open ? "Expanded" : "Collapsed");
    }

    private static string? Role(string role) => role switch
    {
        "director" => LiveStrings.Get("web.tv.credit.director", "Director"),
        "actor" => LiveStrings.Get("web.tv.credit.actor", "Cast"),
        "writer" => LiveStrings.Get("web.tv.credit.writer", "Writer"),
        "adapter" => LiveStrings.Get("web.tv.credit.adapter", "Adapted by"),
        "producer" => LiveStrings.Get("web.tv.credit.producer", "Producer"),
        "composer" => LiveStrings.Get("web.tv.credit.composer", "Music"),
        "editor" => LiveStrings.Get("web.tv.credit.editor", "Editor"),
        "presenter" => LiveStrings.Get("web.tv.credit.presenter", "Presenter"),
        "commentator" => LiveStrings.Get("web.tv.credit.commentator", "Commentary"),
        "guest" => LiveStrings.Get("web.tv.credit.guest", "Guest"),
        // A role this build has no word for.
        _ => null,
    };

    private static Button Quiet() => new()
    {
        Style = LiveUi.StyleOf("GhostButtonStyle"), MinHeight = 0, MinWidth = 0, Padding = new(6, 2, 6, 2), Margin = new(-6, 0, 0, 0), CornerRadius = new(6), FontSize = 12, FontWeight = FontWeights.SemiBold,
        Foreground = LiveUi.Resource("SecondaryTextBrush"),
    };
}

/// <summary>Where a program's details stand: over the page, beside the guide, or in the card at the mouse.</summary>
internal enum ProgramPanelLayout { Sheet, Beside, Card }

/// <summary>A program's details over the page (WebUI <c>ProgramSheet</c>), in place: the sheet does not slide.</summary>
internal sealed class ProgramSheet
{
    private readonly LiveOverlay _overlay;
    private readonly ProgramPanelView _view;

    internal ProgramSheet(XamlRoot root, LiveContext context, Action<string> openTitle, Func<Control?> returnFocus)
    {
        _view = new ProgramPanelView(context, openTitle);
        var close = new Button
        {
            Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 36, Height = 36, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(18), Background = LiveUi.OverPicture,
            BorderBrush = LiveUi.Solid(0xFFFFFF, 77), BorderThickness = new(1), Content = LiveIcon.Create("x", 16, LiveUi.White),
        };
        close.Named(LiveStrings.Get("web.ui.close", "Close"));
        _view.SetCorner(close);
        var scroll = new ScrollViewer { Content = _view, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _overlay = new(root, LiveStrings.Get("web.tv.detail.title", "Program details"), scroll, LiveOverlay.Side) { ReturnFocus = returnFocus };
        close.Click += (_, _) => _overlay.Close();
        _overlay.Closed += () => Closed?.Invoke();
    }

    internal event Action? Closed;
    internal ProgramPanelView View => _view;
    internal void Open() => _overlay.Open(() => _view.WatchButton);
    internal void Close() => _overlay.Close();
}
