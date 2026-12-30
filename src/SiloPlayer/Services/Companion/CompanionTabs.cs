using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Services.Companion;

/// <summary>One tab of the panel: a line that names its scope, the scrolling part, and a foot that never moves.</summary>
internal abstract class CompanionTabView : Grid
{
    protected CompanionTabView()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Visibility = Visibility.Collapsed;
    }

    /// <summary>Which language the words are in. It is part of what a row shows, so a new one draws the rows again.</summary>
    protected static long TextVersion => AppStrings.Current.Generation;

    protected T Place<T>(T element, int row) where T : FrameworkElement
    {
        SetRow(element, row);
        Children.Add(element);
        return element;
    }

    /// <summary>The recap's colour: the player's paper.</summary>
    protected static SolidColorBrush Ink => (SolidColorBrush)PlaybackMenuStyle.Paper;

    protected static RecapArrival Arrival(FrameworkElement content, Panel rows) =>
        new(Ink, content, () => rows.Children.OfType<FrameworkElement>());

    /// <summary>A foot that comes under what is on screen fades in; one that is there as the tab opens just shows.</summary>
    protected static void ShowFoot(Border foot, bool visible, bool opened)
    {
        if (visible && opened && foot.Visibility == Visibility.Collapsed) RecapMotion.FadeIn(foot);
        CompanionParts.Show(foot, visible);
    }

    internal abstract void Apply(WatchCompanionView view);

    /// <summary>The tab was left or the panel closed: it opens the next time as it did the first time.</summary>
    internal abstract void Reset();
}

/// <summary>"Just said": the last lines before the moment the panel opened at. A line replays from just before it.</summary>
internal sealed class JustSaidTabView : CompanionTabView
{
    private readonly WatchCompanionSession _session;
    private readonly TextBlock _scope, _footer = CompanionParts.Small();
    private readonly CompanionRows _lines = new();
    private readonly CompanionNotice _notice = new();
    private readonly CompanionScroll _scroll;
    private readonly Border _foot;

    internal JustSaidTabView(WatchCompanionSession session)
    {
        _session = session;
        _scope = Place(CompanionParts.Scope(), 0);
        var body = new StackPanel();
        body.Children.Add(_notice);
        body.Children.Add(_lines.Host);
        _scroll = Place(new CompanionScroll(body), 1);
        _foot = Place(CompanionParts.Footer(_footer), 2);
    }

    internal override void Apply(WatchCompanionView view)
    {
        if (view.JustSaid is not { } said) return;
        CompanionParts.SetText(_scope, WatchCompanionText.JustSaidScope(said.At, said.FallbackLanguage is { } language ? CompanionParts.Language(language) : null));
        var lines = said.Body == JustSaidBody.Lines ? said.Answer!.Lines : [];
        _notice.Set(said.Body == JustSaidBody.Lines ? null : WatchCompanionText.JustSaidNotice(said.Body));
        _lines.Set(lines, (line, _) => (line.Text, line.StartSeconds, view.CanSeek, TextVersion), (line, _) => Line(line, view.CanSeek));
        CompanionParts.Show(_foot, lines.Count > 0);
        CompanionParts.SetText(_footer, WatchCompanionText.JustSaidFooter(view.CanSeek));
    }

    private FrameworkElement Line(WatchDialogueLine line, bool canSeek)
    {
        var text = CompanionParts.Content(line.Text);
        var when = CompanionParts.When(WatchCompanionText.Time(line.StartSeconds));
        if (!canSeek) return CompanionParts.TextRow(CompanionParts.Columns(text, when));
        return CompanionParts.Row(new Button(), CompanionParts.Columns(text, when, CompanionParts.Icon("rotate-ccw", 16, PlaybackMenuStyle.Ash)),
            () => _session.ReplayLine(line), WatchCompanionText.Replay(line.StartSeconds, line.Text));
    }

    internal override void Reset() => _scroll.ToTop();
}

/// <summary>
/// The rows of a recap. A row that rests on a subtitle line opens in place to show that line, so the viewer can check it; one that
/// rests on an episode's description cannot be opened and says so.
/// </summary>
internal sealed class CompanionBullets(bool withSeason)
{
    private readonly HashSet<int> _opened = [];
    private readonly CompanionRows _rows = new();

    internal StackPanel Host => _rows.Host;

    internal void Set(IReadOnlyList<WatchRecapBullet> bullets, long language) => _rows.Set(bullets, (bullet, _) =>
        (bullet.Text, bullet.Episode?.Id, bullet.Episode?.Season, bullet.Episode?.Number, bullet.Line?.Text, bullet.Line?.StartSeconds, language), Build);

    internal void Reset()
    {
        _opened.Clear();
        _rows.Clear();
    }

    private FrameworkElement Build(WatchRecapBullet bullet, int index)
    {
        var text = CompanionParts.Content(bullet.Text);
        var when = CompanionParts.When(WatchCompanionText.BulletLabel(bullet, withSeason));
        if (bullet.Line is not { } line)
            return CompanionParts.TextRow(CompanionParts.Columns(text, PlaybackMenuStyle.Chip(WatchCompanionText.EpisodeDescription), when));

        var quote = new StackPanel { Spacing = 4 };
        quote.Children.Add(CompanionParts.Content(line.Text, 13, 19.5));
        var cited = CompanionParts.Small(WatchCompanionText.CitedLine(bullet, withSeason));
        quote.Children.Add(cited);
        var box = new Border
        {
            Margin = new Thickness(12, 0, 12, 8), Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(0, 8, 8, 0),
            BorderThickness = new Thickness(2, 0, 0, 0), BorderBrush = PlaybackMenuStyle.Rgb(89, 255, 255, 255), Background = PlaybackMenuStyle.Rgb(13, 255, 255, 255), Child = quote,
        };
        var chevron = CompanionParts.Icon("chevron-down", 16, PlaybackMenuStyle.Ash);
        chevron.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
        var turn = new Microsoft.UI.Xaml.Media.RotateTransform();
        chevron.RenderTransform = turn;
        var row = new CompanionDisclosure();
        void Apply()
        {
            row.Open = _opened.Contains(index);
            turn.Angle = row.Open ? 180 : 0;
            CompanionParts.Show(box, row.Open);
        }
        void Flip()
        {
            if (!_opened.Remove(index)) _opened.Add(index);
            Apply();
        }
        row.Flip = Flip;
        CompanionParts.Row(row, CompanionParts.Columns(text, when, chevron), Flip);
        AutomationProperties.SetName(row, $"{bullet.Text}, {when.Text}");
        var host = new StackPanel();
        host.Children.Add(row);
        host.Children.Add(box);
        Apply();
        return host;
    }
}

/// <summary>
/// "Previously on": the recap of this season so far, the paged earlier episodes behind it and, on a season's first episode, last
/// season as a closed group.
/// </summary>
internal sealed class PreviouslyTabView : CompanionTabView
{
    private readonly TextBlock _scope, _summary = CompanionParts.Small(), _groupTitle, _groupMeta;
    private readonly CompanionBullets _bullets = new(withSeason: false), _earlierBullets = new(withSeason: false), _groupBullets = new(withSeason: true);
    private readonly CompanionNotice _earlierNotice = new();
    private readonly RecapArrival _recap, _groupRecap;
    private readonly CompanionScroll _scroll, _earlierScroll;
    private readonly CompanionTranslationRow _translation, _groupTranslation;
    private readonly CompanionDisclosure _groupRow = new();
    private readonly Border _group, _summaryFoot, _earlierFoot;
    private readonly Button _earlier, _moreEarlier, _back;
    private readonly TextBlock _earlierText, _moreEarlierText, _backText;
    // Whether the tab has drawn since it opened.
    private bool _paging, _drawn;

    internal PreviouslyTabView(WatchCompanionSession session)
    {
        _scope = Place(CompanionParts.Scope(), 0);

        _earlierText = CompanionParts.Label(new("")); _moreEarlierText = CompanionParts.Label(new(""));
        _earlier = CompanionParts.Row(new Button(), _earlierText, session.ShowEarlier);
        _moreEarlier = CompanionParts.Row(new Button(), _moreEarlierText, session.ReadMoreEarlier);

        _groupTitle = CompanionParts.Label(new("")); _groupTitle.VerticalAlignment = VerticalAlignment.Center;
        _groupMeta = CompanionParts.When("");
        void FlipGroup() => session.SetLastSeasonOpen(!_groupRow.Open);
        _groupRow.Flip = FlipGroup;
        CompanionParts.Row(_groupRow, CompanionParts.Columns(_groupTitle, _groupMeta), FlipGroup);
        _groupTranslation = new CompanionTranslationRow(session.ToggleOriginalLastSeason) { Margin = new Thickness(16, 4, 16, 0) };
        var groupBody = new StackPanel();
        groupBody.Children.Add(_groupBullets.Host); groupBody.Children.Add(_groupTranslation);
        _groupRecap = Arrival(groupBody, _groupBullets.Host);
        var group = new StackPanel();
        group.Children.Add(_groupRow); group.Children.Add(_groupRecap);
        _group = new Border { Margin = new Thickness(8), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), BorderBrush = PlaybackMenuStyle.Rgb(38, 255, 255, 255), Child = group };

        _recap = Arrival(_bullets.Host, _bullets.Host);
        var body = new StackPanel();
        body.Children.Add(_recap); body.Children.Add(_earlier); body.Children.Add(_group);
        _scroll = Place(new CompanionScroll(body), 1);

        var earlier = new StackPanel();
        earlier.Children.Add(_earlierBullets.Host); earlier.Children.Add(_earlierNotice); earlier.Children.Add(_moreEarlier);
        _earlierScroll = Place(new CompanionScroll(earlier), 1);

        _translation = new CompanionTranslationRow(session.ToggleOriginalPreviously);
        var foot = new StackPanel();
        foot.Children.Add(_translation); foot.Children.Add(_summary);
        _summaryFoot = Place(CompanionParts.Footer(foot), 2);
        _back = CompanionParts.Link(session.BackToRecap, out _backText);
        _back.HorizontalAlignment = HorizontalAlignment.Left;
        _back.Margin = new Thickness(-2, 0, 0, 0);
        _earlierFoot = Place(CompanionParts.Footer(_back), 2);
    }

    internal override void Apply(WatchCompanionView view)
    {
        if (view.Previously is not { } recap) return;
        var paging = recap.Earlier;
        var turned = _paging != (paging != null);
        _paging = paging != null;
        var focusLeaves = turned && CompanionParts.HasFocus(this);
        CompanionParts.SetText(_scope, paging != null ? WatchCompanionText.EarlierScope(paging.Items) : WatchCompanionText.PreviouslyScope(recap.Span));

        if (paging != null)
        {
            if (turned) { _recap.Reset(); _groupRecap.Reset(); }
            ApplyEarlier(paging);
        }
        else
        {
            var ready = recap.Notice == RecapNotice.None;
            var busy = recap.Notice == RecapNotice.Preparing;
            _recap.Show(busy, WatchCompanionText.Notice(RecapNotice.Preparing, lastSeason: false)!,
                busy ? null : WatchCompanionText.Notice(recap.Notice, lastSeason: false), null,
                () => _bullets.Set(ready ? recap.Section?.Bullets ?? [] : [], TextVersion));
            CompanionParts.SetText(_earlierText, WatchCompanionText.EarlierButton);
            CompanionParts.Show(_earlier, recap.EarlierAvailable);
            ApplyGroup(recap.LastSeason);
            _translation.Set(recap.Translation);
            CompanionParts.SetText(_summary, WatchCompanionText.SummaryFooter);
        }
        ShowFoot(_summaryFoot, paging == null && recap.SummaryShown, _drawn);
        _drawn = paging == null;
        CompanionParts.Show(_scroll, paging == null);
        CompanionParts.Show(_earlierScroll, paging != null);
        CompanionParts.Show(_earlierFoot, paging != null);
        if (paging == null) _earlierBullets.Reset();
        // The control that was pressed is gone with its page: the focus goes on to the page that took its place.
        if (focusLeaves) DispatcherQueue.TryEnqueue(() => (_paging ? _back : _earlier).Focus(FocusState.Programmatic));
    }

    private void ApplyEarlier(CompanionEarlier paging)
    {
        _earlierBullets.Set([.. paging.Items.SelectMany(item => item.ToBullets())], TextVersion);
        _earlierNotice.Set(paging.Failed ? WatchCompanionText.EarlierFailed
            : paging.Items.Count > 0 ? null : paging.Loading ? WatchCompanionText.EarlierLoading : WatchCompanionText.EarlierEmpty);
        CompanionParts.SetText(_moreEarlierText, WatchCompanionText.EarlierButton);
        // While the next page is on its way the row stays, dimmed: the page appears above it.
        _moreEarlier.Opacity = paging.Loading ? .45 : 1;
        CompanionParts.Show(_moreEarlier, paging.HasMore);
        CompanionParts.SetText(_backText, WatchCompanionText.BackToRecap);
    }

    private void ApplyGroup(CompanionLastSeason? season)
    {
        CompanionParts.Show(_group, season != null);
        if (season == null) { _groupBullets.Reset(); _groupRecap.Reset(); return; }
        _groupRow.Open = season.Open;
        CompanionParts.SetText(_groupTitle, WatchCompanionText.LastSeasonTitle(season.Range));
        CompanionParts.SetText(_groupMeta, WatchCompanionText.LastSeasonMeta(season.Range, season.Open));
        AutomationProperties.SetName(_groupRow, $"{_groupTitle.Text}, {_groupMeta.Text}");
        CompanionParts.Show(_groupRecap, season.Open);
        if (!season.Open) { _groupBullets.Reset(); _groupRecap.Reset(); return; }
        var busy = season.Notice == RecapNotice.Preparing;
        _groupRecap.Show(busy, WatchCompanionText.Notice(RecapNotice.Preparing, lastSeason: true)!,
            busy ? null : WatchCompanionText.Notice(season.Notice, lastSeason: true), null, () =>
            {
                _groupBullets.Set(season.Notice == RecapNotice.None ? season.Section?.Bullets ?? [] : [], TextVersion);
                _groupTranslation.Set(season.Translation);
            });
    }

    internal override void Reset()
    {
        _drawn = false;
        _recap.Reset(); _groupRecap.Reset();
        _bullets.Reset(); _groupBullets.Reset(); _earlierBullets.Reset();
        _scroll.ToTop(); _earlierScroll.ToTop();
    }
}

/// <summary>"So far": what happened up to the point the viewer last paused at. An event with a line jumps to it.</summary>
internal sealed class SoFarTabView : CompanionTabView
{
    private readonly WatchCompanionSession _session;
    private readonly TextBlock _scope, _footer = CompanionParts.Small(), _guest = CompanionParts.Small();
    private readonly CompanionRows _events = new();
    // Under the events of an earlier point: that the new one is being written, or that it will not be.
    private readonly RecapStatusLine _under = new(Ink, new Thickness(16, 12, 16, 12));
    private readonly RecapArrival _recap;
    private readonly CompanionTranslationRow _translation;
    private readonly CompanionScroll _scroll;
    private readonly Border _foot;
    private bool _drawn;

    internal SoFarTabView(WatchCompanionSession session)
    {
        _session = session;
        _scope = Place(CompanionParts.Scope(), 0);
        var body = new StackPanel();
        body.Children.Add(_events.Host); body.Children.Add(_under);
        _recap = Arrival(body, _events.Host);
        _scroll = Place(new CompanionScroll(_recap), 1);
        _translation = new CompanionTranslationRow(session.ToggleOriginalSoFar);
        var foot = new StackPanel();
        foot.Children.Add(_translation); foot.Children.Add(_footer); foot.Children.Add(_guest);
        _foot = Place(CompanionParts.Footer(foot), 2);
    }

    internal override void Apply(WatchCompanionView view)
    {
        if (view.SoFar is not { } soFar) return;
        CompanionParts.SetText(_scope, WatchCompanionText.SoFarScope(soFar, view.Movie, view.SplitFilm));
        var listed = soFar.Body == SoFarBody.Events;
        var events = listed ? soFar.Section!.Events! : [];
        var busy = soFar.Body is SoFarBody.Writing or SoFarBody.Loading;
        var notice = WatchCompanionText.SoFarNotice(soFar);
        // A later point is a new version of the list: it arrives as the first did.
        _recap.Show(busy, WatchCompanionText.SoFarNotice(soFar with { Body = SoFarBody.Writing })!, busy || listed ? null : notice,
            listed ? soFar.UpToSeconds : null, () =>
            {
                _events.Set(events, (item, _) => (item.Text, item.Line?.StartSeconds, view.CanSeek, TextVersion), (item, _) => Event(item, view.CanSeek));
                _under.Set(listed ? notice : null, listed && soFar.WritingUpTo != null);
            });
        _translation.Set(soFar.Translation);
        CompanionParts.SetText(_footer, WatchCompanionText.SoFarFooter(view.CanSeek));
        CompanionParts.SetText(_guest, WatchCompanionText.GuestNote);
        CompanionParts.Show(_guest, !view.CanSeek);
        ShowFoot(_foot, events.Count > 0, _drawn);
        _drawn = true;
    }

    private FrameworkElement Event(WatchSoFarEvent item, bool canSeek)
    {
        var text = CompanionParts.Content(item.Text);
        if (item.Line is not { } line) return CompanionParts.TextRow(text);
        var when = CompanionParts.When(WatchCompanionText.Time(line.StartSeconds));
        if (!canSeek) return CompanionParts.TextRow(CompanionParts.Columns(text, when));
        return CompanionParts.Row(new Button(), CompanionParts.Columns(text, when, CompanionParts.Icon("play", 16, PlaybackMenuStyle.Ash)),
            () => _session.JumpTo(line), WatchCompanionText.JumpTo(line.StartSeconds, item.Text));
    }

    internal override void Reset()
    {
        _drawn = false;
        _recap.Reset();
        _under.Set(null, false);
        _scroll.ToTop();
    }
}
