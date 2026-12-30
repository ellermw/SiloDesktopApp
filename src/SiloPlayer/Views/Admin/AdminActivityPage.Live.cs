using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Admin;
using A = SiloPlayer.Controls.AdminMonitorUi;
using L = SiloPlayer.Core.Services.Admin.AdminLiveActivityPresentation;
using P = SiloPlayer.Core.Services.Admin.AdminActivityPresentation;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// People watching live channels, above the library's sessions (WebUI <c>LiveTvActivity.tsx</c>). They are not playback sessions: they come from
/// <see cref="AdminLiveViewersStore"/>. A card lives as long as its session and is changed in place.
/// </summary>
public sealed partial class AdminActivityPage
{
    /// <summary>How long the library's list waits for the live viewers, so they are not put in above it a moment later.</summary>
    private static readonly TimeSpan LiveWait = TimeSpan.FromSeconds(1);

    private AdminLiveViewersStore? _live;
    private AdminLiveViewersSnapshot _liveSnapshot = AdminLiveViewersSnapshot.Empty;
    /// <summary>The live viewers the search and filters keep, as shown.</summary>
    private IReadOnlyList<AdminLiveEntry> _liveShown = [];
    private readonly StackPanel _liveHost = new() { Spacing = 12, Visibility = Visibility.Collapsed };
    private readonly LogsWrapPanel _liveFailure = new() { Spacing = 8, RowSpacing = 8 };
    private readonly StackPanel _liveHeading = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _liveCount = A.Text("", 14, A.Muted, FontWeights.SemiBold);
    private readonly Grid _liveGrid = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly Dictionary<string, LiveCard> _liveCards = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _liveClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _liveWait = new() { Interval = LiveWait };
    private bool _liveWaited;
    private bool _liveHeld;
    private LiveDetails? _liveDetails;

    /// <summary>Test seam: the live sessions currently shown, in order.</summary>
    public IReadOnlyList<string> RenderedLiveIds => _liveShown.Select(entry => entry.SessionId).ToArray();

    private void BuildLive()
    {
        AutomationProperties.SetAutomationId(_liveHost, "AdminActivityLive");
        var retry = A.Outline(AdminText.T("common.retry"), "refresh-cw");
        AutomationProperties.SetName(retry, AdminText.T("common.retry"));
        AutomationProperties.SetAutomationId(retry, "AdminActivityLiveRetry");
        retry.Click += async (_, _) =>
        {
            if (_live == null || !retry.IsEnabled) return;
            retry.IsEnabled = false;
            try { await _live.RefreshAsync(); }
            finally { retry.IsEnabled = true; }
        };
        var failed = A.Text(AdminLiveActivityText.T("streams.loadFailed"), 14, A.Foreground, trim: false);
        AutomationProperties.SetLiveSetting(failed, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        _liveFailure.CenterItemsVertically = true;
        _liveFailure.Children.Add(failed);
        _liveFailure.Children.Add(retry);

        var title = A.Text(AdminLiveActivityText.T("activity.title"), 14, A.Foreground, FontWeights.SemiBold);
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        _liveHeading.Children.Add(A.Icon("radio", 16, A.Foreground));
        _liveHeading.Children.Add(title);
        _liveHeading.Children.Add(_liveCount);

        _liveHost.Children.Add(_liveFailure);
        _liveHost.Children.Add(_liveHeading);
        _liveHost.Children.Add(_liveGrid);

        _liveWait.Tick += (_, _) =>
        {
            _liveWait.Stop();
            _liveWaited = true;
            if (_liveHeld) Render(_snapshot);
        };
        _liveClock.Tick += (_, _) =>
        {
            if (!_active || !IsLoaded || _lease?.IsCurrent != true) { _liveClock.Stop(); return; }
            var now = DateTimeOffset.UtcNow;
            foreach (var card in _liveCards.Values) card.Tick(now);
            _liveDetails?.Tick(now);
        };
    }

    // ── Lifetime ─────────────────────────────────────────────

    private void AttachLive()
    {
        if (_live == null) return;
        _live.Changed += OnLiveChanged;
        _ = _live.EnsureAsync();
    }

    private void DetachLive()
    {
        if (_live != null) _live.Changed -= OnLiveChanged;
    }

    private void RetireLive(bool clearVisuals)
    {
        _liveWait.Stop();
        _liveClock.Stop();
        _liveWaited = _liveHeld = false;
        _liveSnapshot = AdminLiveViewersSnapshot.Empty;
        _liveShown = [];
        _liveDetails = null;
        if (!clearVisuals) return;
        _liveCards.Clear();
        _liveGrid.Children.Clear();
        _liveHost.Visibility = Visibility.Collapsed;
    }

    private AdminLiveViewersSnapshot ReadLive() => _live?.Current is { } current && current.Epoch == _lease?.Epoch ? current : AdminLiveViewersSnapshot.Empty;

    /// <summary>Whether the first list waits for the live viewers: until they are read, or a second.</summary>
    private bool HoldsForLive()
    {
        _liveSnapshot = ReadLive();
        _liveHeld = !_liveWaited && _liveSnapshot.Pending;
        if (_liveHeld) { if (!_liveWait.IsEnabled) _liveWait.Start(); }
        else
        {
            _liveWait.Stop();
            _liveWaited = true;
        }
        return _liveHeld;
    }

    private void OnLiveChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (!_active || _lease?.IsCurrent != true) return;
        if (!_snapshot.SessionsLoaded) return; // The first render reads them.
        if (_liveHeld) { Render(_snapshot); return; }
        var current = ReadLive();
        if (current == _liveSnapshot) return;
        var filters = LiveFilterState();
        _liveSnapshot = current;
        // A read that only moved numbers leaves the filter bar, and the keyboard focus in it, alone.
        if (LiveFilterState() != filters) RenderFilterRow();
        RenderFilterStatus();
        RenderLive();
        // The library's list is not touched, but what stands in for an empty one can be another now.
        if (RenderedSessionIds.Count == 0 && _snapshot.SessionsHaveData) RenderTable();
    });

    /// <summary>What the filter bar shows of the live viewers.</summary>
    private string LiveFilterState() => string.Join(",", _liveSnapshot.Entries.GroupBy(entry => entry.Method).OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => $"{group.Key}:{group.Count()}").Prepend(_liveSnapshot.On ? "on" : ""));

    // ── Section ──────────────────────────────────────────────

    private void RenderLive()
    {
        _liveShown = _list.ApplyLive(_liveSnapshot.Entries);
        _liveFailure.Visibility = _liveSnapshot.Failed ? Visibility.Visible : Visibility.Collapsed;
        var any = _liveShown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _liveHeading.Visibility = _liveGrid.Visibility = any;
        var count = AdminText.FormatNumber(_liveShown.Count);
        if (_liveCount.Text != count) _liveCount.Text = count;
        ArrangeLiveCards();
        _liveHost.Visibility = _liveSnapshot.Failed || _liveShown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderLiveDetails();
        SyncLiveClock();
    }

    private void SyncLiveClock()
    {
        if (_active && IsLoaded && _liveCards.Count > 0) { if (!_liveClock.IsEnabled) _liveClock.Start(); }
        else _liveClock.Stop();
    }

    /// <summary>Puts each session's card in its place: a card that stays is changed, not made again.</summary>
    private void ArrangeLiveCards()
    {
        var shown = _liveShown;
        var ids = shown.Select(entry => entry.SessionId).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _liveCards.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            _liveGrid.Children.Remove(_liveCards[gone].Element);
            _liveCards.Remove(gone);
        }
        while (_liveGrid.ColumnDefinitions.Count > _cardColumns) _liveGrid.ColumnDefinitions.RemoveAt(_liveGrid.ColumnDefinitions.Count - 1);
        while (_liveGrid.ColumnDefinitions.Count < _cardColumns) _liveGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var rows = (shown.Count + _cardColumns - 1) / _cardColumns;
        while (_liveGrid.RowDefinitions.Count > rows) _liveGrid.RowDefinitions.RemoveAt(_liveGrid.RowDefinitions.Count - 1);
        while (_liveGrid.RowDefinitions.Count < rows) _liveGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < shown.Count; index++)
        {
            if (!_liveCards.TryGetValue(shown[index].SessionId, out var card))
                _liveCards[shown[index].SessionId] = card = new LiveCard(shown[index].SessionId, OpenLiveDetails);
            card.Update(shown[index]);
            card.Tick(now);
            if (Grid.GetColumn(card.Element) != index % _cardColumns) Grid.SetColumn(card.Element, index % _cardColumns);
            if (Grid.GetRow(card.Element) != index / _cardColumns) Grid.SetRow(card.Element, index / _cardColumns);
            // The keyboard follows the order shown, which is the order of the children.
            if (index < _liveGrid.Children.Count && ReferenceEquals(_liveGrid.Children[index], card.Element)) continue;
            var at = _liveGrid.Children.IndexOf(card.Element);
            if (at < 0) _liveGrid.Children.Insert(index, card.Element);
            else _liveGrid.Children.Move((uint)at, (uint)index);
        }
    }

    // ── Parts ────────────────────────────────────────────────

    /// <summary>Text of a person or a guide: read in its own direction.</summary>
    private static TextBlock Named(double size, Windows.UI.Color color, Windows.UI.Text.FontWeight? weight = null)
    {
        var text = A.Text("", size, color, weight);
        text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return text;
    }

    /// <summary>Digits that count: each as wide as the next.</summary>
    private static TextBlock Counting(TextBlock text)
    {
        Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }

    private static void Set(TextBlock label, string text, bool tip = false)
    {
        if (label.Text != text)
        {
            label.Text = text;
            if (tip) ToolTipService.SetToolTip(label, text.Length > 0 ? text : null);
        }
        label.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static ChannelTile LiveTile(AdminLiveEntry entry, double size, double radius, double textSize)
    {
        var tile = new ChannelTile(size, radius, textSize) { VerticalAlignment = VerticalAlignment.Top };
        ShowTile(tile, entry);
        return tile;
    }

    private static void ShowTile(ChannelTile tile, AdminLiveEntry entry) => tile.Show(new TvChannel
    {
        Name = string.IsNullOrEmpty(entry.Viewer.ChannelName) ? entry.Channel : entry.Viewer.ChannelName,
        Color = entry.Viewer.ChannelColor,
        LogoUrl = entry.Viewer.ChannelLogoUrl,
    }, entry.LogoToken);

    private static Border LiveMethodBadge(string method)
    {
        var meta = P.MethodMeta(method);
        var badge = A.Badge(meta.Label, A.ToneColor(meta.Tone), fontSize: 10, foreground: A.LabelColor(meta.Tone));
        ToolTipService.SetToolTip(badge, meta.Description);
        AutomationProperties.SetName(badge, AdminText.T("web.admin.activity.row.methodBadge", new { method = meta.Label }));
        return badge;
    }

    // ── Card ─────────────────────────────────────────────────

    /// <summary>One person watching a live channel, in the library card's form.</summary>
    private sealed class LiveCard
    {
        internal Grid Element { get; }
        private readonly ChannelTile _tile = new(64, 20, 24) { VerticalAlignment = VerticalAlignment.Top };
        private readonly TextBlock _channel = Named(13, A.Foreground, FontWeights.Medium);
        private readonly TextBlock _program = Named(12, A.Muted);
        private readonly AdminShrinkPanel _viewer = new() { Spacing = 6 };
        private readonly TextBlock _client = Named(12, A.Muted);
        private readonly StackPanel _facts;
        private readonly Border _method = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _reason = A.Text("", 12, A.Foreground);
        private readonly TextBlock _moreText = A.Text("", 11, A.Muted);
        private readonly Button _more;
        private readonly ConversionLine _video = new("film", "web.admin.activity.row.video");
        private readonly ConversionLine _audio = new("audio-lines", "web.admin.activity.row.audio");
        private readonly AdminShrinkPanel _bitrate = new() { Spacing = 6 };
        private readonly TextBlock _delivered = Counting(A.Text("", 12, A.Foreground));
        private readonly TextBlock _source = Counting(A.Text("", 12, A.Muted));
        private readonly TextBlock _watching = Counting(A.Text("", 11, A.Muted));
        private readonly StackPanel _paused = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
        private readonly FrameworkElement _playing = A.Icon("play", 12, A.Muted);
        private readonly TextBlock _elapsed = Counting(A.Text("", 12, A.Foreground));
        private readonly Grid _elapsedHost = new() { ColumnSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        private AdminLiveEntry? _entry;
        private string? _shownMethod;
        private (string, string, string?) _shownViewer;

        internal LiveCard(string sessionId, Action<string, Button> open)
        {
            var card = Element = new Grid { Background = A.Brush("CardBackgroundBrush"), CornerRadius = new(12), BorderThickness = new(1), BorderBrush = A.Solid(A.Border) };
            AutomationProperties.SetAutomationId(card, "AdminActivityLiveCard:" + sessionId);
            card.RowDefinitions.Add(new() { Height = GridLength.Auto });
            card.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            card.RowDefinitions.Add(new() { Height = GridLength.Auto });

            var header = new Grid { ColumnSpacing = 12, Padding = new(12) };
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            header.Children.Add(_tile);
            var info = new StackPanel { Spacing = 4, Children = { new StackPanel { Children = { _channel, _program } }, new StackPanel { Children = { _viewer, _client } } } };
            Grid.SetColumn(info, 1);
            header.Children.Add(info);
            card.Children.Add(header);

            var details = A.Plain(A.Icon("chevron-right", 16, A.Muted), AdminText.T("web.admin.activity.row.details"));
            details.Width = details.Height = 28;
            details.CornerRadius = new(6);
            AutomationProperties.SetAutomationId(details, "AdminActivityLiveOpen:" + sessionId);
            ToolTipService.SetToolTip(details, AdminText.T("web.admin.activity.row.details"));
            details.Click += (_, _) => open(sessionId, details);
            card.Tapped += (_, args) => { if (!TappedControl(args, card)) open(sessionId, details); };
            card.PointerEntered += (_, _) => card.BorderBrush = A.Solid(A.Mix(A.Border, A.Foreground, 0.25));
            card.PointerExited += (_, _) => card.BorderBrush = A.Solid(A.Border);

            _more = A.Plain(_moreText, null, new Thickness(4, 0, 4, 0));
            _more.BorderThickness = new Thickness(1);
            _more.BorderBrush = A.Solid(A.Border);
            _more.CornerRadius = new CornerRadius(4);
            AutomationProperties.SetAutomationId(_more, "AdminActivityLiveReasons:" + sessionId);
            _more.Click += (_, _) => open(sessionId, _more);
            var method = new AdminShrinkPanel { Spacing = 8 };
            method.Children.Add(_method);
            method.AddShrinking(_reason);
            method.Children.Add(_more);
            var gauge = A.Icon("gauge", 12, A.Muted);
            AutomationProperties.SetName(gauge, AdminText.T("web.admin.activity.column.bitrate"));
            _bitrate.Children.Add(gauge);
            _bitrate.Children.Add(_delivered);
            _bitrate.AddShrinking(_source);
            _facts = new StackPanel
            {
                Spacing = 4, Padding = new(12, 10, 12, 10), BorderThickness = new(0, 1, 0, 0), BorderBrush = A.Solid(A.Border, 0.6),
                Children = { method, _video.Element, _audio.Element, _bitrate },
            };
            Grid.SetRow(_facts, 1);
            card.Children.Add(_facts);

            var footer = new Grid { ColumnSpacing = 8, Padding = new(12, 6, 6, 6), BorderThickness = new(0, 1, 0, 0), BorderBrush = A.Solid(A.Border, 0.6) };
            footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _paused.Children.Add(A.Icon("pause", 12, A.Warning));
            _paused.Children.Add(A.Text(AdminText.T("web.admin.activity.row.paused"), 11, A.Warning, FontWeights.Medium));
            AutomationProperties.SetName(_playing, AdminText.T("web.admin.activity.row.playing"));
            footer.Children.Add(new LogsWrapPanel { Spacing = 8, RowSpacing = 2, CenterItemsVertically = true, VerticalAlignment = VerticalAlignment.Center, Children = { _watching, _paused, _playing } });
            _elapsedHost.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _elapsedHost.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _elapsedHost.Children.Add(A.Icon("clock", 12, A.Muted));
            Grid.SetColumn(_elapsed, 1);
            _elapsedHost.Children.Add(_elapsed);
            Grid.SetColumn(_elapsedHost, 1);
            footer.Children.Add(_elapsedHost);
            Grid.SetColumn(details, 2);
            footer.Children.Add(details);
            Grid.SetRow(footer, 2);
            card.Children.Add(footer);
        }

        internal void Update(AdminLiveEntry entry)
        {
            if (ReferenceEquals(_entry, entry)) return;
            _entry = entry;
            var viewer = entry.Viewer;
            ShowTile(_tile, entry);
            Set(_channel, entry.Channel, tip: true);
            Set(_program, viewer.ProgramTitle ?? "", tip: true);
            var person = (viewer.UserId, entry.UserName, viewer.ProfileName?.Trim());
            if (_shownViewer != person)
            {
                _shownViewer = person;
                _viewer.Children.Clear();
                _viewer.AddShrinking(UserLink(viewer.UserId, entry.UserName, 13, FontWeights.Medium, A.Foreground));
                if (ProfileChip(person.Item3) is { } profile) _viewer.Children.Add(profile);
            }
            Set(_client, L.ClientAndPlatform(viewer), tip: true);

            _facts.Visibility = entry.Playback == null ? Visibility.Collapsed : Visibility.Visible;
            if (entry.Playback is { } playback)
            {
                if (_shownMethod != entry.Method)
                {
                    _shownMethod = entry.Method;
                    _method.Child = LiveMethodBadge(entry.Method);
                }
                var reasons = L.Reasons(playback);
                Set(_reason, reasons.Count > 0 ? reasons[0].Short : "");
                Tip(_reason, reasons.Count > 0 ? reasons[0].Sentence : null);
                _more.Visibility = reasons.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                if (reasons.Count > 1)
                {
                    var values = AdminText.Count(reasons.Count - 1);
                    Set(_moreText, AdminText.T("web.admin.activity.row.moreReasons", values));
                    AutomationProperties.SetName(_more, AdminText.T("web.admin.activity.row.moreReasonsLabel", values));
                    Tip(_more, SiloPlayer.Core.Localization.AppStrings.JoinList(reasons.Skip(1).Select(reason => reason.Short).ToArray()));
                }
                _video.Show(L.SourceVideo(playback), L.DeliveredVideo(playback));
                _audio.Show(L.SourceAudio(playback), L.DeliveredAudio(playback));
                var (delivered, source) = L.CardBitrate(entry);
                Set(_delivered, delivered);
                Set(_source, source.Length > 0 ? AdminText.T("web.admin.activity.bitrate.source", new { rate = source }) : "");
                _bitrate.Visibility = delivered.Length + source.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            _paused.Visibility = viewer.Paused ? Visibility.Visible : Visibility.Collapsed;
            _playing.Visibility = viewer.Paused ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>The two times, in place.</summary>
        internal void Tick(DateTimeOffset now)
        {
            if (_entry is not { } entry) return;
            Set(_watching, AdminLiveActivityText.T("activity.watching", ("time", P.FormatClockTime(L.Watched(entry, now)))));
            var elapsed = L.Elapsed(entry.Viewer, now);
            if (_elapsed.Text == elapsed) return;
            _elapsed.Text = elapsed;
            Tip(_elapsedHost, AdminText.T("web.admin.activity.row.sessionActive", new { elapsed }));
        }

        private static void Tip(DependencyObject target, string? text)
        {
            if (ToolTipService.GetToolTip(target) as string != text) ToolTipService.SetToolTip(target, text);
        }
    }

    /// <summary>A stream as "source → delivered" when the server converts it, else the source, muted.</summary>
    private sealed class ConversionLine
    {
        internal Grid Element { get; } = new() { ColumnSpacing = 6 };
        private readonly TextBlock _text = A.Text("", 12, A.Muted);

        internal ConversionLine(string icon, string name)
        {
            Element.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Element.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var picture = A.Icon(icon, 12, A.Muted);
            AutomationProperties.SetName(picture, AdminText.T(name));
            Element.Children.Add(picture);
            Grid.SetColumn(_text, 1);
            Element.Children.Add(_text);
        }

        internal void Show(string source, string delivered)
        {
            var (text, changed) = L.Conversion(source, delivered);
            Element.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_text.Text == text) return;
            _text.Text = text;
            _text.Foreground = A.Solid(changed ? A.Foreground : A.Muted);
            ToolTipService.SetToolTip(_text, text);
        }
    }

    // ── Details ──────────────────────────────────────────────

    /// <summary>The side panel's content for one live session. Numbers that move are changed in place; anything else draws it again.</summary>
    private sealed class LiveDetails(string sessionId)
    {
        internal string SessionId { get; } = sessionId;
        internal string Shape { get; set; } = "";
        internal FrameworkElement? Body { get; set; }
        internal ChannelTile? Tile { get; set; }
        internal Action<AdminLiveEntry>? Update { get; set; }
        internal Action<DateTimeOffset>? Times { get; set; }
        internal void Tick(DateTimeOffset now) => Times?.Invoke(now);
    }

    private void OpenLiveDetails(string sessionId, Button opener)
    {
        if (_detailsSheet == null || _lease?.IsCurrent != true) return;
        _detailsSessionId = null;
        _detailsOpener = null;
        _liveDetails = new LiveDetails(sessionId);
        RenderLiveDetails(opener);
    }

    private void RenderLiveDetails(Button? opener = null)
    {
        if (_detailsSheet == null || _liveDetails is not { } details) return;
        if (_liveShown.FirstOrDefault(entry => entry.SessionId == details.SessionId) is not { } entry)
        {
            // They stopped watching: the panel has nothing left to say.
            CloseCardDetails();
            return;
        }
        var description = string.Join(" · ", new[] { entry.Viewer.ProgramTitle, entry.UserName }.Where(value => !string.IsNullOrEmpty(value)));
        var compact = ActivityViewportWidth < 640;
        var shape = LiveDetailsShape(entry, description, compact);
        if (details.Shape != shape)
        {
            details.Shape = shape;
            details.Tile ??= LiveTile(entry, 44, 16, 14);
            details.Body = BuildLiveDetails(details, entry, compact);
        }
        ShowTile(details.Tile!, entry);
        details.Update?.Invoke(entry);
        details.Tick(DateTimeOffset.UtcNow);
        if (_detailsSheet.Visibility != Visibility.Visible) _detailsSheet.Show(entry.Channel, description, details.Body!, headingLead: details.Tile, opener: opener);
        else if (!_detailsSheet.Shows(details.Body!)) _detailsSheet.Update(entry.Channel, description, details.Body!, headingLead: details.Tile);
    }

    /// <summary>Everything the panel says that is not a moving number. While it stays, the panel stays.</summary>
    private static string LiveDetailsShape(AdminLiveEntry entry, string description, bool compact)
    {
        var viewer = entry.Viewer;
        var parts = new List<string?> { compact ? "compact" : "", entry.Channel, description, L.Client(viewer), viewer.DevicePlatform, viewer.Paused ? "paused" : "", viewer.StartedAt?.ToString("O"),
            viewer.Delivery, viewer.StartupMs?.ToString(), viewer.StartBufferMs?.ToString(), viewer.StallCount > 0 ? "stalls" : "" };
        if (entry.Playback is { } playback)
        {
            parts.AddRange([playback.Method, playback.Replanned?.From, L.SourceVideo(playback, true), L.DeliveredVideo(playback, true), L.SourceAudio(playback, true), L.DeliveredAudio(playback, true),
                playback.Video?.Action, playback.Audio?.Action, L.Input(playback), L.Speed(playback.Health?.Speed).Length > 0 ? "speed" : "",
                L.Bitrate(L.DeliveredKbps(playback)).Length + L.Bitrate(playback.Source?.BitrateKbps).Length > 0 ? "bitrate" : "", playback.Health?.Epochs > 0 ? "epochs" : ""]);
            parts.AddRange(L.VideoTags(playback));
            parts.AddRange(L.SourceTags(playback));
            foreach (var reason in L.Reasons(playback)) parts.AddRange([reason.Label, reason.Value, reason.Sentence]);
        }
        return string.Join('\u001f', parts);
    }

    private static FrameworkElement BuildLiveDetails(LiveDetails details, AdminLiveEntry entry, bool compact)
    {
        var body = new StackPanel { Spacing = 16, Padding = new Thickness(16, 12, 16, 12), BorderBrush = A.Solid(A.Border, 0.4), BorderThickness = new Thickness(0, 1, 0, 0), Background = A.Solid(A.Surface, 0.3) };
        var viewer = entry.Viewer;
        TextBlock? delivered = null, source = null, epochs = null, redials = null, speed = null, stalls = null;
        if (entry.Playback is { } playback)
        {
            var decision = new StackPanel { Spacing = 16 };
            var facts = FactList(wide: true, compact);
            Fact(facts, "web.admin.activity.panel.decision", new LogsWrapPanel
            {
                Spacing = 8, RowSpacing = 2, CenterItemsVertically = true,
                Children = { LiveMethodBadge(entry.Method), A.Text(L.MethodDescription(playback.Method), 12, A.Foreground, trim: false) },
            });
            var reasons = new StackPanel { Spacing = 2 };
            foreach (var reason in L.Reasons(playback))
            {
                var line = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
                line.Inlines.Add(new Run { Text = reason.Label, FontWeight = FontWeights.Medium, Foreground = A.Solid(A.Foreground) });
                if (reason.Value.Length > 0)
                {
                    if (compact) line.Inlines.Add(new LineBreak());
                    else line.Inlines.Add(new Run { Text = "\u2002" });
                    line.Inlines.Add(new Run { Text = reason.Value, Foreground = A.Solid(A.Muted) });
                }
                ToolTipService.SetToolTip(line, reason.Sentence);
                reasons.Children.Add(line);
            }
            if (reasons.Children.Count > 0) Fact(facts, "web.admin.activity.panel.reasons", reasons);
            if (playback.Replanned is { } replanned) LabelledFact(facts, L.ReplannedLabel, A.Text(L.ReplannedFrom(replanned.From), 12, A.Foreground, trim: false));
            decision.Children.Add(facts);

            var stream = StreamTable(compact);
            var (video, videoTags) = L.DetailedVideo(playback);
            StreamDetail(stream, AdminText.T("web.admin.activity.row.video"), video, L.DeliveredVideo(playback, true), playback.Video?.Action, tags: videoTags);
            if (playback.Audio is { Action: not "none" } audio)
                StreamDetail(stream, AdminText.T("web.admin.activity.row.audio"), L.SourceAudio(playback, true), L.DeliveredAudio(playback, true), audio.Action);
            StreamDetail(stream, AdminText.T("web.admin.activity.row.container"), L.Input(playback), L.Container(viewer), viewer.PassedOn ? "copy" : "hls");
            if (L.Bitrate(L.DeliveredKbps(playback)).Length + L.Bitrate(playback.Source?.BitrateKbps).Length > 0)
                (source, delivered) = StreamDetail(stream, AdminText.T("web.admin.activity.column.bitrate"), "", "");
            decision.Children.Add(stream);
            body.Children.Add(decision);
        }

        var client = new StackPanel { Spacing = 6 };
        client.Children.Add(A.Text(AdminText.T("web.admin.activity.client.heading"), 11, A.Muted, FontWeights.Medium));
        var clientFacts = FactList(compact: compact);
        Fact(clientFacts, "web.admin.activity.client.app", L.Client(viewer) is { Length: > 0 } app ? app : AdminText.T("web.admin.activity.client.unknown"));
        if (!string.IsNullOrEmpty(viewer.DevicePlatform)) Fact(clientFacts, "web.admin.activity.client.device", viewer.DevicePlatform);
        client.Children.Add(clientFacts);
        body.Children.Add(client);

        var session = new StackPanel { Spacing = 6 };
        session.Children.Add(A.Text(AdminText.T("web.admin.activity.session.heading"), 11, A.Muted, FontWeights.Medium));
        var sessionFacts = FactList(compact: compact);
        TextBlock Number(string? key, string? label = null)
        {
            var value = Counting(A.Text("", 12, A.Foreground, trim: false));
            if (key != null) Fact(sessionFacts, key, value);
            else LabelledFact(sessionFacts, label!, value);
            return value;
        }
        var started = Number("web.admin.activity.session.started");
        var watched = Number(null, AdminLiveActivityText.T("activity.watched"));
        if (viewer.StartupMs is { } startup) Number(null, L.StartupLabel).Text = L.Seconds(startup);
        if (viewer.StartBufferMs is > 0 and var buffer) Number(null, L.StartBufferLabel).Text = L.Seconds(buffer);
        if (viewer.StallCount is > 0) stalls = Number(null, L.StallsLabel);
        if (entry.Playback != null)
        {
            if (entry.Playback.Health?.Epochs > 0) epochs = Number(null, L.EpochsLabel);
            redials = Number(null, L.RedialsLabel);
            if (L.Speed(entry.Playback.Health?.Speed).Length > 0) speed = Number(null, L.SpeedLabel);
        }
        var id = A.Text(viewer.SessionId, 11, A.Muted, trim: false);
        id.FontFamily = A.Mono;
        id.IsTextSelectionEnabled = true;
        Fact(sessionFacts, "web.admin.activity.session.id", id);
        session.Children.Add(sessionFacts);
        body.Children.Add(session);

        var shown = entry;
        var at = viewer.StartedAt is { } date ? SiloPlayer.Helpers.DateTimeDisplay.FormatTime(date) : "";
        details.Update = current =>
        {
            shown = current;
            if (delivered != null) Write(delivered, L.Bitrate(L.DeliveredKbps(current.Playback)));
            if (stalls != null) Write(stalls, L.Stalls(current.Viewer));
            if (source != null) Write(source, L.Bitrate(current.Playback?.Source?.BitrateKbps));
            if (epochs != null) Write(epochs, AdminText.FormatNumber(current.Playback?.Health?.Epochs ?? 0));
            if (redials != null) Write(redials, AdminText.FormatNumber(current.Playback?.Health?.Redials ?? 0));
            if (speed != null) Write(speed, L.Speed(current.Playback?.Health?.Speed));
        };
        details.Times = now =>
        {
            Write(started, AdminText.T("web.admin.activity.session.startedAgo", new { time = at, elapsed = L.Elapsed(shown.Viewer, now) }));
            var time = P.FormatClockTime(L.Watched(shown, now));
            Write(watched, shown.Viewer.Paused ? time + " · " + AdminText.T("web.admin.activity.row.paused") : time);
        };
        return body;

        static void Write(TextBlock label, string text) { if (label.Text != text) label.Text = text; }
    }
}
